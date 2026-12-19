using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Controllers;
using StepFunctionsApp.DynamicApi;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using StepFunctionsApp.DataExchange;
using StepFunctionsApp.Workspace;
using StepFunctionsApp.Identity;
namespace StepFunctionsApp;

public class Program
{
    public static void Main(string[] args)
    {
        CreateHostBuilder(args).Build().Run();
    }

    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.UseStartup<Startup>();
            });
}
public class Startup
{
    private readonly IConfiguration _config;

    public Startup(IConfiguration config) => _config = config;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddControllersWithViews()
            .AddNewtonsoftJson(options =>
                options.SerializerSettings.ContractResolver = new KeyPreservingCamelCaseContractResolver());
        services.AddRazorPages();

        services.AddHttpClient();
        // AI proxy (AiProxyController): relays local LLM calls server-side so the browser never hits CORS on remote LAN endpoints.
        // 4-minute cap sits under docker-example nginx's proxy_read_timeout (300s) so we fail with a clean 502 before nginx cuts the connection.
        services.AddHttpClient("ai-proxy", client => client.Timeout = TimeSpan.FromMinutes(4));

        // Register EAV Registry Service
        var eavRegistry = new EavRegistryService();
        eavRegistry.Initialize(_config["Eav:RegistryPath"] ?? "eav_registry.json");
        services.AddSingleton(eavRegistry);
        // Rule-addressable EAV entities = registry ∪ attribute domains (domain store wins on name collision).
        services.AddSingleton<IEavEntityProvider, CompositeEavEntityProvider>();
        // Register SSH host inventory (curated remote hosts for ssh:// resources)
        var sshHostStore = new SshHostStore();
        sshHostStore.Initialize(_config["Ssh:HostsFile"] ?? "ssh_hosts.json");
        services.AddSingleton(sshHostStore);

        // Data Exchange subsystem - customer file -> internal schema pipeline (profiles + executor)
        services.Configure<DataExchangeOptions>(_config.GetSection(DataExchangeOptions.SectionName));

        // Workspace hierarchy (org → project → sub-project) with per-node ACLs — see Workspace/.
        services.Configure<WorkspaceOptions>(_config.GetSection(WorkspaceOptions.SectionName));
        services.AddSingleton(provider => new WorkspaceStore(
            provider.GetRequiredService<IOptions<WorkspaceOptions>>().Value.RootDirectory));
        services.AddSingleton<IWorkspaceAccessService, WorkspaceAccessService>();

        // Profile store is tree-aware: workspace root + legacy flat dir (DataExchange section) for backward compatibility.
        services.AddSingleton(provider =>
        {
            var workspace = provider.GetRequiredService<IOptions<WorkspaceOptions>>().Value;
            var dataExchange = provider.GetRequiredService<IOptions<DataExchangeOptions>>().Value;
            return new DataExchangeProfileStore(workspace.RootDirectory, dataExchange.ProfilesDirectory);
        });
        services.AddSingleton<DataExchangeExecutor>();
        services.AddSingleton<DataExchangeExecutionLog>();
        services.AddHostedService<DataExchangeFileMonitorService>();

        // StepFlow Services
        services.AddSingleton<RuleEngineService>();
        services.AddSingleton<MicrosoftRulesEngineService>();
        services.AddSingleton<DuckDbTransformService>();
        services.AddSingleton<ScriptExecutionService>();
        services.AddSingleton<AiDecisionService>();
        services.AddSingleton<SshCommandService>();
        services.AddSingleton<FetchRemoteFilesService>();
        // queue:// messaging — RabbitMQ (quorum queues) + Azure Service Bus providers behind the
        // shared QueueMessageService; duplicate-detection keys persist to flow-state/queue-dedup.json.
        services.Configure<MessagingOptions>(_config.GetSection(MessagingOptions.SectionName));
        services.AddSingleton<QueueDeduplicationStore>(provider =>
        {
            var store = new QueueDeduplicationStore(provider.GetRequiredService<ILogger<QueueDeduplicationStore>>());
            store.Initialize(_config["Messaging:DuplicateDetection:StorePath"] ?? QueueDeduplicationStore.DefaultPath);
            return store;
        });
        services.AddSingleton<RabbitMqQueueProvider>();
        services.AddSingleton<IMessageQueueProvider>(provider => provider.GetRequiredService<RabbitMqQueueProvider>());
        services.AddSingleton<AzureServiceBusQueueProvider>();
        services.AddSingleton<IMessageQueueProvider>(provider => provider.GetRequiredService<AzureServiceBusQueueProvider>());
        services.AddSingleton<QueueMessageService>();
        services.AddSingleton<IResourceInvoker, CompositeResourceInvoker>();
        // Named rule artifacts — persistent rule catalog (rules.json) + engine sync so
        // sql/ms-rules rules survive restarts and travel inside solution packages.
        services.AddSingleton<Rules.INamedRuleStore>(provider =>
        {
            var store = new Rules.JsonFileNamedRuleStore();
            store.Initialize(_config["Rules:Path"] ?? "rules.json");
            return store;
        });
        services.AddSingleton<Rules.NamedRuleManager>();

        // Solution packaging (export/import portable application packages — test -> prod deploy path).
        services.AddSingleton<Solutions.SolutionService>();
        services.AddSingleton<Forms.FormCaptureService>();
        services.AddSingleton<StepFunctionInterpreter>();
        services.AddSingleton<BpmnConverter>();

        // Register StepFunctionService as both singleton (for Controller injection) and HostedService (to run background executions)
        services.AddSingleton<StepFunctionService>();
        services.AddHostedService(provider => provider.GetRequiredService<StepFunctionService>());

        // Register Lazy<StepFunctionService> for CompositeResourceInvoker circular dependency resolution
        services.AddTransient<Lazy<StepFunctionService>>(provider =>
            new Lazy<StepFunctionService>(() => provider.GetRequiredService<StepFunctionService>()));

        // Durable flow-state store (disk by default; "redis" via the FlowState section in appsettings.json)
        services.Configure<FlowStateOptions>(_config.GetSection(FlowStateOptions.SectionName));
        services.AddSingleton<IFlowStateStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<FlowStateOptions>>().Value;
            return options.Provider.Equals("redis", StringComparison.OrdinalIgnoreCase)
                ? new RedisFlowStateStore(options.RedisConnection, provider.GetService<ILogger<RedisFlowStateStore>>())
                : new DiskFlowStateStore(options.DiskPath, provider.GetService<ILogger<DiskFlowStateStore>>());
        });

        // Human task subsystem — disk store, completion providers and the polling monitor (see StepFunctions/HumanTasks.cs)
        services.Configure<HumanTaskOptions>(_config.GetSection(HumanTaskOptions.SectionName));
        services.AddSingleton<IHumanTaskStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<HumanTaskOptions>>().Value;
            return new DiskHumanTaskStore(options.DiskPath, provider.GetService<ILogger<DiskHumanTaskStore>>());
        });
        services.AddSingleton<ApiCompletionProvider>();
        services.AddSingleton<FileMonitorCompletionProvider>();
        services.AddSingleton<IHumanTaskCompletionProvider>(provider => provider.GetRequiredService<ApiCompletionProvider>());
        services.AddSingleton<IHumanTaskCompletionProvider>(provider => provider.GetRequiredService<FileMonitorCompletionProvider>());
        services.AddHostedService<HumanTaskCompletionMonitorService>();

        // Form capture subsystem — provider-backed form definitions + attribute domains (FormData section in appsettings.json)
        services.Configure<FormDataOptions>(_config.GetSection(FormDataOptions.SectionName));
        services.AddSingleton<IFormDefinitionStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<FormDataOptions>>().Value;
            return options.Provider.Equals("sqlite", StringComparison.OrdinalIgnoreCase)
                ? new SqliteFormDefinitionStore(options.DatabasePath, provider.GetService<ILogger<SqliteFormDefinitionStore>>())
                : new JsonFileFormDefinitionStore("forms", provider.GetService<ILogger<JsonFileFormDefinitionStore>>());
        });
        services.AddSingleton<IAttributeDomainStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<FormDataOptions>>().Value;
            return options.Provider.Equals("sqlite", StringComparison.OrdinalIgnoreCase)
                ? new SqliteAttributeDomainStore(options.DatabasePath, provider.GetService<ILogger<SqliteAttributeDomainStore>>())
                : new JsonFileAttributeDomainStore("attribute_domains.json", provider.GetService<ILogger<JsonFileAttributeDomainStore>>());
        });
        // Dynamic API subsystem — user-defined REST endpoints backed by flows / attribute domains / EAV rows / data-exchange profiles.
        services.AddSingleton<IDynamicApiStore>(provider => new SqliteDynamicApiStore(
            provider.GetRequiredService<IOptions<FormDataOptions>>().Value.DatabasePath,
            provider.GetService<ILogger<SqliteDynamicApiStore>>()));
        services.AddSingleton<FlowResolver>();
        services.AddSingleton<DynamicApiDispatcher>();
        // Dynamic API hosting: management port + one scoped port per workspace node (DynamicApi section).
        var dynamicHosting = _config.GetSection(DynamicApiHostingOptions.SectionName).Get<DynamicApiHostingOptions>() ?? new();
        dynamicHosting.Validate(); // fail fast with a clear message before Kestrel tries to bind
        services.AddSingleton(dynamicHosting);
        services.Configure<KestrelServerOptions>(kestrel =>
        {
            void Bind(int port)
            {
                var address = (dynamicHosting.ListenAddress ?? "localhost").Trim();
                if (address is "" or "*" or "0.0.0.0") kestrel.ListenAnyIP(port);
                else if (address.Equals("localhost", StringComparison.OrdinalIgnoreCase)) kestrel.ListenLocalhost(port); // 127.0.0.1 + [::1], same as today's UseUrls
                else if (System.Net.IPAddress.TryParse(address, out var ip)) kestrel.Listen(ip, port);
                else throw new InvalidOperationException($"DynamicApi:ListenAddress '{address}' must be 'localhost', '*', or an IP literal");
            }
            Bind(dynamicHosting.ManagementPort);
            foreach (var ep in dynamicHosting.Endpoints) Bind(ep.Port);
        });
        services.AddSingleton<ISchemaDefinitionStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<FormDataOptions>>().Value;
            return options.Provider.Equals("sqlite", StringComparison.OrdinalIgnoreCase)
                ? new SqliteSchemaDefinitionStore(options.DatabasePath, provider.GetService<ILogger<SqliteSchemaDefinitionStore>>())
                : new JsonFileSchemaDefinitionStore(options.SchemasFile, provider.GetService<ILogger<JsonFileSchemaDefinitionStore>>());
        });
        // Captured form rows stay file-based (eav-data/) per the ask — mirrors the EAV registry registration above.
        var eavRowStore = new EavRowStore();
        eavRowStore.Initialize(_config["Eav:DataDirectory"] ?? "eav-data");
        services.AddSingleton(eavRowStore);

        // Decision Router — EAV-backed record triage: per-record LLM decision + first-match-wins
        // routes executing ASL flows (see DecisionRouter/). Config file is CWD-relative by default.
        services.AddSingleton<DecisionRouter.DecisionRouterConfigStore>(provider =>
            new DecisionRouter.DecisionRouterConfigStore(
                _config["DecisionRouter:ConfigPath"] ?? "decision_router.json",
                provider.GetService<ILogger<DecisionRouter.DecisionRouterConfigStore>>()));
        services.AddSingleton<DecisionRouter.DecisionRouterService>();

        // MCP (Model Context Protocol) endpoint for AI harnesses — see Mcp/FlowTools.cs.
        services.AddMcpServer()
            .WithHttpTransport()
            .WithTools<StepFunctionsApp.Mcp.FlowTools>()
            .WithTools<StepFunctionsApp.Mcp.DataExchangeTools>()
            .WithTools<StepFunctionsApp.Mcp.MetaDataTools>()
            .WithTools<StepFunctionsApp.Mcp.EavTools>()
            .WithTools<StepFunctionsApp.Mcp.DynamicApiTools>()
            .WithTools<StepFunctionsApp.Mcp.RuleTools>()
            .WithTools<StepFunctionsApp.Mcp.SolutionTools>()
            .WithTools<StepFunctionsApp.Mcp.HumanTaskTools>()
            .WithTools<StepFunctionsApp.Mcp.FormCaptureTools>()
            .WithTools<StepFunctionsApp.Mcp.FormTools>()
            .WithTools<StepFunctionsApp.Mcp.AnalyzerTools>()
            .WithTools<StepFunctionsApp.Mcp.VisualizationTools>();

        // Analyzer agent — server-side scope analysis + buildout planning (Analyzer/AnalyzerAgentService.cs).
        services.Configure<Analyzer.AnalyzerOptions>(_config.GetSection(Analyzer.AnalyzerOptions.SectionName));
        services.AddSingleton<Analyzer.IOpenAiChatClient, Analyzer.OpenAiChatClient>();
        services.AddSingleton<Analyzer.AnalyzerAgentService>();

        // ── Identity & authorization ──
        // Ports Windshift's account/authorization model (users, groups, scoped permissions, workspace roles,
        // sessions, PATs). Mode "standalone" runs a local copy of the model; "windshift" makes a Windshift
        // instance the identity master and validates credentials against it (a local shadow user is provisioned).
        services.Configure<IdentityOptions>(_config.GetSection(IdentityOptions.SectionName));
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
            var store = new IdentityStore(options.DatabasePath);
            store.Initialize(); // idempotent schema creation + permission/role seed
            return store;
        });
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<IdentityOptions>>().Value);
        services.AddSingleton<PermissionResolver>();
        services.AddSingleton<IIdentityProvider>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
            return options.IsIntegrationMode
                ? new WindshiftIdentityProvider(options,
                    provider.GetRequiredService<System.Net.Http.IHttpClientFactory>(),
                    provider.GetRequiredService<ILogger<WindshiftIdentityProvider>>())
                : new StandaloneIdentityProvider();
        });
        services.AddSingleton<IdentityService>();
    }
    public void Configure(IApplicationBuilder app, IHostEnvironment env)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        
        // One-time migration: legacy flat profiles → workspace/{Default}/{Default}/{Default}/data-exchange/.
        // Runs during Build(), guaranteed before any hosted service (incl. DataExchangeFileMonitorService) starts.
        WorkspaceMigration.Migrate(
            app.ApplicationServices.GetRequiredService<WorkspaceStore>(),
            (_config.GetSection(DataExchangeOptions.SectionName).Get<DataExchangeOptions>() ?? new DataExchangeOptions()).ProfilesDirectory,
            app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger("StepFunctionsApp.Workspace"),
            _config.GetSection(WorkspaceOptions.SectionName).Get<WorkspaceOptions>()?.DefaultNodeName ?? "Default");

        // Register every workspace-persisted flow into the in-memory registry at boot so GET /api/flows
        // reflects disk truth across restarts (FlowResolver already covers on-demand execution; this covers listing).
        var workspaceStore = app.ApplicationServices.GetRequiredService<WorkspaceStore>();
        var stepFunctionService = app.ApplicationServices.GetRequiredService<StepFunctionService>();
        var bootLogger = app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger("StepFunctionsApp.Workspace");
        foreach (var sub in workspaceStore.ListAllSubProjects())
        {
            foreach (var (flowId, meta) in workspaceStore.ListFlows(sub))
            {
                if (workspaceStore.LoadFlowDefinition(sub, flowId) is not { Length: > 0 } json) continue;
                try
                {
                    var def = JObject.Parse(json).ToObject<StateMachineDefinition>();
                    if (def == null || def.States.Count == 0) continue;
                    stepFunctionService.RegisterStateMachine(meta.Name, def, meta.Description, id: flowId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    bootLogger?.LogWarning(ex, "Skipping workspace flow '{Flow}' in sub-project '{Sub}' during boot registration", flowId, sub);
                }
            }
        }

        // Register persisted sql + ms-rules named rules with their engines so rule:// and rules://
        // flow resources keep working across restarts.
        app.ApplicationServices.GetRequiredService<Rules.NamedRuleManager>().SyncAllWithEngines();

        // Serve static files (JS, CSS) from dist/ directory
        var distPath = ResolveDistPath();
        if (Directory.Exists(distPath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(distPath),
                RequestPath = ""
            });
        }
        
        // Serve wwwroot (standalone form-capture page) even when dist/ doesn't exist.
        app.UseStaticFiles();
        
        app.UseRouting();

        // Resolve the authenticated principal (session cookie or PAT bearer) for identity-aware endpoints.
        app.UseMiddleware<AuthMiddleware>();
        // Scoped business-unit/project ports: serve only that node's dynamic API surface plus health; everything else 404s.
        var hostingOptions = app.ApplicationServices.GetRequiredService<DynamicApiHostingOptions>();
        app.Use(async (context, next) =>
        {
            var binding = hostingOptions.BindingForPort(context.Connection.LocalPort);
            if (binding == null) { await next(); return; } // management port → full surface
            var path = context.Request.Path.Value ?? "";
            bool allowed = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
                || (path.StartsWith("/api/dynamic/", StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWith("/api/dynamic/apis", StringComparison.OrdinalIgnoreCase)); // /apis* is management CRUD — never exposed on node ports
            if (!allowed)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"Not found on this endpoint\"}");
                return;
            }
            await next();
        });
        app.UseEndpoints(endpoints =>
        {
            // MCP (Model Context Protocol) endpoint for AI harnesses (Streamable HTTP).
            endpoints.MapMcp("/mcp");

            // Health check: liveness + flow-state store status (operators use this to detect a dead backend)
            endpoints.Map("/api/health", async context =>
            {
                var stepService = context.RequestServices.GetRequiredService<StepFunctionService>();
                var store = context.RequestServices.GetRequiredService<IFlowStateStore>();
                var formStore = context.RequestServices.GetRequiredService<IFormDefinitionStore>();
                var domainStore = context.RequestServices.GetRequiredService<IAttributeDomainStore>();
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                {
                    status = "healthy",
                    runningExecutions = stepService.RunningExecutionCount,
                    registeredFlows = stepService.ListStateMachines().Count,
                    flowStateProvider = store.ProviderName,
                    formDataProvider = formStore.ProviderName + "/" + domainStore.ProviderName
                }));
            });
            
            endpoints.MapControllerRoute(
                name: "default",
                pattern: "{controller}/{action=Index}/{id?}");

            // Dynamic API surface — OpenAPI spec + catch-all dispatcher. Literal routes above win over the catch-all.
            var dynamicApis = app.ApplicationServices.GetRequiredService<IDynamicApiStore>();
            endpoints.Map("/api/dynamic/openapi.json", context =>
            {
                var domains = context.RequestServices.GetRequiredService<IAttributeDomainStore>();
                var hosting = context.RequestServices.GetRequiredService<DynamicApiHostingOptions>();
                var binding = hosting.BindingForPort(context.Connection.LocalPort);
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(DynamicApiOpenApiGenerator.Build(dynamicApis.GetAll(binding?.NodePath), domains).ToString(Formatting.None));
            });
            // Operator view of port → node bindings (NGINX config authoring aid).
            endpoints.Map("/api/dynamic/endpoints", context =>
            {
                var hosting = context.RequestServices.GetRequiredService<DynamicApiHostingOptions>();
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(JsonConvert.SerializeObject(new
                {
                    managementPort = hosting.ManagementPort,
                    listenAddress = hosting.ListenAddress,
                    endpoints = hosting.Endpoints.Select(e => new { port = e.Port, nodePath = e.NodePath })
                }, Formatting.None));
            });
            var dynamicDispatcher = app.ApplicationServices.GetRequiredService<DynamicApiDispatcher>();
            endpoints.Map("/api/dynamic/{**rest}", async context => await dynamicDispatcher.HandleAsync(context));
            
            // Serve Step Functions Builder on root path
            var builderHtml = GetBuilderHtml(distPath);
            endpoints.Map("/", context =>
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.WriteAsync(builderHtml);
                return Task.CompletedTask;
            });
        });
    }


    /// <summary>
    /// Resolves the built UI directory: the canonical `dist` next to the process CWD
    /// first, then walking up from CWD for a `dist` or a sibling `StepFlow-UI/dist`.
    /// Dev runs from bin/... or any subdirectory then still serve the real UI
    /// instead of the "Builder HTML not found" fallback page.
    /// </summary>
    private static string ResolveDistPath()
    {
        var cwd = Directory.GetCurrentDirectory();
        var local = Path.Combine(cwd, "dist");
        if (Directory.Exists(local)) return local;
        var dir = cwd;
        for (var depth = 0; depth < 6; depth++)
        {
            var parent = Directory.GetParent(dir);
            if (parent == null) break;
            dir = parent.FullName;
            var candidate = Path.Combine(dir, "dist");
            if (Directory.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir, "StepFlow-UI", "dist");
            if (Directory.Exists(candidate)) return candidate;
        }
        return local; // keep the original path so the fallback message stays accurate
    }

    private string GetBuilderHtml(string distPath)
    {
        string indexPath = Path.Combine(distPath, "index.html");
        if (File.Exists(indexPath))
        {
            return File.ReadAllText(indexPath);
        }
        
        return "<html><body>Builder HTML not found - please run 'npm run build' first</body></html>";
    }

}


