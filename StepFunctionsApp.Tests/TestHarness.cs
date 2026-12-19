using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.DataExchange;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Shared wiring for the ASL/messaging test suites: one engine per test, every service real but
    /// pointed at a fresh temp workspace (EAV rows, SQLite DBs, flow-state checkpoints, human tasks,
    /// form definitions, data-exchange profiles), with the queue broker and all outbound HTTP faked.
    /// </summary>
    public sealed class TestEngine : IDisposable
    {
        public string Root { get; }
        public FakeQueueProvider FakeQueue { get; }
        public QueueDeduplicationStore Dedup { get; }
        public QueueMessageService QueueService { get; }
        public CompositeResourceInvoker Invoker { get; }
        public RuleEngineService RuleEngine { get; }
        public MicrosoftRulesEngineService MsRules { get; }
        public DuckDbTransformService DuckDb { get; }
        public EavRowStore EavRows { get; }
        public EavRegistryService EavRegistry { get; }
        public SshHostStore SshHosts { get; }
        public DataExchangeProfileStore Profiles { get; }
        public DiskHumanTaskStore HumanTasks { get; }
        public DiskFlowStateStore FlowState { get; }
        public JsonFileFormDefinitionStore Forms { get; }
        public StubHttpHandler Http { get; }
        public StepFunctionInterpreter Interpreter { get; }
        public StepFunctionService Service { get; }
        public MessagingOptions Messaging { get; }

        /// <summary>Shell handed to the interpreter; bound to the composite invoker once every dependency exists.</summary>
        public LateBoundInvoker LateInvoker { get; } = new();
        private readonly bool _ownsRoot;
        public TestEngine(Action<MessagingOptions>? configureMessaging = null, IDictionary<string, string>? config = null, bool autoResume = true, string? sharedRoot = null)
        {
            Root = sharedRoot ?? Path.Combine(Path.GetTempPath(), "stepflow-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _ownsRoot = sharedRoot == null;

            Http = new StubHttpHandler();
            var httpFactory = new StubHttpFactory(Http);

            Messaging = new MessagingOptions { Provider = "fake", DefaultWaitSeconds = 0 };
            configureMessaging?.Invoke(Messaging);

            FakeQueue = new FakeQueueProvider();
            Dedup = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            QueueService = new QueueMessageService(
                new IMessageQueueProvider[] { FakeQueue },
                Options.Create(Messaging),
                Dedup,
                NullLogger<QueueMessageService>.Instance);

            RuleEngine = new RuleEngineService(NullLogger<RuleEngineService>.Instance);
            MsRules = new MicrosoftRulesEngineService(NullLogger<MicrosoftRulesEngineService>.Instance);
            DuckDb = new DuckDbTransformService(NullLogger<DuckDbTransformService>.Instance);

            EavRegistry = new EavRegistryService();
            EavRegistry.Initialize(Path.Combine(Root, "eav_registry.json"));
            var domains = new JsonFileAttributeDomainStore(Path.Combine(Root, "attribute_domains.json"));
            var eavProvider = new CompositeEavEntityProvider(EavRegistry, domains);
            EavRows = new EavRowStore(NullLogger<EavRowStore>.Instance);
            EavRows.Initialize(Path.Combine(Root, "eav-data"));
            Profiles = new DataExchangeProfileStore(Root);
            var dataExchange = new DataExchangeExecutor(Profiles, DuckDb, httpFactory, NullLogger<DataExchangeExecutor>.Instance);

            HumanTasks = new DiskHumanTaskStore(Path.Combine(Root, "human-tasks"));
            FlowState = new DiskFlowStateStore(Path.Combine(Root, "flow-state"));
            Forms = new JsonFileFormDefinitionStore(Path.Combine(Root, "forms"));

            var scriptExecution = new ScriptExecutionService(NullLogger<ScriptExecutionService>.Instance);
            var ai = new AiDecisionService(httpFactory, NullLogger<AiDecisionService>.Instance);
            SshHosts = new SshHostStore(NullLogger<SshHostStore>.Instance);
            SshHosts.Initialize(Path.Combine(Root, "ssh_hosts.json")); // absent file → empty inventory, ssh:// fails with Ssh.HostNotFound
            var ssh = new SshCommandService(SshHosts, ai, NullLogger<SshCommandService>.Instance);
            var fetch = new FetchRemoteFilesService(SshHosts, NullLogger<FetchRemoteFilesService>.Instance);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection((config ?? new Dictionary<string, string>())
                    .Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)))
                .Build();

            Interpreter = new StepFunctionInterpreter(
                LateInvoker,
                NullLogger<StepFunctionInterpreter>.Instance,
                HumanTasks,
                Forms);

            Service = new StepFunctionService(
                Interpreter,
                new BpmnConverter(NullLogger<BpmnConverter>.Instance),
                NullLogger<StepFunctionService>.Instance,
                FlowState,
                Options.Create(new FlowStateOptions { Provider = "disk", DiskPath = Path.Combine(Root, "flow-state"), AutoResume = autoResume }),
                HumanTasks);

            Invoker = new CompositeResourceInvoker(
                httpFactory,
                RuleEngine,
                MsRules,
                DuckDb,
                eavProvider,
                scriptExecution,
                new Lazy<StepFunctionService>(() => Service),
                dataExchange,
                ssh,
                fetch,
                EavRows,
                QueueService,
                configuration,
                NullLogger<CompositeResourceInvoker>.Instance);

            LateInvoker.Inner = Invoker;
        }

        /// <summary>Registers an ASL definition (JSON string) and runs it synchronously to a terminal or Suspended state.</summary>
        public async Task<Execution> RunAsync(string definitionJson, JToken? input = null)
        {
            var definition = JObject.Parse(definitionJson).ToObject<StateMachineDefinition>()
                ?? throw new InvalidOperationException("Could not parse definition");
            var sm = Service.RegisterStateMachine($"test-flow-{Guid.NewGuid().ToString("N")[..8]}", definition);
            return await Service.ExecuteSyncAsync(sm.Id, input);
        }

        /// <summary>Registers a definition without running it; returns the state-machine id (for flow:// targets).</summary>
        public string Register(string definitionJson, string? name = null)
        {
            var definition = JObject.Parse(definitionJson).ToObject<StateMachineDefinition>()
                ?? throw new InvalidOperationException("Could not parse definition");
            return Service.RegisterStateMachine(name ?? "sub-flow", definition).Id;
        }

        public void Dispose()
        {
            if (!_ownsRoot) return; // shared roots (restart simulations) outlive the engine
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Breaks the interpreter → invoker → service → interpreter construction cycle: the interpreter
    /// holds this shell; the composite invoker is attached once every dependency exists.</summary>
    public sealed class LateBoundInvoker : IResourceInvoker
    {
        public IResourceInvoker? Inner { get; set; }
        public Task<JToken> InvokeAsync(string resource, JToken input, CancellationToken ct) =>
            (Inner ?? throw new InvalidOperationException("Invoker not bound yet"))
                .InvokeAsync(resource, input, ct);
    }

    /// <summary>
    /// In-memory IMessageQueueProvider: Send enqueues, Receive pops one unacked message (or null when
    /// empty), Ack/Discard are recorded. Failure injection for error-path tests.
    /// </summary>
    public sealed class FakeQueueProvider : IMessageQueueProvider
    {
        public const string ProviderName = "fake";

        private readonly ConcurrentDictionary<string, Queue<ReceivedQueueMessage>> _queues = new();
        private readonly object _lock = new();

        public string Name => ProviderName;

        /// <summary>Messages published through SendAsync, in order (with the target queue).</summary>
        public List<SentMessage> Sent { get; } = new();

        /// <summary>Delivery tags passed to AckAsync.</summary>
        public List<object> Acked { get; } = new();

        /// <summary>Delivery tags passed to DiscardAsync.</summary>
        public List<object> Discarded { get; } = new();

        /// <summary>waitSeconds seen by each ReceiveAsync call.</summary>
        public List<int> ReceiveWaits { get; } = new();

        /// <summary>When true, ReceiveAsync throws as if the queue does not exist on the broker.</summary>
        public bool QueueMissing { get; set; }

        /// <summary>When set, the next ReceiveAsync throws this exception (then clears).</summary>
        public Exception? FailNextReceiveWith { get; set; }

        public int EnsureCalls { get; private set; }
        public Task EnsureQueueAsync(string queue, CancellationToken ct) { EnsureCalls++; return Task.CompletedTask; }

        public Task<ReceivedQueueMessage?> ReceiveAsync(string queue, int waitSeconds, CancellationToken ct)
        {
            lock (_lock)
            {
                ReceiveWaits.Add(waitSeconds);
                if (QueueMissing)
                    throw new StepEngineException("Messaging.QueueNotFound", $"Queue '{queue}' does not exist");
                if (FailNextReceiveWith != null)
                {
                    var ex = FailNextReceiveWith;
                    FailNextReceiveWith = null;
                    throw ex;
                }
                if (_queues.TryGetValue(queue, out var q) && q.Count > 0)
                {
                    var msg = q.Dequeue();
                    msg.Queue = queue;
                    msg.DeliveryHandle = Guid.NewGuid().ToString("N");
                    return Task.FromResult<ReceivedQueueMessage?>(msg);
                }
                return Task.FromResult<ReceivedQueueMessage?>(null);
            }
        }

        public Task AckAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            lock (_lock) Acked.Add(message.DeliveryHandle!);
            return Task.CompletedTask;
        }

        public Task DiscardAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            lock (_lock) Discarded.Add(message.DeliveryHandle!);
            return Task.CompletedTask;
        }

        public Task<string?> SendAsync(string queue, QueueMessage message, CancellationToken ct)
        {
            lock (_lock)
            {
                Sent.Add(new SentMessage
                {
                    Queue = queue,
                    MessageId = message.MessageId,
                    Body = message.Body,
                    ContentType = message.ContentType,
                    Properties = message.Properties,
                });
                if (!_queues.TryGetValue(queue, out var q)) _queues[queue] = q = new Queue<ReceivedQueueMessage>();
                q.Enqueue(new ReceivedQueueMessage
                {
                    Queue = queue,
                    MessageId = message.MessageId,
                    Body = message.Body,
                    ContentType = message.ContentType,
                    Properties = new Dictionary<string, string>(message.Properties),
                });
                return Task.FromResult<string?>(message.MessageId);
            }
        }

        /// <summary>Preloads a message onto a queue as if an external producer had sent it.</summary>
        public void Preload(string queue, JToken body, string? messageId = null, string contentType = "application/json", IDictionary<string, string>? properties = null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None));
            lock (_lock)
            {
                if (!_queues.TryGetValue(queue, out var q)) _queues[queue] = q = new Queue<ReceivedQueueMessage>();
                q.Enqueue(new ReceivedQueueMessage
                {
                    Queue = queue,
                    MessageId = messageId,
                    Body = bytes,
                    ContentType = contentType,
                    Properties = properties ?? new Dictionary<string, string>(),
                });
            }
        }

        /// <summary>Preloads raw text bytes (no JSON re-serialization) — for text/plain bodies and poison-pill tests.</summary>
        public void PreloadText(string queue, string text, string? messageId = null, string contentType = "text/plain", IDictionary<string, string>? properties = null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            lock (_lock)
            {
                if (!_queues.TryGetValue(queue, out var q)) _queues[queue] = q = new Queue<ReceivedQueueMessage>();
                q.Enqueue(new ReceivedQueueMessage
                {
                    Queue = queue,
                    MessageId = messageId,
                    Body = bytes,
                    ContentType = contentType,
                    Properties = properties ?? new Dictionary<string, string>(),
                });
            }
        }
        /// <summary>A sent message plus the queue it was published to (test assertions route by queue).</summary>
        public sealed class SentMessage : QueueMessage
        {
            public string Queue { get; init; } = "";
        }
    }

    /// <summary>Programmable HttpMessageHandler for ai://, tool://, http(s):// and ssh safety-check calls.</summary>
    public sealed class StubHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bodyText = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(request);
                RequestBodies.Add(bodyText);
            }
            var response = Responder?.Invoke(request)
                ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
            return response;
        }
    }

    public sealed class StubHttpFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public StubHttpFactory(StubHttpHandler handler) => _client = new HttpClient(handler);
        public HttpClient CreateClient(string name) => _client;
    }

    /// <summary>Minimal IResourceInvoker for interpreter-level tests: scripted responses by resource prefix.</summary>
    public sealed class FakeInvoker : IResourceInvoker
    {
        private readonly Dictionary<string, Func<JToken, JToken>> _byPrefix = new();
        public List<string> Calls { get; } = new();

        public FakeInvoker On(string resourcePrefix, Func<JToken, JToken> respond)
        {
            _byPrefix[resourcePrefix] = respond;
            return this;
        }

        public FakeInvoker OnThrows(string resourcePrefix, StepEngineException ex)
        {
            _byPrefix[resourcePrefix] = _ => throw ex;
            return this;
        }

        /// <summary>Scripted transient failure: throws <paramref name="times"/> then returns <paramref name="result"/>.</summary>
        public FakeInvoker OnFlaky(string resourcePrefix, int times, JToken result)
        {
            var count = 0;
            _byPrefix[resourcePrefix] = _ =>
            {
                count++;
                if (count <= times) throw new StepEngineException("Flaky.Error", $"boom {count}");
                return result;
            };
            return this;
        }

        public Task<JToken> InvokeAsync(string resource, JToken input, CancellationToken ct)
        {
            lock (Calls) Calls.Add(resource);
            foreach (var kv in _byPrefix)
                if (resource.StartsWith(kv.Key, StringComparison.Ordinal))
                    return Task.FromResult(kv.Value(input));
            throw new StepEngineException("States.TaskFailed", $"Unknown resource scheme: {resource}");
        }
    }
}
