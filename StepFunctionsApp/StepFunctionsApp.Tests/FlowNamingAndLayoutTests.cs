using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Workspace;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Naming + layout companion contract: placeholder state keys are rejected at every save
    /// entry point, and canvas layout persists as layout.json beside flow.json — the ASL
    /// document stays pure while designer positions survive save/load.
    /// </summary>
    public sealed class FlowNamingAndLayoutTests : IClassFixture<FlowNamingAndLayoutTests.Factory>
    {
        public sealed class Factory : WebApplicationFactory<Program>
        {
            private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "stepflow-naming-tests", Guid.NewGuid().ToString("N"));

            public string WorkspaceDir => Path.Combine(_tempRoot, "workspace");

            protected override void ConfigureWebHost(IWebHostBuilder builder) =>
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [FlowStateOptions.SectionName + ":DiskPath"] = Path.Combine(_tempRoot, "flow-state"),
                    [WorkspaceOptions.SectionName + ":RootDirectory"] = WorkspaceDir,
                }));

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
            }
        }

        private readonly HttpClient _client;
        private readonly string _workspaceDir;

        public FlowNamingAndLayoutTests(Factory factory)
        {
            _client = factory.CreateClient();
            _workspaceDir = factory.WorkspaceDir;
        }

        private string SubProjectDir(string org, string project, string sub) =>
            Path.Combine(_workspaceDir, org, project, sub);

        private static StringContent Json(object body) =>
            new(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        [Fact]
        public async Task WorkspaceSaveStoresLayoutAsCompanionFile()
        {
            Directory.CreateDirectory(Path.Combine(SubProjectDir("Acme", "Shop", "Online"), "flows"));

            var res = await _client.PostAsync("/api/workspace/subprojects/Acme/Shop/Online/flows", Json(new
            {
                name = "layout-split-check",
                startAt = "ValidateOrder",
                states = new
                {
                    ValidateOrder = new { type = "Pass", next = "Done", comment = "Confirms the order lines." },
                    Done = new { type = "Succeed" },
                },
                canvas = new { nodes = new { ValidateOrder = new { label = "Validate Order", position = new { x = 10, y = 20 } } } },
            }));
            res.EnsureSuccessStatusCode();
            var saved = await res.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>();
            var id = saved!["id"].GetString()!;

            var dir = Path.Combine(SubProjectDir("Acme", "Shop", "Online"), "flows", id);
            Assert.True(File.Exists(Path.Combine(dir, "layout.json")), "layout.json companion file must exist beside flow.json");
            Assert.DoesNotContain("canvas", File.ReadAllText(Path.Combine(dir, "flow.json")));

            var body = JObject.Parse(await (await _client.GetAsync($"/api/workspace/subprojects/Acme/Shop/Online/flows/{id}")).Content.ReadAsStringAsync());
            Assert.Null(body["definition"]?["canvas"]);
            Assert.Equal("Validate Order", body["layout"]?["nodes"]?["ValidateOrder"]?["label"]?.ToString());
        }

        [Fact]
        public async Task LegacyEmbeddedCanvasSurfacesAsLayoutAndLeavesDefinitionPure()
        {
            var dir = Path.Combine(SubProjectDir("Legacy", "Org", "Sub"), "flows", "old-flow");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "meta.json"),
                """{"name":"legacy-flow","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}""");
            File.WriteAllText(Path.Combine(dir, "flow.json"),
                """{"startAt":"Start","states":{"Start":{"type":"Succeed"}},"canvas":{"nodes":{"Start":{"label":"Start","position":{"x":0,"y":0}}}}}""");

            var body = JObject.Parse(await (await _client.GetAsync("/api/workspace/subprojects/Legacy/Org/Sub/flows/old-flow")).Content.ReadAsStringAsync());

            Assert.Null(body["definition"]?["canvas"]);
            Assert.NotNull(body["layout"]);
            Assert.Equal("Start", body["layout"]?["nodes"]?["Start"]?["label"]?.ToString());
        }

        [Fact]
        public async Task PlaceholderStateNamesAreRejectedOnRegister()
        {
            var bad = await _client.PostAsync("/api/flows", Json(new { name = "placeholder-check", states = new { State1 = new { type = "Pass" } } }));
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("State1", await bad.Content.ReadAsStringAsync());

            var good = await _client.PostAsync("/api/flows", Json(new { name = "meaningful-check", states = new { ValidateOrder = new { type = "Pass" } } }));
            Assert.True(good.IsSuccessStatusCode);
        }

        [Fact]
        public async Task WorkspaceSaveRejectsPlaceholderStateNames()
        {
            Directory.CreateDirectory(Path.Combine(SubProjectDir("Acme", "Shop", "Online"), "flows"));

            var res = await _client.PostAsync("/api/workspace/subprojects/Acme/Shop/Online/flows", Json(new
            {
                name = "placeholder-ws",
                states = new { NewStep = new { type = "Pass" } },
            }));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("NewStep", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public void SaveWithoutLayoutKeepsExistingCompanionFile()
        {
            var root = Path.Combine(Path.GetTempPath(), "stepflow-store-check", Guid.NewGuid().ToString("N"));
            try
            {
                var store = new WorkspaceStore(root);
                store.EnsureSubProject("A/B/C");

                store.SaveFlow("A/B/C", null, "keep-layout", null,
                    """{"startAt":"Go","states":{}}""",
                    """{"nodes":{"Go":{"label":"Go","position":{"x":0,"y":0}}}}""");
                // A save with no canvas data (e.g. MCP save_flow) must not destroy the designer layout.
                store.SaveFlow("A/B/C", null, "keep-layout", null, """{"startAt":"Go2","states":{}}""");

                Assert.NotNull(store.LoadFlowLayout("A/B/C", "keep-layout"));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}