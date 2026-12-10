using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using StepFunctionsApp.Analyzer;

namespace StepFunctionsApp.Mcp
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // MCP ANALYZER TOOLS
    // MCP surface for the scope-analysis agent (see Analyzer/AnalyzerAgentService.cs):
    // start a background run against a scope directory, then list/inspect/delete
    // sessions. The agent itself explores the scope with scope-reading tools and the
    // StepFlow flow tools and delivers an analysis report + buildout plan.
    // ═══════════════════════════════════════════════════════════════════════════════

    [McpServerToolType]
    public class AnalyzerTools
    {
        private readonly AnalyzerAgentService _analyzer;

        public AnalyzerTools(AnalyzerAgentService analyzer) => _analyzer = analyzer;

        [McpServerTool(Name = "analyzer_start")]
        [Description(
"""
Start a scope analysis run: a server-side AI agent explores the given directory (files, Markdown reports, SQLite databases reachable via configured sql:// data sources) with read-only tools plus the StepFlow flow tools, and produces two Markdown artifacts — an analysis report and a StepFlow buildout plan. Returns { id, status }. Poll analyzer_get_session until status is "completed" or "failed"; the artifacts are analysisMarkdown and buildoutPlanMarkdown. Flows are only created when the instruction explicitly asks for it.
""")]
        public async Task<string> Start(
            [Description("Absolute path of the scope directory to analyze.")] string scope,
            [Description("Optional instruction for the agent, e.g. 'analyze and plan; also create a flow per component'. Defaults to analyze-and-plan-only.")] string? instruction = null,
            [Description("Optional AI endpoint base URL override (defaults to the Ai:BaseUrl config).")] string? baseUrl = null,
            [Description("Optional model override (defaults to Ai:Model config, else the first model the endpoint reports).")] string? model = null)
        {
            try
            {
                var session = await _analyzer.StartAsync(scope, instruction, baseUrl, model, CancellationToken.None);
                return JsonConvert.SerializeObject(new { id = session.Id, status = session.Status }, McpJson.Settings);
            }
            catch (DirectoryNotFoundException ex)
            {
                return Error(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Error(ex.Message); // AI endpoint unreachable / no model configured
            }
        }

        [McpServerTool(Name = "analyzer_list_sessions")]
        [Description("List analyzer sessions (newest first): id, scope, status, iterations, createdAt, updatedAt.")]
        public string ListSessions()
        {
            var sessions = _analyzer.List().Select(s => new
            {
                s.Id,
                s.Scope,
                s.Status,
                s.Iterations,
                CreatedAt = s.CreatedAt.ToString("o"),
                UpdatedAt = s.UpdatedAt.ToString("o")
            });
            return JsonConvert.SerializeObject(sessions, McpJson.Settings);
        }

        [McpServerTool(Name = "analyzer_get_session")]
        [Description("Get one analyzer session by id: full record including toolLog, analysisMarkdown, buildoutPlanMarkdown, flowsCreated, finalAnswer and error.")]
        public string GetSession([Description("Session id (as returned by analyzer_start)")] string id)
        {
            var session = _analyzer.Get(id);
            if (session == null) return Error($"Session '{id}' not found.");
            return JsonConvert.SerializeObject(session, McpJson.Settings);
        }

        [McpServerTool(Name = "analyzer_delete_session")]
        [Description("Delete an analyzer session and its persisted record. Returns { deleted: true }.")]
        public string DeleteSession([Description("Session id")] string id)
        {
            if (!_analyzer.Delete(id)) return Error($"Session '{id}' not found.");
            return JsonConvert.SerializeObject(new { deleted = true, id }, McpJson.Settings);
        }

        private static string Error(string message) => JsonConvert.SerializeObject(new { error = message }, McpJson.Settings);
    }
}