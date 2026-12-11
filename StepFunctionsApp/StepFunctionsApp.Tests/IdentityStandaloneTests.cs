using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Identity;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Standalone-mode identity: first-run setup → cookie login → PAT issuance → authenticated calls
    /// (Enforce=true rejects anonymous requests), RequirePermissionFilter allow/deny semantics, and the
    /// plain REST group CRUD surface (design §3.1 item 3 — Windshift does groups over SCIM only, the port
    /// adds REST routes). Runs in-process via WebApplicationFactory with an isolated identity database.
    /// </summary>
    public sealed class IdentityStandaloneTests : IClassFixture<IdentityStandaloneTests.Factory>
    {
        private const string AdminEmail = "admin@stepflow.local";
        private const string AdminUsername = "admin";
        private const string AdminPassword = "Admin123!";

        private readonly Factory _factory;
        private readonly HttpClient _client;

        public IdentityStandaloneTests(Factory factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
        }

        // ── setup → login → PAT → authenticated call ───────────────────────

        [Fact]
        public async Task Standalone_SetupLogin_Pat_AuthenticatedCall_Succeeds()
        {
            var adminId = await SetupAndLoginAsync();

            // Grant a second global permission (workspace.create is a seeded catalog key), then mint a PAT
            // scoped to it — the token's own scope caps the effective permissions.
            var grant = await _client.PostAsJsonAsync($"/api/identity/users/{adminId}/permissions",
                new { permission = "workspace.create" });
            Assert.Equal(HttpStatusCode.OK, grant.StatusCode);

            var tokenBody = await CreatePatAsync(_client, "standalone-pat", new[] { "workspace.create" });
            var pat = tokenBody["token"]!.ToObject<string>()!;
            Assert.StartsWith("sfp_", pat);

            using var patClient = _factory.CreateClient();
            patClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pat);

            var me = await patClient.GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            var body = JObject.Parse(await me.Content.ReadAsStringAsync());
            Assert.Equal(adminId, body["userId"]!.ToObject<int>());
            Assert.Equal(AdminUsername, body["username"]!.ToObject<string>()!);
            Assert.Equal("pat", body["authMethod"]!.ToObject<string>()!);
            // Scope cap: system.admin (granted at setup) survives only inside the token's scope, so it is
            // filtered out; the scoped workspace.create survives.
            var globalPermissions = body["globalPermissions"]!.ToObject<List<string>>()!;
            Assert.Contains("workspace.create", globalPermissions);
            Assert.DoesNotContain("system.admin", globalPermissions);
            Assert.False(body["isSystemAdmin"]!.ToObject<bool>());

            // Another authenticated surface with the same PAT.
            var groups = await patClient.GetAsync("/api/identity/groups");
            Assert.Equal(HttpStatusCode.OK, groups.StatusCode);
        }

        [Fact]
        public async Task Enforce_AnonymousProtectedCall_Returns401()
        {
            // The factory runs with Identity:Enforce=true, so an unauthenticated request to a
            // protected route is rejected before any controller runs.
            await SetupAndLoginAsync(); // ensure the store is initialized (setup state must not matter)

            var resp = await _factory.CreateClient().GetAsync("/api/identity/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // ── RequirePermissionFilter semantics (the 403 seam) ───────────────

        [Fact]
        public async Task RequirePermissionFilter_DeniesMissingPermission_AllowsHeld()
        {
            var principal = new AuthenticatedPrincipal { UserId = 1, Username = "u", AuthMethod = "pat" };
            principal.GlobalPermissions.Add("items:read");
            principal.WorkspacePermissions["/org/project"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "items:edit" };

            // Global permission the principal does not hold → 403 (ForbidResult).
            Assert.IsType<ForbidResult>(RunFilter(principal, "items:write", nodePath: null));
            // Global permission the principal holds → allowed.
            Assert.Null(RunFilter(principal, "items:read", nodePath: null));
            // Workspace-scoped: allowed on the node with the grant, denied on a node without it.
            Assert.Null(RunFilter(principal, "items:edit", nodePath: "/org/project"));
            Assert.IsType<ForbidResult>(RunFilter(principal, "items:edit", nodePath: "/org/other"));
        }

        private static IActionResult? RunFilter(AuthenticatedPrincipal principal, string permission, string? nodePath)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Items[AuthMiddleware.ItemKey] = principal;
            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
            var filterContext = new AuthorizationFilterContext(actionContext, new List<IFilterMetadata>());
            new RequirePermissionFilter(permission, nodePath).OnAuthorization(filterContext);
            return filterContext.Result;
        }

        // ── group CRUD round-trip (REST port of Windshift's SCIM-only groups) ──

        [Fact]
        public async Task GroupCrud_RoundTrip()
        {
            var adminId = await SetupAndLoginAsync();

            // Create.
            var created = await PostJsonAsync(_client, "/api/identity/groups", new { name = "support-supervisors", description = "Support supervisors" });
            var groupId = created["id"]!.ToObject<int>();
            Assert.Equal("support-supervisors", created["name"]!.ToObject<string>()!);
            Assert.Equal("Support supervisors", created["description"]!.ToObject<string>()!);

            // Duplicate name is rejected.
            var duplicate = await _client.PostAsJsonAsync("/api/identity/groups", new { name = "support-supervisors" });
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

            // Add a member, then list members.
            var addMember = await _client.PostAsJsonAsync($"/api/identity/groups/{groupId}/members", new { userId = adminId });
            Assert.Equal(HttpStatusCode.OK, addMember.StatusCode);
            var members = JArray.Parse(await (await _client.GetAsync($"/api/identity/groups/{groupId}/members")).Content.ReadAsStringAsync());
            var single = Assert.Single(members.OfType<JObject>());
            Assert.Equal(adminId, single["userId"]!.ToObject<int>());
            Assert.Equal(AdminUsername, single["username"]!.ToObject<string>()!);

            // Update.
            var updated = await PutJsonAsync(_client, $"/api/identity/groups/{groupId}",
                new { name = "support-supervisors-v2", description = "Renamed", isActive = true });
            Assert.Equal("support-supervisors-v2", updated["name"]!.ToObject<string>()!);
            Assert.Equal("Renamed", updated["description"]!.ToObject<string>()!);

            // List shows the group.
            var groups = JArray.Parse(await (await _client.GetAsync("/api/identity/groups")).Content.ReadAsStringAsync());
            Assert.Contains(groups.OfType<JObject>(), g => g["id"]!.ToObject<int>() == groupId);

            // Remove the member.
            var removeMember = await _client.DeleteAsync($"/api/identity/groups/{groupId}/members/{adminId}");
            Assert.Equal(HttpStatusCode.OK, removeMember.StatusCode);
            var membersAfter = JArray.Parse(await (await _client.GetAsync($"/api/identity/groups/{groupId}/members")).Content.ReadAsStringAsync());
            Assert.Empty(membersAfter.OfType<JObject>());

            // Delete the group; fetching it afterwards is a clean 400.
            var deleted = await _client.DeleteAsync($"/api/identity/groups/{groupId}");
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            var gone = await _client.GetAsync($"/api/identity/groups/{groupId}");
            Assert.Equal(HttpStatusCode.BadRequest, gone.StatusCode);
        }

        // ── helpers ────────────────────────────────────────────────────────

        /// <summary>Runs first-run setup (once per factory), logs in via the password path, returns the admin user id.</summary>
        private async Task<int> SetupAndLoginAsync()
        {
            var setup = await _client.PostAsJsonAsync("/api/identity/setup/complete", new
            {
                email = AdminEmail, username = AdminUsername, password = AdminPassword,
                firstName = "Ada", lastName = "Lovelace",
            });
            // 400 when setup already ran (another test in this class); either way the admin exists afterwards.
            Assert.True(setup.StatusCode == HttpStatusCode.OK || setup.StatusCode == HttpStatusCode.BadRequest,
                $"setup failed: {setup.StatusCode}");

            var login = await _client.PostAsJsonAsync("/api/identity/auth/login", new { emailOrUsername = AdminUsername, password = AdminPassword });
            var body = JObject.Parse(await login.Content.ReadAsStringAsync());
            Assert.True(body["success"]!.ToObject<bool>());
            return body["user"]!["id"]!.ToObject<int>();
        }

        private static async Task<JObject> CreatePatAsync(HttpClient client, string name, string[] permissions)
        {
            var resp = await client.PostAsJsonAsync("/api/identity/api-tokens", new { name, permissions });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return JObject.Parse(await resp.Content.ReadAsStringAsync());
        }

        private static async Task<JObject> PostJsonAsync(HttpClient client, string path, object body)
        {
            var resp = await client.PostAsJsonAsync(path, body);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return JObject.Parse(await resp.Content.ReadAsStringAsync());
        }

        private static async Task<JObject> PutJsonAsync(HttpClient client, string path, object body)
        {
            var resp = await client.PutAsJsonAsync(path, body);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return JObject.Parse(await resp.Content.ReadAsStringAsync());
        }

        // ── test host factory (isolated identity db, enforcement on) ───────

        public sealed class Factory : WebApplicationFactory<Program>
        {
            private readonly string _root = Path.Combine(Path.GetTempPath(), "stepflow-identity-tests", Guid.NewGuid().ToString("N"));

            protected override void ConfigureWebHost(IWebHostBuilder builder) =>
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [FlowStateOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state"),
                        [HumanTaskOptions.SectionName + ":DiskPath"] = Path.Combine(_root, "flow-state", "human-tasks"),
                        [IdentityOptions.SectionName + ":Mode"] = "standalone",
                        [IdentityOptions.SectionName + ":DatabasePath"] = Path.Combine(_root, "identity.db"),
                        [IdentityOptions.SectionName + ":Enforce"] = "true",
                    }));

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}