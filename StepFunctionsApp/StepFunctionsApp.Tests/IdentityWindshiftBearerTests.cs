using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Identity;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Windshift integration mode (Identity:Mode=windshift): Windshift-issued bearer tokens (PAT / OAuth crw_)
    /// are accepted via POST {Identity:Windshift:BaseUrl}/rest/api/v2/auth/introspect (the contract in
    /// IDENTITY-AND-AUTHORIZATION.md §3.3: service-PAT-authenticated, token in body, {data:{active}} envelope),
    /// mapped onto a local shadow user, and cached briefly by token hash.
    /// A loopback HttpListener stands in for the Windshift master (same pattern as AiProxyEndpointTests).
    /// Fail closed: active:false, unparseable responses, and an unreachable master all yield 401. Local session
    /// cookies and local PATs keep working in integration mode too (password-proxy login path).
    /// </summary>
    public sealed class IdentityWindshiftBearerTests : IClassFixture<IdentityWindshiftBearerTests.Factory>
    {
        private readonly Factory _factory;

        public IdentityWindshiftBearerTests(Factory factory) => _factory = factory;

        // ── bearer resolution ───────────────────────────────────────────────

        [Fact]
        public async Task ValidBearer_ResolvesPrincipal_AndProvisionsShadowUser()
        {
            using var client = BearerClient("crw_user_token");

            var me = await client.GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            var body = JObject.Parse(await me.Content.ReadAsStringAsync());
            Assert.Equal("harness-user", body["username"]!.ToObject<string>()!);
            Assert.Equal("harness@windshift.local", body["email"]!.ToObject<string>()!);
            Assert.Equal("windshift", body["authMethod"]!.ToObject<string>()!);
            Assert.False(body["isSystemAdmin"]!.ToObject<bool>());
            Assert.False(body["isAgent"]!.ToObject<bool>());

            // Windshift-asserted effective permissions and memberships land on the principal.
            var globalPermissions = body["globalPermissions"]!.ToObject<List<string>>()!;
            Assert.Contains("workspace.create", globalPermissions);
            Assert.Contains("user.list", globalPermissions);
            var groups = body["groups"]!.ToObject<List<string>>()!;
            Assert.Contains("support-supervisors", groups);

            // The shadow user is provisioned locally (grants/groups/roles hang off that record).
            var users = JArray.Parse(await (await client.GetAsync("/api/identity/users")).Content.ReadAsStringAsync());
            Assert.Contains(users.OfType<JObject>(), u => u["username"]?.ToObject<string>() == "harness-user");
        }

        [Fact]
        public async Task AdminBearer_MapsSystemAdmin()
        {
            using var client = BearerClient("crw_admin_token");

            var body = JObject.Parse(await (await client.GetAsync("/api/identity/auth/me")).Content.ReadAsStringAsync());
            Assert.Equal("harness-admin", body["username"]!.ToObject<string>()!);
            Assert.True(body["isSystemAdmin"]!.ToObject<bool>());
            var globalPermissions = body["globalPermissions"]!.ToObject<List<string>>()!;
            Assert.Contains("system.admin", globalPermissions);
        }

        [Fact]
        public async Task AgentBearer_MapsIsAgentAndKeepsOwnerGroups()
        {
            using var client = BearerClient("crw_agent_token");

            var body = JObject.Parse(await (await client.GetAsync("/api/identity/auth/me")).Content.ReadAsStringAsync());
            Assert.Equal("stepflow-agent", body["username"]!.ToObject<string>()!);
            Assert.True(body["isAgent"]!.ToObject<bool>());
            // Groups asserted by introspection are the owner's memberships.
            var groups = body["groups"]!.ToObject<List<string>>()!;
            Assert.Contains("integrations", groups);
        }

        [Fact]
        public async Task RepeatedBearer_UsesCachedResolution()
        {
            using var client = BearerClient("crw_user_token");
            var before = Volatile.Read(ref _factory.Windshift.IntrospectCalls);

            for (var i = 0; i < 3; i++)
            {
                var me = await client.GetAsync("/api/identity/auth/me");
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            }

            var after = Volatile.Read(ref _factory.Windshift.IntrospectCalls);
            // 60s TTL cache: three authenticated calls produce at most one introspect (zero when an earlier
            // test already resolved this token). Without the cache this would be three.
            Assert.True(after - before <= 1, $"expected cached resolution (≤1 introspect for 3 calls), got {after - before}");
        }

        // ── fail closed ─────────────────────────────────────────────────────

        [Fact]
        public async Task InvalidBearer_Unauthenticated()
        {
            using var client = BearerClient("crw_unknown_token"); // stub answers active:false

            var resp = await client.GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        [Fact]
        public async Task UnparseableIntrospection_Unauthenticated()
        {
            using var client = BearerClient("crw_garbage_token"); // stub answers 200 with non-JSON body

            var resp = await client.GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // ── local credentials keep working in integration mode ─────────────

        [Fact]
        public async Task PasswordProxyLogin_MintsLocalPat_WhichAuthenticates()
        {
            using var loginClient = _factory.CreateClient();

            // Password-proxy login: Windshift validates, StepFlow provisions the shadow user + session.
            var login = await loginClient.PostAsJsonAsync("/api/identity/auth/login",
                new { emailOrUsername = "proxy-user", password = "any-password" });
            var loginBody = JObject.Parse(await login.Content.ReadAsStringAsync());
            Assert.True(loginBody["success"]!.ToObject<bool>());
            Assert.Equal("proxy-user", loginBody["user"]!["username"]!.ToObject<string>()!);

            // The session cookie can mint a local PAT…
            var tokenResp = await loginClient.PostAsJsonAsync("/api/identity/api-tokens",
                new { name = "local-pat", permissions = new[] { "workspace.create" } });
            Assert.Equal(HttpStatusCode.OK, tokenResp.StatusCode);
            var pat = JObject.Parse(await tokenResp.Content.ReadAsStringAsync())["token"]!.ToObject<string>()!;
            Assert.StartsWith("sfp_", pat);

            // …and the local PAT authenticates without touching Windshift (authMethod "pat").
            using var patClient = _factory.CreateClient();
            patClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pat);
            var me = JObject.Parse(await (await patClient.GetAsync("/api/identity/auth/me")).Content.ReadAsStringAsync());
            Assert.Equal("proxy-user", me["username"]!.ToObject<string>()!);
            Assert.Equal("pat", me["authMethod"]!.ToObject<string>()!);
        }

        // ── helpers ────────────────────────────────────────────────────────

        private HttpClient BearerClient(string token)
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        // ── fake Windshift master (loopback HttpListener) ──────────────────

        /// <summary>
        /// Stands in for the Windshift identity master: serves POST /rest/api/v2/auth/introspect (service-PAT
        /// caller, token in body → canned {data:{active}} envelope) plus the password-proxy login surfaces
        /// (POST /api/auth/login, GET /api/auth/me). Counts introspect calls for the cache test.
        /// </summary>
        public sealed class FakeWindshift : IAsyncDisposable
        {
            public string BaseUrl { get; }

            /// <summary>Total introspect requests received (Interlocked-incremented; read via Volatile.Read).</summary>
            public int IntrospectCalls;

            private readonly HttpListener _listener = new();
            private readonly Task _loop;

            public FakeWindshift()
            {
                BaseUrl = $"http://127.0.0.1:{GetFreePort()}";
                _listener.Prefixes.Add($"{BaseUrl}/");
                _listener.Start();
                _loop = Task.Run(LoopAsync);
            }

            public static int GetFreePort()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return port;
            }

            private async Task LoopAsync()
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { break; } // listener stopped
                    _ = Task.Run(() => HandleAsync(context));
                }
            }

            private async Task HandleAsync(HttpListenerContext context)
            {
                try
                {
                    var path = context.Request.Url!.AbsolutePath;

                    if (path == "/rest/api/v2/auth/introspect" && context.Request.HttpMethod == "POST")
                    {
                        Interlocked.Increment(ref IntrospectCalls);
                        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                        var bodyJson = reader.ReadToEnd();
                        var (status, body) = Introspect(context.Request.Headers["Authorization"], bodyJson);
                        WriteJson(context, status, body);
                        return;
                    }

                    if (path == "/api/auth/login" && context.Request.HttpMethod == "POST")
                    {
                        // Windshift validates the password and opens a Windshift-side session cookie.
                        context.Response.AddHeader("Set-Cookie", "session=fake-windshift-session; path=/");
                        WriteJson(context, 200, """{"success":true}""");
                        return;
                    }

                    if (path == "/api/auth/me")
                    {
                        WriteJson(context, 200, """{"username":"proxy-user","email":"proxy@windshift.local","is_admin":false}""");
                        return;
                    }

                    WriteJson(context, 404, """{"error":"not found"}""");
                }
                catch { /* connection dropped — ignore */ }
            }

            /// <summary>Canned introspection responses keyed by the body token — the wire contract
            /// ({data:{active,…}}, IDENTITY-AND-AUTHORIZATION.md §3.3). Caller must present the service PAT.</summary>
            private static (int Status, string Body) Introspect(string? authorization, string bodyJson)
            {
                if (authorization != "Bearer svc-pat")
                {
                    return (401, """{"error":"missing service credential"}""");
                }

                string? token = null;
                try { token = System.Text.Json.JsonDocument.Parse(bodyJson).RootElement.GetProperty("token").GetString(); }
                catch { /* unparseable body — fall through to inactive */ }

                return token switch
                {
                    "crw_user_token" => (200, """
                        {"data":{"active":true,"user_id":42,"username":"harness-user","email":"harness@windshift.local",
                         "is_agent":false,"on_behalf_of":null,"has_system_admin":false,
                         "permissions":["workspace.create","user.list"],
                         "groups":[{"id":1,"name":"support-supervisors"}]}}
                        """),
                    "crw_admin_token" => (200, """
                        {"data":{"active":true,"user_id":7,"username":"harness-admin","email":"admin@windshift.local",
                         "is_agent":false,"on_behalf_of":null,"has_system_admin":true,
                         "permissions":["system.admin","workspace.create"],"groups":[]}}
                        """),
                    "crw_agent_token" => (200, """
                        {"data":{"active":true,"user_id":99,"username":"stepflow-agent","email":"agent@windshift.local",
                         "is_agent":true,
                         "on_behalf_of":{"user_id":5,"username":"human-owner","email":"owner@windshift.local"},
                         "has_system_admin":false,"permissions":["workspace.create"],
                         "groups":[{"id":2,"name":"integrations"}]}}
                        """),
                    "crw_garbage_token" => (200, "this is not json"),
                    _ => (200, """
                        {"data":{"active":false,"reason":"invalid or expired token","permissions":[],"groups":[]}}
                        """),
                };
            }

            private static void WriteJson(HttpListenerContext context, int status, string body)
            {
                var buffer = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                context.Response.OutputStream.Write(buffer);
                context.Response.Close();
            }

            public async ValueTask DisposeAsync()
            {
                _listener.Stop();
                try { await _loop; } catch { /* best effort */ }
            }
        }

        // ── test host factory (integration mode, stubbed master) ───────────

        public sealed class Factory : WebApplicationFactory<Program>
        {
            private readonly string _root = Path.Combine(Path.GetTempPath(), "stepflow-identity-integration-tests", Guid.NewGuid().ToString("N"));

            /// <summary>The stubbed Windshift master; lives as long as this factory.</summary>
            public FakeWindshift Windshift { get; } = new();

            protected override void ConfigureWebHost(IWebHostBuilder builder) =>
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [FlowStateOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state"),
                        [HumanTaskOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state", "human-tasks"),
                        [IdentityOptions.SectionName + ":Mode"] = "windshift",
                        [IdentityOptions.SectionName + ":DatabasePath"] = Path.Combine(_root, "identity.db"),
                        [IdentityOptions.SectionName + ":Enforce"] = "true",
                        [IdentityOptions.SectionName + ":Windshift:BaseUrl"] = Windshift.BaseUrl,
                        [IdentityOptions.SectionName + ":Windshift:CacheSeconds"] = "60",
                        [IdentityOptions.SectionName + ":Windshift:ServiceToken"] = "svc-pat",
                    }));

            protected override void Dispose(bool disposing)
            {
                Windshift.DisposeAsync().AsTask().GetAwaiter().GetResult();
                base.Dispose(disposing);
                try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Fail-closed guarantee at the transport layer: when the Windshift master is unreachable, a
    /// Windshift bearer must never authenticate (no partial identity, no cached fallback).
    /// </summary>
    public sealed class IdentityIntegrationFailClosedTests : IClassFixture<IdentityIntegrationFailClosedTests.DeadMasterFactory>
    {
        private readonly DeadMasterFactory _factory;

        public IdentityIntegrationFailClosedTests(DeadMasterFactory factory) => _factory = factory;

        [Fact]
        public async Task UnreachableMaster_Bearer_Unauthenticated()
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "crw_user_token");

            var resp = await client.GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        public sealed class DeadMasterFactory : WebApplicationFactory<Program>
        {
            private readonly string _root = Path.Combine(Path.GetTempPath(), "stepflow-identity-dead-master-tests", Guid.NewGuid().ToString("N"));

            // A loopback port nothing listens on — introspection transport fails with connection refused.
            private readonly string _deadBaseUrl = $"http://127.0.0.1:{FakeWindshiftPort()}";

            private static string FakeWindshiftPort()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return port.ToString();
            }

            protected override void ConfigureWebHost(IWebHostBuilder builder) =>
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [FlowStateOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state"),
                        [HumanTaskOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state", "human-tasks"),
                        [IdentityOptions.SectionName + ":Mode"] = "windshift",
                        [IdentityOptions.SectionName + ":DatabasePath"] = Path.Combine(_root, "identity.db"),
                        [IdentityOptions.SectionName + ":Enforce"] = "true",
                        [IdentityOptions.SectionName + ":Windshift:BaseUrl"] = _deadBaseUrl,
                        [IdentityOptions.SectionName + ":Windshift:ServiceToken"] = "svc-pat",
                    }));

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}