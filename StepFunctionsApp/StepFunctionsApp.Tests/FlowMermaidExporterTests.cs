using System.Collections.Generic;
using Xunit;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Visualization;

namespace StepFunctionsApp.Tests
{
    // Mermaid export unit tests: pure ASL -> flowchart text, no engine involved.
    public class FlowMermaidExporterTests
    {
        private static StateDefinition State(StateType type, System.Action<StateDefinition>? configure = null)
        {
            var st = new StateDefinition { Type = type };
            configure?.Invoke(st);
            return st;
        }

        private static StateMachineDefinition Def(string startAt, params (string Name, StateDefinition State)[] states)
        {
            var def = new StateMachineDefinition { StartAt = startAt };
            foreach (var (name, st) in states) def.States[name] = st;
            return def;
        }

        [Fact]
        public void ExportFlow_CoversEveryStateTypeWithShapeAndLabel()
        {
            var def = Def("Start",
                ("Start", State(StateType.Pass, s => s.Next = "Check")),
                ("Check", State(StateType.Choice, s =>
                {
                    s.Choices = new List<ChoiceRule>
                    {
                        new() { Variable = "$.status", StringEquals = "approved", Next = "Approve" }
                    };
                    s.Default = "Fetch";
                })),
                ("Fetch", State(StateType.Task, s => { s.Resource = "https://api.example.com/orders"; s.Next = "Waiter"; })),
                ("Waiter", State(StateType.Wait, s => { s.Seconds = 30; s.Next = "DoPar"; })),
                ("Approve", State(StateType.HumanTask, s =>
                {
                    s.Task = JObject.Parse("""{"title":"Approve order","assignee":"ops"}""");
                    s.Completion = JObject.Parse("""{"Type":"form"}""");
                    s.Next = "Done";
                })),
                ("DoPar", State(StateType.Parallel, s =>
                {
                    s.Branches = new List<StateMachineDefinition>
                    {
                        Def("B1",
                            ("B1", State(StateType.Task, st => { st.Resource = "internal://echo"; st.Next = "B2"; })),
                            ("B2", State(StateType.Pass))),
                        Def("C1", ("C1", State(StateType.Pass)))
                    };
                    s.Next = "DoMap";
                })),
                ("DoMap", State(StateType.Map, s =>
                {
                    s.ItemsPath = "$.items";
                    s.MaxConcurrency = 5;
                    s.Iterator = Def("It1", ("It1", State(StateType.Task, st => st.Resource = "rule://pricing")));
                    s.Next = "Done";
                })),
                ("Done", State(StateType.Succeed)),
                ("Bad", State(StateType.Fail, s => s.Error = "upstream down")));

            var mermaid = FlowMermaidExporter.ExportFlow(def, "Test flow");

            Assert.StartsWith("flowchart TD", mermaid);
            Assert.Contains("%% Test flow", mermaid);
            // Entry wiring
            Assert.Contains("s_Entry([\"Start\"])", mermaid);
            Assert.Contains("s_Entry --> s_Start", mermaid);
            // Shapes per type
            Assert.Contains("s_Check{\"Check\"}", mermaid);                                  // diamond
            Assert.Contains("s_Waiter{{\"Waiter<br/>wait 30s\"}}", mermaid);                 // hexagon + detail
            Assert.Contains("s_Fetch[\"Fetch<br/>https://api.example.com/orders\"]", mermaid);
            Assert.Contains("s_Approve[/\"Approve<br/>Approve order · ops · form\"/]", mermaid); // parallelogram
            Assert.Contains("s_Done([\"Done\"])", mermaid);                                  // stadium
            // Choice edges carry the condition; default edge labelled
            Assert.Contains("s_Check -->|$.status = #quot;approved#quot;| s_Approve", mermaid);
            Assert.Contains("s_Check -->|default| s_Fetch", mermaid);
            // Parallel + Map subgraphs with nested chains
            Assert.Contains("subgraph s_DoPar[\"Parallel\"]", mermaid);
            Assert.Contains("subgraph s_DoPar_b1[\"Branch 1\"]", mermaid);
            Assert.Contains("subgraph s_DoPar_b2[\"Branch 2\"]", mermaid);
            Assert.Contains("s_DoPar_b1_B1 --> s_DoPar_b1_B2", mermaid);
            Assert.Contains("subgraph s_DoMap[\"Map · $.items · max 5\"]", mermaid);
            Assert.Contains("subgraph s_DoMap_it[\"Iterator\"]", mermaid);
            Assert.Contains("s_DoMap_it_It1[\"It1<br/>rule://pricing\"]", mermaid);
            // Terminal edges
            Assert.Contains("s_Waiter --> s_DoPar", mermaid);
            // Class defs for the special types
            Assert.Contains("classDef choice", mermaid);
            Assert.Contains("classDef human", mermaid);
            Assert.Contains("classDef wait", mermaid);
            Assert.Contains("classDef ok", mermaid);
            Assert.Contains("class s_Entry entry;", mermaid);
        }

        [Fact]
        public void ExportFlow_CatchBecomesDashedEdgeAndMissingTargetGetsMarker()
        {
            var def = Def("Go",
                ("Go", State(StateType.Task, s =>
                {
                    s.Resource = "http://x";
                    s.Next = "Nowhere";
                    s.Catch = new List<CatchRule>
                    {
                        new() { ErrorEquals = new List<string> { "States.Throttled" }, Next = "Retry" }
                    };
                })),
                ("Retry", State(StateType.Pass)));

            var mermaid = FlowMermaidExporter.ExportFlow(def);

            Assert.Contains("s_Go -.->|catch States.Throttled| s_Retry", mermaid);
            // Dangling next: visible "(missing)" node instead of a silent drop
            Assert.Contains("(missing)", mermaid);
            Assert.Contains("s_Go --> missing_Nowhere", mermaid);
        }

        [Fact]
        public void ExportFlow_EscapesQuotesAndPipesInLabels()
        {
            var def = Def("Go",
                ("Go", State(StateType.Task, s =>
                {
                    s.Resource = "rule://x?filter=\"a|b\"";
                    s.Next = "Done";
                })),
                ("Done", State(StateType.Succeed)));

            var mermaid = FlowMermaidExporter.ExportFlow(def);

            Assert.Contains("#quot;", mermaid);
            Assert.Contains("#124;", mermaid);
            Assert.DoesNotContain("\"a|b\"", mermaid); // raw quote+pipe must not survive
        }

        [Fact]
        public void ExportSystem_DrawsOneSubgraphPerFlowAndFlowCalls()
        {
            var caller = Def("Call",
                ("Call", State(StateType.Task, s => { s.Resource = "flow://Callee"; s.Next = "Done"; })),
                ("Done", State(StateType.Succeed)));
            var callee = Def("Handle",
                ("Handle", State(StateType.Task, s => { s.Resource = "internal://echo"; s.Next = "End"; })),
                ("End", State(StateType.Succeed)));
            var orphan = Def("Ghost",
                ("Ghost", State(StateType.Task, s => s.Resource = "flow://NotRegistered")));

            var mermaid = FlowMermaidExporter.ExportSystem(new[]
            {
                ("Caller", caller),
                ("Callee", callee),
                ("Orphan", orphan)
            });

            Assert.Contains("subgraph f1 [\"Caller\"]", mermaid);
            Assert.Contains("subgraph f2 [\"Callee\"]", mermaid);
            Assert.Contains("subgraph f3 [\"Orphan\"]", mermaid);
            // Cross-flow edge from the caller's task into the callee's entry node
            Assert.Contains("f1_Call -->|flow://Callee| f2_Handle", mermaid);
            // Unresolved call: dashed edge to a ghost stadium
            Assert.Contains("ghost_NotRegistered([\"flow://NotRegistered (not found)\"])", mermaid);
            Assert.Contains("f3_Ghost -.-> ghost_NotRegistered", mermaid);
        }

        [Fact]
        public void ExportFlow_EmptyDefinitionStillRenders()
        {
            var mermaid = FlowMermaidExporter.ExportFlow(new StateMachineDefinition());
            Assert.StartsWith("flowchart TD", mermaid);
            Assert.Contains("empty flow", mermaid);
        }
    }
}