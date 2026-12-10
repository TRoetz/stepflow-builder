using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Analyzer;
using StepFunctionsApp.Mcp;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Workspace;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Analyzer agent loop + scope tools against a scripted fake LLM: the full
    /// tool-calling run, SELECT-only SQL guard, read_file error handling, save_flow
    /// materialization, and the file-based session store round-trip.
    /// </summary>
    public class AnalyzerAgentTests : IDisposable
    {
        private readonly string _root;
        private readonly string _dataDir;
        private readonly string _scopeDir;
        private readonly FakeChatClient _chat = new();
        private readonly AnalyzerAgentService _service;
        private readonly StepFunctionService _stepService;
        private readonly WorkspaceStore _workspace;
        private readonly IConfiguration _config;

        public AnalyzerAgentTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "stepflow-analyzer-tests", Guid.NewGuid().ToString("N"));
            _dataDir = Path.Combine(_root, "analyzer-data");
            _scopeDir = Path.Combine(_root, "scope");
            Directory.CreateDirectory(_scopeDir);
            File.WriteAllText(Path.Combine(_scopeDir, "notes.md"), "# Scope notes\n\nThe eservices pipeline ingests nightly files.\n");

            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            _workspace = new WorkspaceStore(Path.Combine(_root, "workspace"));

            // The loop opens its own DI scope for the flow tools — hand it a provider with the real services.
            _stepService = new StepFunctionService(
                new StepFunctionInterpreter(new Mock<IResourceInvoker>().Object, NullLogger<StepFunctionInterpreter>.Instance),
                new BpmnConverter(NullLogger<BpmnConverter>.Instance),
                NullLogger<StepFunctionService>.Instance);
            var scopeProvider = new MapServiceProvider(new Dictionary<Type, object>
            {
                [typeof(StepFunctionService)] = _stepService,
                [typeof(WorkspaceStore)] = _workspace,
                [typeof(IConfiguration)] = _config
            });

            _service = new AnalyzerAgentService(
                Options.Create(new AnalyzerOptions { DataDirectory = _dataDir, MaxIterations = 10 }),
                _chat,
                new MapScopeFactory(scopeProvider),
                _config,
                NullLogger<AnalyzerAgentService>.Instance);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        // ── Scripted LLM turns ──

        private static JObject ToolCallTurn(params (string Id, string Name, string Args)[] calls)
        {
            var toolCalls = new JArray();
            foreach (var (id, name, args) in calls)
            {
                toolCalls.Add(new JObject
                {
                    ["id"] = id,
                    ["type"] = "function",
                    ["function"] = new JObject { ["name"] = name, ["arguments"] = args }
                });
            }
            return new JObject
            {
                ["choices"] = new JArray
                {
                    new JObject
                    {
                        ["finish_reason"] = "tool_calls",
                        ["message"] = new JObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = toolCalls }
                    }
                }
            };
        }

        private static JObject FinalTurn(string content) => new()
        {
            ["choices"] = new JArray
            {
                new JObject
                {
                    ["finish_reason"] = "stop",
                    ["message"] = new JObject { ["role"] = "assistant", ["content"] = content }
                }
            }
        };

        private async Task<AnalyzerSession> StartAndWaitAsync()
        {
            var session = await _service.StartAsync(_scopeDir, null, "http://fake-llm", "test-model", CancellationToken.None);
            return await WaitForCompletionAsync(session.Id);
        }

        private async Task<AnalyzerSession> WaitForCompletionAsync(string id, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline)
            {
                var session = _service.Get(id);
                if (session != null && session.Status != "running") return session;
                await Task.Delay(50);
            }
            var file = Path.Combine(_dataDir, "sessions", id + ".json");
            var detail = File.Exists(file) ? File.ReadAllText(file) : "(session file missing)";
            throw new TimeoutException($"Analyzer session {id} did not finish within the timeout. Chat calls: {_chat.Requests.Count}. File: {detail}");
        }

        // ── Tests ──

        [Fact]
        public async Task FullLoop_ExploresSubmitsBothArtifacts_CompletesAndPersists()
        {
            _chat.Enqueue(ToolCallTurn(("call_1", "list_directory", $"{{\"path\": {_q(_scopeDir)}}}")));
            _chat.Enqueue(ToolCallTurn(("call_2", "read_file", $"{{\"path\": {_q(Path.Combine(_scopeDir, "notes.md"))}}}")));
            _chat.Enqueue(ToolCallTurn(
                ("call_3", "submit_analysis", "{\"markdown\": \"# Analysis\\n\\nThe scope is a legacy pipeline.\"}"),
                ("call_4", "submit_buildout_plan", "{\"markdown\": \"# Buildout\\n\\nOne flow per component.\"}")));
            _chat.Enqueue(FinalTurn("Analysis and buildout plan submitted."));

            var session = await StartAndWaitAsync();

            Assert.Equal("completed", session.Status);
            Assert.Equal(4, session.ToolLog.Count);
            Assert.Equal("list_directory", session.ToolLog[0].Tool);
            Assert.Equal("read_file", session.ToolLog[1].Tool);
            Assert.Equal("submit_analysis", session.ToolLog[2].Tool);
            Assert.Equal("submit_buildout_plan", session.ToolLog[3].Tool);
            Assert.Contains("notes.md", session.ToolLog[0].Result); // real listing of the scope
            Assert.Contains("nightly files", session.ToolLog[1].Result); // real file content
            Assert.Equal("# Analysis\n\nThe scope is a legacy pipeline.", session.AnalysisMarkdown);
            Assert.Equal("# Buildout\n\nOne flow per component.", session.BuildoutPlanMarkdown);
            Assert.Equal("Analysis and buildout plan submitted.", session.FinalAnswer);
            Assert.Equal(4, session.Iterations);

            // Session JSON persisted under the configured DataDirectory, camelCase wire format.
            var file = Path.Combine(_dataDir, "sessions", session.Id + ".json");
            Assert.True(File.Exists(file));
            var raw = File.ReadAllText(file);
            Assert.Contains("\"analysisMarkdown\"", raw);
            Assert.Contains("\"toolLog\"", raw);

            // The final request carried the full conversation (system + user + assistant + tool turns).
            var finalPayload = _chat.Requests.Last();
            var messages = (JArray)finalPayload["messages"]!;
            Assert.Equal("system", (string?)messages[0]["role"]!);
            Assert.Contains("StepFlow Scope Analyzer", (string?)messages[0]["content"]!);
            Assert.Equal("tool", (string?)messages[3]["role"]!); // turn-1 tool result
            Assert.Equal("tool", (string?)messages[5]["role"]!); // turn-2 tool result
        }

        [Fact]
        public async Task SqlQuery_RejectsWrites_AllowsSelects()
        {
            var dbPath = Path.Combine(_root, "scope.db");
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE items(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items(name) VALUES('alpha'),('beta');";
                cmd.ExecuteNonQuery();
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SqlDataSources:testdb"] = dbPath
            }).Build();
            var service = new AnalyzerAgentService(
                Options.Create(new AnalyzerOptions { DataDirectory = _dataDir }),
                _chat,
                new MapScopeFactory(new MapServiceProvider(new Dictionary<Type, object>
                {
                    [typeof(StepFunctionService)] = _stepService,
                    [typeof(WorkspaceStore)] = _workspace,
                    [typeof(IConfiguration)] = config
                })),
                config,
                NullLogger<AnalyzerAgentService>.Instance);

            _chat.Enqueue(ToolCallTurn(("call_1", "sql_query", "{\"dataSource\": \"testdb\", \"sql\": \"DELETE FROM items\"}")));
            _chat.Enqueue(ToolCallTurn(("call_2", "sql_query", "{\"dataSource\": \"testdb\", \"sql\": \"SELECT name FROM items ORDER BY id\"}")));
            _chat.Enqueue(FinalTurn("done"));

            var session = await service.StartAsync(_scopeDir, null, "http://fake-llm", "test-model", CancellationToken.None);
            session = await WaitForCompletionAsync(session.Id);

            Assert.Equal("completed", session.Status);
            Assert.Contains("sql_query only allows SELECT/WITH", session.ToolLog[0].Result);
            Assert.Contains("alpha", session.ToolLog[1].Result);
            Assert.Contains("beta", session.ToolLog[1].Result);
        }

        [Fact]
        public async Task ReadFile_MissingPath_ReturnsErrorJsonWithoutThrowing()
        {
            _chat.Enqueue(ToolCallTurn(("call_1", "read_file", $"{{\"path\": {_q(Path.Combine(_scopeDir, "missing.md"))}}}")));
            _chat.Enqueue(FinalTurn("done"));

            var session = await StartAndWaitAsync();

            Assert.Equal("completed", session.Status);
            var result = JObject.Parse(session.ToolLog[0].Result);
            Assert.Contains("file not found", (string?)result["error"]!);
        }

        [Fact]
        public async Task SaveFlow_MaterializesFlow_AndRecordsIt()
        {
            _chat.Enqueue(ToolCallTurn(("call_1", "save_flow",
                "{\"name\": \"AnalyzerTestFlow\", \"statesJson\": \"{\\\"Start\\\":{\\\"type\\\":\\\"Succeed\\\"}}\"}")));
            _chat.Enqueue(FinalTurn("done"));

            var session = await StartAndWaitAsync();

            Assert.Equal("completed", session.Status);
            var flow = Assert.Single(session.FlowsCreated);
            Assert.Equal("AnalyzerTestFlow", flow.Name);
            Assert.False(string.IsNullOrWhiteSpace(flow.Id));

            // The flow is reachable through the engine's own flow tools.
            var flowTools = new FlowTools(_stepService, _workspace, _config);
            var listed = JArray.Parse(flowTools.ListFlows());
            Assert.Contains(listed.Children<JObject>(), f => (string?)f["name"] == "AnalyzerTestFlow");
        }

        [Fact]
        public async Task SessionStore_ListGetDeleteRoundTrip()
        {
            _chat.Enqueue(FinalTurn("nothing to do"));

            var started = await _service.StartAsync(_scopeDir, null, "http://fake-llm", "test-model", CancellationToken.None);
            await WaitForCompletionAsync(started.Id);

            var listed = _service.List();
            Assert.Contains(listed, s => s.Id == started.Id);

            Assert.NotNull(_service.Get(started.Id));
            Assert.True(_service.Delete(started.Id));
            Assert.Null(_service.Get(started.Id));
            Assert.False(_service.Delete(started.Id)); // second delete: unknown id
        }

        // ── Test doubles ──

        /// <summary>Scripted OpenAI-compatible client: returns queued responses, records every payload.</summary>
        private sealed class FakeChatClient : IOpenAiChatClient
        {
            private readonly Queue<JObject> _responses = new();
            public List<JObject> Requests { get; } = new();

            public void Enqueue(JObject response) => _responses.Enqueue(response);

            public Task<JObject> ChatAsync(string baseUrl, JObject payload, CancellationToken ct)
            {
                lock (Requests) Requests.Add(payload);
                lock (_responses)
                {
                    if (_responses.Count == 0) throw new InvalidOperationException("FakeChatClient: no scripted response left.");
                    return Task.FromResult(_responses.Dequeue());
                }
            }

            public Task<List<string>> ListModelsAsync(string provider, string baseUrl, CancellationToken ct) =>
                Task.FromResult(new List<string> { "fake-model" });
        }

        /// <summary>Minimal IServiceProvider over a type→instance map (the loop's DI scope).</summary>
        private sealed class MapServiceProvider : IServiceProvider
        {
            private readonly Dictionary<Type, object> _services;
            public MapServiceProvider(Dictionary<Type, object> services) => _services = services;
            public object GetService(Type serviceType) =>
                _services.TryGetValue(serviceType, out var svc)
                    ? svc
                    : throw new InvalidOperationException($"No test service registered for {serviceType.Name}");
        }

        private sealed class MapScope : IServiceScope
        {
            public MapScope(IServiceProvider provider) => ServiceProvider = provider;
            public IServiceProvider ServiceProvider { get; }
            public void Dispose() { }
        }

        private sealed class MapScopeFactory : IServiceScopeFactory
        {
            private readonly IServiceProvider _provider;
            public MapScopeFactory(IServiceProvider provider) => _provider = provider;
            public IServiceScope CreateScope() => new MapScope(_provider);
        }

        /// <summary>JSON-quote a string for embedding in scripted tool arguments.</summary>
        private static string _q(string value) => JToken.FromObject(value).ToString(Newtonsoft.Json.Formatting.None);

        [Fact]
        public async Task SaveUploadAsync_stages_files_under_sanitized_relative_paths()
        {
            var upload = await _service.SaveUploadAsync(new IFormFile[]
            {
                new FakeFormFile("docs/report.md", "# Report\n"),
                new FakeFormFile("../../evil.txt", "nope\n"),
                new FakeFormFile("C:\\absolute\\secret.txt", "nope\n"),
                new FakeFormFile("", "unnamed\n"),
            }, CancellationToken.None);

            var rootFull = Path.GetFullPath(upload.Root);
            Assert.True(Directory.Exists(rootFull));
            Assert.True(File.Exists(Path.Combine(rootFull, "docs", "report.md")));
            Assert.True(File.Exists(Path.Combine(rootFull, "evil.txt")));               // ".." segments dropped
            Assert.True(File.Exists(Path.Combine(rootFull, "absolute", "secret.txt"))); // drive root stripped
            Assert.True(File.Exists(Path.Combine(rootFull, "file-1")));                 // empty name gets a fallback
            Assert.DoesNotContain(upload.Files, f => f.Path.Contains(".."));
            var report = upload.Files.Single(f => f.Path == Path.Combine("docs", "report.md"));
            Assert.Equal("# Report\n".Length, report.SizeBytes);
            Assert.All(upload.Files, f => Assert.True(File.Exists(Path.Combine(rootFull, f.Path))));
        }

        /// <summary>In-memory IFormFile for upload staging tests.</summary>
        private sealed class FakeFormFile : IFormFile
        {
            private readonly byte[] _bytes;
            public FakeFormFile(string fileName, string content)
            {
                FileName = fileName;
                _bytes = Encoding.UTF8.GetBytes(content);
            }
            public string ContentType => "text/plain";
            public string ContentDisposition => "form-data; name=\"files\"";
            public IHeaderDictionary Headers { get; } = new HeaderDictionary();
            public long Length => _bytes.Length;
            public string Name => "files";
            public string FileName { get; }
            public Stream OpenReadStream() => new MemoryStream(_bytes);
            public void CopyTo(Stream target) => target.Write(_bytes, 0, _bytes.Length);
            public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default)
            {
                target.Write(_bytes, 0, _bytes.Length);
                return Task.CompletedTask;
            }
        }
    }
}