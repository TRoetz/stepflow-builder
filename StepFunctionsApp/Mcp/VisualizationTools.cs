using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Visualization;

namespace StepFunctionsApp.Mcp
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // MCP VISUALIZATION TOOLS
    // Mermaid exports for AI harnesses: render one flow or the whole registered
    // system as flowchart text the harness can paste into a diagram or show the user.
    // ═══════════════════════════════════════════════════════════════════════════════

    [McpServerToolType]
    public class VisualizationTools
    {
        private readonly StepFunctionService _service;

        public VisualizationTools(StepFunctionService service) => _service = service;

        [McpServerTool(Name = "flow_to_mermaid")]
        [Description(
            """
Render a flow as a Mermaid flowchart text — paste it into any Mermaid renderer (GitHub markdown, mermaid.live, docs) or return it to the user as a diagram. Provide either idOrName (a registered flow) or definitionJson (an ASL document {"startAt":...,"states":{...}} or a bare states object; takes precedence). Shapes: box=Task/Pass, diamond=Choice (edges carry conditions), hexagon=Wait, parallelogram=HumanTask/FormCapture, stadium=Succeed/Fail/Start, subgraph=Parallel/Map. Returns { mermaid, flowName? }.
""")]
        public string FlowToMermaid(
            [Description("Flow id or name of a registered flow.")] string? idOrName = null,
            [Description("Optional inline ASL definition as a JSON string — full document or bare states object. Takes precedence over idOrName.")] string? definitionJson = null)
        {
            StateMachineDefinition? def;
            string? name = null;
            if (!string.IsNullOrWhiteSpace(definitionJson))
            {
                if (!TryParseDefinition(definitionJson!, out def, out var error)) return Error(error!);
            }
            else if (!string.IsNullOrWhiteSpace(idOrName))
            {
                var sm = _service.GetStateMachine(idOrName!);
                if (sm == null) return Error($"Flow '{idOrName}' not found. Use list_flows to see registered flows.");
                def = sm.Definition;
                name = sm.Name;
            }
            else
            {
                return Error("Provide idOrName or definitionJson.");
            }

            var mermaid = FlowMermaidExporter.ExportFlow(def!, name);
            return JsonConvert.SerializeObject(new { mermaid, flowName = name }, McpJson.Settings);
        }

        [McpServerTool(Name = "system_to_mermaid")]
        [Description(
            """
Render every registered flow as one Mermaid diagram of the whole system: a subgraph per flow, solid edges for state transitions, and extra edges for flow:// sub-flow calls between flows (dashed to a ghost node when the target is not registered). Use it to show what has been built at a glance — e.g. after building a system headlessly, before reporting back. Returns { mermaid, flows: [{ id, name, stateCount }] }.
""")]
        public string SystemToMermaid()
        {
            var flows = _service.ListStateMachines();
            var pairs = flows.Select(f => (f.Name, f.Definition)).ToList();
            var mermaid = FlowMermaidExporter.ExportSystem(pairs);
            var summary = flows.Select(f => new { id = f.Id, name = f.Name, stateCount = f.Definition?.States?.Count ?? 0 });
            return JsonConvert.SerializeObject(new { mermaid, flows = summary }, McpJson.Settings);
        }

        /// <summary>Parses a full ASL document or a bare states object into a StateMachineDefinition.</summary>
        private static bool TryParseDefinition(string json, out StateMachineDefinition? def, out string? error)
        {
            def = null;
            error = null;
            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                error = $"definitionJson is not valid JSON: {ex.Message}";
                return false;
            }

            var statesObj = root["states"] as JObject ?? root;
            var props = statesObj.Properties().ToList();
            if (props.Count == 0)
            {
                error = "definitionJson must contain a 'states' object (or be a bare states object) with at least one state.";
                return false;
            }

            var startAt = root["startAt"]?.ToString();
            if (string.IsNullOrWhiteSpace(startAt)) startAt = props[0].Name;
            if (!props.Any(p => string.Equals(p.Name, startAt, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"startAt '{startAt}' is not a state. Available states: {string.Join(", ", props.Select(p => p.Name))}";
                return false;
            }

            try
            {
                var states = statesObj.ToObject<Dictionary<string, StateDefinition>>()!;
                def = new StateMachineDefinition { StartAt = startAt, States = states };
                return true;
            }
            catch (Exception ex)
            {
                error = $"Could not parse a state definition: {ex.Message}";
                return false;
            }
        }

        private static string Error(string message) => JsonConvert.SerializeObject(new { error = message });
    }
}