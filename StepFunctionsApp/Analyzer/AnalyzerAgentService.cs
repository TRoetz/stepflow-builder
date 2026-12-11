using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Mcp;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Workspace;

namespace StepFunctionsApp.Analyzer
{
    /// <summary>Analyzer section of appsettings.json — see AnalyzerAgentService.</summary>
    public class AnalyzerOptions
    {
        public const string SectionName = "Analyzer";
        /// <summary>Directory holding session JSON files (created on demand). Relative paths resolve against the app's working directory.</summary>
        public string DataDirectory { get; set; } = "analyzer-data";
        /// <summary>Hard cap on tool-calling loop iterations before the session fails.</summary>
        public int MaxIterations { get; set; } = 40;
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // ANALYZER AGENT SERVICE
    // Server-side AI agent that runs a tool-calling loop against an OpenAI-compatible
    // LLM, pointed at a scope (a folder of artifacts and/or SQLite databases reachable
    // via the SqlDataSources config), and produces two persisted Markdown artifacts:
    // an analysis report (submit_analysis) and a StepFlow buildout plan
    // (submit_buildout_plan). Flows are only materialized via save_flow when the
    // session instruction explicitly asks for it. Sessions persist as JSON files
    // under {Analyzer:DataDirectory}/sessions/ and survive backend restarts.
    // ═══════════════════════════════════════════════════════════════════════════════

    public class AnalyzerAgentService
    {
        /// <summary>The agent-facing system prompt (fixed contract — the two submit_* tools are the deliverables).</summary>
        public const string SystemPrompt =
@"You are the StepFlow Scope Analyzer. You explore a scope on disk (a folder of files, optionally
SQLite databases reachable via sql:// data sources) using your tools, build an understanding of
what the system in that scope does, and deliver two artifacts before finishing:
(1) submit_analysis — a Markdown report: what the scope is; its components (files, jobs, tables,
procedures, endpoints); how data flows between them; external interfaces (files shares, APIs, DBs).
(2) submit_buildout_plan — a Markdown plan mapping each analyzed component to a StepFlow flow:
flow name, purpose, proposed ASL states with resource URIs (sql://, http://, transform://, rule://,
rules://, ai://, eav://, flow://, internal://), inputs and outputs, and gaps/risks.
Both artifacts must include at least one ```mermaid flowchart block where it helps a reader
see the structure: the report shows how data flows through the analyzed system; the plan shows
the proposed StepFlow system (flows as nodes or subgraphs, edges labeled with the data or
control flow between them). Use ```mermaid fenced code blocks — no other diagram syntax.
Explore with list_directory, search_files, read_file and sql_query before writing anything.
Use list_flows/get_flow to see what already exists. Do NOT save flows unless the instruction
explicitly asks you to. When you do save one, give it a descriptive kebab-case name and a
one-to-two sentence description — never generic names or empty descriptions. Never ask
questions; make reasonable assumptions and record them in the report. When both artifacts
are submitted, reply with a short plain-text summary.";

        private const int ToolResultLimit = 8000;    // tool result truncation fed back to the model
        private const int ToolLogLimit = 2000;       // truncation for the persisted session tool log
        private const int DirectoryEntryCap = 500;   // list_directory cap
        private const int SearchMatchCap = 200;      // search_files cap
        private const long SearchFileSkipBytes = 5 * 1024 * 1024; // skip files larger than 5 MB
        private const int SqlRowCap = 500;           // sql_query returned-row cap
        private const int DefaultReadBytes = 200_000; // read_file default cap

        private readonly AnalyzerOptions _options;
        private readonly IOpenAiChatClient _chat;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _config;
        private readonly ILogger<AnalyzerAgentService> _logger;
        private readonly IReadOnlyDictionary<string, string> _sqlDataSources;

        public AnalyzerAgentService(
            IOptions<AnalyzerOptions> options,
            IOpenAiChatClient chat,
            IServiceScopeFactory scopeFactory,
            IConfiguration config,
            ILogger<AnalyzerAgentService> logger)
        {
            _options = options.Value;
            _chat = chat;
            _scopeFactory = scopeFactory;
            _config = config;
            _logger = logger;
            // Same construction as CompositeResourceInvoker — logical sql:// datasource names -> file paths.
            _sqlDataSources = config.GetSection("SqlDataSources").GetChildren()
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.OrdinalIgnoreCase);
        }

        private string SessionsDirectory => Path.Combine(_options.DataDirectory, "sessions");

        // ── Session lifecycle ──

        /// <summary>
        /// Validate the scope, resolve the AI endpoint/model, persist a running session and start the
        /// agent loop as a background task (its own DI scope for the flow tools). Returns the session
        /// immediately; poll Get() for progress.
        /// </summary>
        public async Task<AnalyzerSession> StartAsync(string scope, string? instruction, string? baseUrl, string? model, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(scope) || !Directory.Exists(scope))
                throw new DirectoryNotFoundException($"scope is not an existing directory: {scope}");

            var effectiveBaseUrl = !string.IsNullOrWhiteSpace(baseUrl) ? baseUrl!.Trim()
                : (_config["Ai:BaseUrl"] ?? "").Trim();
            if (effectiveBaseUrl.Length == 0)
                throw new InvalidOperationException("No AI endpoint configured: pass baseUrl or set Ai:BaseUrl.");

            var provider = (_config["Ai:Provider"] ?? "openaiCompatible").Trim();
            var effectiveModel = !string.IsNullOrWhiteSpace(model) ? model!.Trim()
                : (_config["Ai:Model"] ?? "").Trim();
            if (effectiveModel.Length == 0)
            {
                var models = await _chat.ListModelsAsync(provider, effectiveBaseUrl, ct);
                if (models.Count == 0)
                    throw new InvalidOperationException($"No models found at {effectiveBaseUrl}. Pass a model explicitly or set Ai:Model.");
                effectiveModel = models[0];
            }

            var session = new AnalyzerSession
            {
                Id = Guid.NewGuid().ToString("N"),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Scope = scope,
                Instruction = instruction,
                BaseUrl = effectiveBaseUrl,
                Model = effectiveModel,
                Status = "running"
            };
            Save(session);

            // Fire-and-forget: the loop runs to completion (or failure) in the background and persists
            // the session after every iteration. Its own DI scope resolves the flow tools.
            _ = Task.Run(() => RunLoopAsync(session, effectiveBaseUrl, effectiveModel));

            return session;
        }

        /// <summary>The tool-calling loop: chat → execute tools → feed results back, until a final answer or the iteration cap.</summary>
        private async Task RunLoopAsync(AnalyzerSession session, string baseUrl, string model)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var flowTools = new FlowTools(
                    scope.ServiceProvider.GetRequiredService<StepFunctionService>(),
                    scope.ServiceProvider.GetRequiredService<WorkspaceStore>(),
                    scope.ServiceProvider.GetRequiredService<IConfiguration>());

                var messages = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = SystemPrompt },
                    new JObject { ["role"] = "user", ["content"] =
                        $"Scope: {session.Scope}\nInstruction: {NoInstructionPlaceholder(session.Instruction)}" }
                };
                var tools = BuildToolSchemas();

                for (var iteration = 1; iteration <= _options.MaxIterations; iteration++)
                {
                    session.Iterations = iteration;

                    var payload = new JObject
                    {
                        ["model"] = model,
                        ["messages"] = messages,
                        ["tools"] = tools,
                        ["tool_choice"] = "auto",
                        ["max_tokens"] = 8192,
                        ["temperature"] = 0.3
                    };

                    var response = await _chat.ChatAsync(baseUrl, payload, CancellationToken.None);
                    var choices = response["choices"] as JArray;
                    if (choices is not { Count: > 0 })
                        throw new InvalidOperationException("AI returned no choices.");
                    var choice = (JObject)choices[0];
                    var message = choice["message"] as JObject
                        ?? throw new InvalidOperationException("AI returned a choice without a message.");
                    var finishReason = (string?)choice["finish_reason"] ?? "";
                    var toolCalls = message["tool_calls"] as JArray;

                    if (finishReason == "tool_calls" && toolCalls is { Count: > 0 })
                    {
                        // Keep the full assistant message (content may carry reasoning text alongside the calls).
                        var assistantMsg = new JObject { ["role"] = "assistant", ["content"] = (string?)message["content"] ?? "" };
                        assistantMsg["tool_calls"] = toolCalls;
                        messages.Add(assistantMsg);

                        foreach (var tc in toolCalls)
                        {
                            var callId = (string?)tc["id"] ?? "";
                            var fn = tc["function"] as JObject;
                            var name = (string?)fn?["name"] ?? "";
                            var args = (string?)fn?["arguments"] ?? "{}";
                            var result = await DispatchToolAsync(session, flowTools, name, args);
                            session.ToolLog.Add(new ToolLogEntry
                            {
                                Iteration = iteration,
                                Tool = name,
                                Arguments = Truncate(args, ToolLogLimit),
                                Result = Truncate(result, ToolLogLimit)
                            });
                            messages.Add(new JObject
                            {
                                ["role"] = "tool",
                                ["tool_call_id"] = callId,
                                ["content"] = Truncate(result, ToolResultLimit)
                            });
                        }

                        Save(session); // persist after every iteration so progress survives a crash/restart
                        continue;
                    }

                    // No tool calls → the model delivered its final answer.
                    session.Status = "completed";
                    session.FinalAnswer = (string?)message["content"];
                    if (session.AnalysisMarkdown is null) session.AnalysisMarkdown = session.FinalAnswer;
                    session.UpdatedAt = DateTime.UtcNow;
                    Save(session);
                    _logger.LogInformation("Analyzer session {Id} completed after {Iterations} iterations", session.Id, iteration);
                    return;
                }

                session.Status = "failed";
                session.Error = "iteration limit reached without a final answer";
                session.UpdatedAt = DateTime.UtcNow;
                Save(session);
                _logger.LogWarning("Analyzer session {Id} hit the iteration limit ({Max})", session.Id, _options.MaxIterations);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                session.Status = "failed";
                session.Error = ex.Message;
                session.UpdatedAt = DateTime.UtcNow;
                _logger.LogError(ex, "Analyzer session {Id} failed", session.Id);
                try { Save(session); } catch (Exception saveEx) { _logger.LogError(saveEx, "Analyzer session {Id}: could not persist failure", session.Id); }
            }
        }

        private static string NoInstructionPlaceholder(string? instruction) =>
            string.IsNullOrWhiteSpace(instruction) ? "(none) — analyze and plan only" : instruction!;

        // ── Tool dispatch ──

        /// <summary>Execute one agent tool call. Every failure mode is returned as {"error": ...} JSON — never a throw.</summary>
        private async Task<string> DispatchToolAsync(AnalyzerSession session, FlowTools flowTools, string name, string argsJson)
        {
            try
            {
                switch (name)
                {
                    case "list_directory": return ListDirectory(argsJson);
                    case "search_files": return SearchFiles(argsJson);
                    case "read_file": return ReadFile(argsJson);
                    case "sql_query": return SqlQuery(argsJson);
                    case "list_flows": return flowTools.ListFlows();
                    case "get_flow":
                    {
                        var args = ParseArgs(argsJson);
                        var nameOrId = (string?)args["nameOrId"];
                        return string.IsNullOrWhiteSpace(nameOrId)
                            ? ErrorJson("nameOrId is required")
                            : flowTools.GetFlow(nameOrId!);
                    }
                    case "save_flow":
                    {
                        var args = ParseArgs(argsJson);
                        var flowName = (string?)args["name"];
                        var statesJson = (string?)args["statesJson"];
                        var description = (string?)args["description"];
                        if (string.IsNullOrWhiteSpace(flowName)) return ErrorJson("name is required");
                        if (string.IsNullOrWhiteSpace(statesJson)) return ErrorJson("statesJson is required");
                        var result = flowTools.SaveFlow(flowName!, statesJson!, null, description, null);
                        try
                        {
                            var parsed = JObject.Parse(result);
                            if (parsed["error"] is null && parsed["id"] is not null)
                                session.FlowsCreated.Add(new CreatedFlow { Name = flowName!, Id = (string)parsed["id"]! });
                        }
                        catch (JsonException) { /* unexpected shape — the raw result is still returned to the model */ }
                        return result;
                    }
                    case "submit_analysis":
                    {
                        var args = ParseArgs(argsJson);
                        var markdown = (string?)args["markdown"];
                        if (string.IsNullOrWhiteSpace(markdown)) return ErrorJson("markdown is required");
                        session.AnalysisMarkdown = markdown;
                        return OkJson();
                    }
                    case "submit_buildout_plan":
                    {
                        var args = ParseArgs(argsJson);
                        var markdown = (string?)args["markdown"];
                        if (string.IsNullOrWhiteSpace(markdown)) return ErrorJson("markdown is required");
                        session.BuildoutPlanMarkdown = markdown;
                        return OkJson();
                    }
                    default:
                        return ErrorJson($"unknown tool: {name}");
                }
            }
            catch (Exception ex)
            {
                return ErrorJson(ex.Message);
            }
        }

        // ── Scope-reading tools ──

        private static string ListDirectory(string argsJson)
        {
            var args = ParseArgs(argsJson);
            var path = (string?)args["path"];
            if (string.IsNullOrWhiteSpace(path)) return ErrorJson("path is required");
            if (!Directory.Exists(path)) return ErrorJson($"directory not found: {path}");

            var entries = new JArray();
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(path))
                {
                    if (entries.Count >= DirectoryEntryCap) break;
                    entries.Add(new JObject { ["name"] = Path.GetFileName(dir), ["kind"] = "directory", ["sizeBytes"] = 0 });
                }
                foreach (var file in Directory.EnumerateFiles(path))
                {
                    if (entries.Count >= DirectoryEntryCap) break;
                    var info = new FileInfo(file);
                    entries.Add(new JObject { ["name"] = info.Name, ["kind"] = "file", ["sizeBytes"] = info.Length });
                }
            }
            catch (Exception ex)
            {
                return ErrorJson(ex.Message);
            }
            return entries.ToString(Formatting.None);
        }

        private static string SearchFiles(string argsJson)
        {
            var args = ParseArgs(argsJson);
            var path = (string?)args["path"];
            var pattern = (string?)args["pattern"];
            var glob = (string?)args["glob"];
            if (string.IsNullOrWhiteSpace(path)) return ErrorJson("path is required");
            if (string.IsNullOrWhiteSpace(pattern)) return ErrorJson("pattern is required");

            Regex regex;
            try { regex = new Regex(pattern!, RegexOptions.Multiline); }
            catch (ArgumentException ex) { return ErrorJson($"invalid regex pattern: {ex.Message}"); }

            var matches = new JArray();
            var truncated = false;

            void ScanFile(string file)
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > SearchFileSkipBytes) return;
                    if (!TryDecodeUtf8(File.ReadAllBytes(file), out var text)) return; // binary — skip
                    var lines = text.Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        if (!regex.IsMatch(lines[i])) continue;
                        matches.Add(new JObject
                        {
                            ["file"] = file,
                            ["line"] = i + 1,
                            ["text"] = Truncate(lines[i].TrimEnd('\r'), 500)
                        });
                        if (matches.Count >= SearchMatchCap) { truncated = true; return; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Unreadable file — skip it, keep scanning.
                }
            }

            if (File.Exists(path))
            {
                ScanFile(path!);
            }
            else if (Directory.Exists(path))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(path!, string.IsNullOrWhiteSpace(glob) ? "*" : glob!, SearchOption.AllDirectories))
                    {
                        if (truncated) break;
                        ScanFile(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Enumeration hit an unreadable directory — report what was found so far.
                }
            }
            else
            {
                return ErrorJson($"path not found: {path}");
            }

            return new JObject { ["matches"] = matches, ["truncated"] = truncated }.ToString(Formatting.None);
        }

        private static string ReadFile(string argsJson)
        {
            var args = ParseArgs(argsJson);
            var path = (string?)args["path"];
            if (string.IsNullOrWhiteSpace(path)) return ErrorJson("path is required");
            if (!File.Exists(path)) return ErrorJson($"file not found: {path}");

            var maxBytes = args["maxBytes"] is { Type: JTokenType.Integer } mb ? Math.Max(1, (int)mb) : DefaultReadBytes;
            byte[] bytes;
            try
            {
                var info = new FileInfo(path!);
                bytes = new byte[Math.Min(info.Length, maxBytes)];
                using var fs = File.OpenRead(path!);
                fs.ReadExactly(bytes);
            }
            catch (IOException ex) { return ErrorJson(ex.Message); }

            // NUL byte in the head of the file → binary, not text.
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).IndexOf((byte)0) >= 0)
                return ErrorJson("file is not readable as text");

            var truncated = new FileInfo(path!).Length > maxBytes;
            string content;
            try { content = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            {
                if (!truncated) return ErrorJson("file is not readable as text");
                content = new UTF8Encoding(false).GetString(bytes); // the cap cut mid multi-byte character
            }
            return new JObject { ["path"] = path, ["content"] = content, ["truncated"] = truncated }.ToString(Formatting.None);
        }

        private string SqlQuery(string argsJson)
        {
            var args = ParseArgs(argsJson);
            var dataSource = (string?)args["dataSource"];
            var sql = (string?)args["sql"];
            if (string.IsNullOrWhiteSpace(dataSource)) return ErrorJson("dataSource is required");
            if (string.IsNullOrWhiteSpace(sql)) return ErrorJson("sql is required");

            // SELECT/WITH only — the agent must never mutate scope databases.
            var trimmedSql = sql!.TrimStart();
            var separator = trimmedSql.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '(' });
            var firstToken = separator < 0 ? trimmedSql : trimmedSql[..separator];
            if (!firstToken.Equals("select", StringComparison.OrdinalIgnoreCase)
                && !firstToken.Equals("with", StringComparison.OrdinalIgnoreCase))
                return ErrorJson("sql_query only allows SELECT/WITH");

            try
            {
                // Accept a logical SqlDataSources name, a literal path, or a sql:// URI.
                var source = dataSource!.TrimStart();
                if (source.StartsWith("sql://", StringComparison.OrdinalIgnoreCase)) source = source["sql://".Length..];
                var dbPath = SqlDataSourceResolver.Resolve(source, _sqlDataSources);

                using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql!;
                cmd.CommandTimeout = 60;
                using var reader = cmd.ExecuteReader();

                var rows = new JArray();
                var count = 0;
                while (reader.Read())
                {
                    count++;
                    if (rows.Count >= SqlRowCap) continue; // keep counting, stop capturing
                    var row = new JObject();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        row[reader.GetName(i)] = value is null ? null : JToken.FromObject(value);
                    }
                    rows.Add(row);
                }
                return new JObject { ["rows"] = rows, ["count"] = count }.ToString(Formatting.None);
            }
            catch (Exception ex)
            {
                return ErrorJson(ex.Message);
            }
        }

        // ── Tool schemas (OpenAI function-calling shape) ──

        private static JArray BuildToolSchemas() => new()
        {
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "list_directory",
                    ["description"] = "List the immediate contents of a directory on the server host (non-recursive, max 500 entries). Returns a JSON array of {name, kind: \"file\"|\"directory\", sizeBytes}.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["path"] = new JObject { ["type"] = "string", ["description"] = "Absolute directory path" }
                        },
                        ["required"] = new JArray { "path" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "search_files",
                    ["description"] = "Search for a regex pattern in text files. path may be a single file or a directory (scanned recursively); glob optionally restricts to file names like *.md. Returns {matches: [{file, line, text}], truncated} — at most 200 matches; files larger than 5 MB and binary files are skipped.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["path"] = new JObject { ["type"] = "string", ["description"] = "Absolute file or directory path" },
                            ["pattern"] = new JObject { ["type"] = "string", ["description"] = "Regex pattern (multiline)" },
                            ["glob"] = new JObject { ["type"] = "string", ["description"] = "Optional file-name glob filter, e.g. *.md" }
                        },
                        ["required"] = new JArray { "path", "pattern" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read a text file from the server host. Returns {path, content, truncated}; content is capped at maxBytes (default 200000). Binary or non-UTF-8 files return an error.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["path"] = new JObject { ["type"] = "string", ["description"] = "Absolute file path" },
                            ["maxBytes"] = new JObject { ["type"] = "integer", ["description"] = "Optional read cap in bytes" }
                        },
                        ["required"] = new JArray { "path" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "sql_query",
                    ["description"] = "Run a read-only SQL query against a local SQLite database. dataSource is a logical SqlDataSources name (e.g. fees) or a SQLite file path (the sql:// prefix is optional). Only SELECT/WITH statements are allowed. Returns {rows, count}; at most 500 rows are returned.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["dataSource"] = new JObject { ["type"] = "string", ["description"] = "Logical datasource name or SQLite file path" },
                            ["sql"] = new JObject { ["type"] = "string", ["description"] = "SELECT or WITH statement" }
                        },
                        ["required"] = new JArray { "dataSource", "sql" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "list_flows",
                    ["description"] = "List all flows registered on the StepFlow engine. Returns an array of {id, name, description, updatedAt}.",
                    ["parameters"] = new JObject { ["type"] = "object", ["properties"] = new JObject() }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "get_flow",
                    ["description"] = "Get a flow's metadata and full Amazon States Language definition as camelCase JSON. Accepts the flow id or name.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["nameOrId"] = new JObject { ["type"] = "string", ["description"] = "Flow id or name" }
                        },
                        ["required"] = new JArray { "nameOrId" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "save_flow",
                    ["description"] = "Create or replace a StepFlow flow (upsert by name) with an Amazon States Language definition. ONLY use this when the session instruction explicitly asks you to create flows. Returns {id, name, created, updatedAt}.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["name"] = new JObject { ["type"] = "string", ["description"] = "Unique flow name — descriptive kebab-case saying what the flow does (e.g. fetch-and-price-orders), not a generic name" },
                            ["statesJson"] = new JObject { ["type"] = "string", ["description"] = "ASL states object as a JSON string: { \"<stateName>\": { \"type\": \"Task\", ... }, ... }" },
                            ["description"] = new JObject { ["type"] = "string", ["description"] = "One or two sentences describing what the flow does end to end (recommended — derived summaries are a fallback, not a substitute)" }
                        },
                        ["required"] = new JArray { "name", "statesJson" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "submit_analysis",
                    ["description"] = "Submit the Markdown analysis report of the scope: what it is, its components (files, jobs, tables, procedures, endpoints), data flows, external interfaces. Call exactly once, before finishing.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["markdown"] = new JObject { ["type"] = "string", ["description"] = "The full Markdown report" }
                        },
                        ["required"] = new JArray { "markdown" }
                    }
                }
            },
            new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "submit_buildout_plan",
                    ["description"] = "Submit the Markdown StepFlow buildout plan: map each analyzed component to a flow (name, purpose, ASL states with resource URIs, inputs/outputs, gaps/risks). Call exactly once, before finishing.",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["markdown"] = new JObject { ["type"] = "string", ["description"] = "The full Markdown buildout plan" }
                        },
                        ["required"] = new JArray { "markdown" }
                    }
                }
            }
        };


        // ── Upload staging (scopes uploaded from the browser) ──

        private string UploadsDirectory => Path.Combine(_options.DataDirectory, "uploads");

        /// <summary>
        /// Stage browser-uploaded scope files under {DataDirectory}/uploads/{uploadId}/, preserving
        /// the sanitized relative sub-paths the browser reports (e.g. "folder/sub/file.md"). The
        /// returned Root is a normal directory and can be handed to StartAsync as the session scope.
        /// </summary>
        public async Task<StagedUpload> SaveUploadAsync(IEnumerable<IFormFile> files, CancellationToken ct)
        {
            var uploadId = Guid.NewGuid().ToString("N");
            var root = Path.Combine(UploadsDirectory, uploadId);
            Directory.CreateDirectory(root);
            var rootFull = Path.GetFullPath(root);
            var staged = new List<StagedFile>();
            var index = 0;
            foreach (var file in files)
            {
                var relative = SafeRelativePath(file.FileName);
                if (relative.Length == 0) relative = $"file-{++index}";
                var target = Path.GetFullPath(Path.Combine(rootFull, relative));
                if (!target.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidOperationException($"upload path escapes the staging directory: {file.FileName}");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using (var source = file.OpenReadStream())
                await using (var destination = File.Create(target))
                {
                    await source.CopyToAsync(destination, ct);
                }
                staged.Add(new StagedFile { Path = Path.GetRelativePath(rootFull, target), SizeBytes = file.Length });
            }
            if (staged.Count == 0)
            {
                Directory.Delete(root, recursive: true);
                throw new InvalidOperationException("the upload contained no files");
            }
            return new StagedUpload { UploadId = uploadId, Root = root, Files = staged };
        }

        /// <summary>
        /// Normalize a browser-supplied part filename into a safe relative path: forward slashes,
        /// drive/UNC roots stripped, "." and ".." segments dropped. Empty when nothing survives.
        /// </summary>
        internal static string SafeRelativePath(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var normalized = name.Replace('\\', '/').TrimStart('/');
            var root = Path.GetPathRoot(normalized);
            if (!string.IsNullOrEmpty(root)) normalized = normalized.Substring(root.Length);
            return string.Join(
                Path.DirectorySeparatorChar.ToString(),
                normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != "." && part != ".."));
        }

        // ── Session store (file-based under {DataDirectory}/sessions/) ──

        /// <summary>Persist a session (creates the sessions directory on demand).</summary>
        public void Save(AnalyzerSession session)
        {
            session.UpdatedAt = DateTime.UtcNow;
            Directory.CreateDirectory(SessionsDirectory);
            var json = JsonConvert.SerializeObject(session, McpJson.Settings);
            var path = SessionPath(session.Id);
            // Polling readers (Get/List) hold the file open for brief moments; a write landing in
            // that window hits a Windows sharing violation. Retry briefly instead of losing the update.
            for (var attempt = 1; ; attempt++)
            {
                try { File.WriteAllText(path, json); return; }
                catch (IOException) when (attempt < 10) { Thread.Sleep(20 * attempt); }
            }
        }

        /// <summary>Load one session; null when the id is unknown or the file is corrupt.</summary>
        public AnalyzerSession? Get(string id)
        {
            if (!IsSafeId(id)) return null;
            var path = SessionPath(id);
            if (!File.Exists(path)) return null;
            try { return JsonConvert.DeserializeObject<AnalyzerSession>(File.ReadAllText(path), McpJson.Settings); }
            catch (Exception ex) when (ex is JsonException or IOException) { return null; } // corrupt or mid-write: caller retries
        }

        /// <summary>All sessions, newest first, capped at 100.</summary>
        public List<AnalyzerSession> List()
        {
            if (!Directory.Exists(SessionsDirectory)) return new List<AnalyzerSession>();
            var sessions = new List<AnalyzerSession>();
            foreach (var file in Directory.EnumerateFiles(SessionsDirectory, "*.json"))
            {
                try
                {
                    var session = JsonConvert.DeserializeObject<AnalyzerSession>(File.ReadAllText(file), McpJson.Settings);
                    if (session != null) sessions.Add(session);
                }
                catch (Exception ex) when (ex is JsonException or IOException) { /* skip corrupt or mid-write session files */ }
            }
            return sessions.OrderByDescending(s => s.CreatedAt).Take(100).ToList();
        }

        /// <summary>Delete a session file; false when the id is unknown.</summary>
        public bool Delete(string id)
        {
            if (!IsSafeId(id)) return false;
            var path = SessionPath(id);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }

        private string SessionPath(string id) => Path.Combine(SessionsDirectory, id + ".json");

        /// <summary>Session ids are 32-hex GUID strings; reject anything that could escape the sessions directory.</summary>
        private static bool IsSafeId(string? id) =>
            !string.IsNullOrWhiteSpace(id) && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.Contains("..");

        // ── Small helpers ──

        private static JObject ParseArgs(string argsJson)
        {
            if (string.IsNullOrWhiteSpace(argsJson)) return new JObject();
            try { return JObject.Parse(argsJson); }
            catch (JsonException ex) { throw new ArgumentException($"tool arguments are not valid JSON: {ex.Message}"); }
        }

        private static bool TryDecodeUtf8(byte[] bytes, out string text)
        {
            text = "";
            if (bytes.Length == 0) return true;
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).IndexOf((byte)0) >= 0) return false; // NUL → binary
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static string Truncate(string? value, int limit)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Length <= limit ? value : value[..limit] + "…[truncated]";
        }

        private static string ErrorJson(string message) => JsonConvert.SerializeObject(new { error = message }, McpJson.Settings);

        private static string OkJson() => JsonConvert.SerializeObject(new { ok = true }, McpJson.Settings);
    }
}