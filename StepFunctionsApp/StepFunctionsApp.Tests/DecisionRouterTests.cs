using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Analyzer;
using StepFunctionsApp.DecisionRouter;
using StepFunctionsApp.DynamicApi;
using StepFunctionsApp.StepFunctions;
using StepFunctionsApp.Workspace;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Decision Router: route-condition semantics (ops, case-insensitivity, missing field,
    /// decision-before-attributes precedence), first-match-wins + default flow fallback,
    /// config validation and JSON round-trip through the file store, plus the ingest/decide
    /// service behavior (idempotent upsert, rule-only + LLM decisions, flow execution,
    /// per-row failure isolation, dry-run test).
    /// </summary>
    public class DecisionRouterTests : IDisposable
    {
        private readonly string _tempDir;

        public DecisionRouterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "decision-router-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { /* best effort */ }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private DecisionRouterService BuildService(
            out DecisionRouterConfigStore store, out EavRowStore eav, out StepFunctionService steps,
            FakeChatClient? chat = null)
        {
            store = new DecisionRouterConfigStore(Path.Combine(_tempDir, "decision_router.json"));
            eav = new EavRowStore();
            eav.Initialize(Path.Combine(_tempDir, "eav-data"));
            steps = new StepFunctionService(
                new StepFunctionInterpreter(new Mock<IResourceInvoker>().Object, NullLogger<StepFunctionInterpreter>.Instance),
                new BpmnConverter(NullLogger<BpmnConverter>.Instance),
                NullLogger<StepFunctionService>.Instance);
            var workspaceDir = Path.Combine(_tempDir, "workspace");
            Directory.CreateDirectory(workspaceDir);
            var resolver = new FlowResolver(steps, new WorkspaceStore(workspaceDir));
            return new DecisionRouterService(store, eav, resolver, steps, chat ?? new FakeChatClient(),
                NullLogger<DecisionRouterService>.Instance);
        }

        private static DecisionRouterConfig SampleConfig() => new()
        {
            Entity = new DecisionRouterConfig.EntityConfig
            {
                Name = "support_ticket",
                RowKeyAttribute = "ticketId",
                Attributes = new List<DecisionRouterConfig.AttributeConfig>
                {
                    new() { Name = "ticketId", Type = "string" },
                    new() { Name = "subject", Type = "string" }
                }
            },
            Decision = new DecisionRouterConfig.DecisionConfig
            {
                Instructions = "Classify this support ticket.",
                ContextTemplate = "Subject: {{subject}}\nTier: {{tier}}",
                Fields = new List<DecisionRouterConfig.DecisionFieldConfig>
                {
                    new() { Name = "category", Type = "enum", Choices = new() { "billing", "technical" }, Description = "Ticket category" }
                },
                Llm = new DecisionRouterConfig.LlmConfig { BaseUrl = "http://localhost:5000", Model = "test-model" }
            },
            Routes = new List<DecisionRouterConfig.RouteRule>
            {
                new()
                {
                    Name = "escalate",
                    FlowId = "ticket-escalate",
                    When = new List<DecisionRouterConfig.RouteCondition>
                    {
                        new() { Field = "needs_human", Op = "equals", Value = "true" }
                    }
                }
            },
            DefaultFlowId = "ticket-ack"
        };

        private static DecisionRouterConfig.RouteCondition Cond(string field, string op, string value) => new()
        {
            Field = field,
            Op = op,
            Value = value
        };

        /// <summary>Canned OpenAI-compatible replies; records every request payload for inspection.</summary>
        private sealed class FakeChatClient : IOpenAiChatClient
        {
            public Queue<string> Replies = new();
            public List<JObject> Requests = new();
            public bool ThrowOnNext;

            public Task<JObject> ChatAsync(string baseUrl, JObject payload, CancellationToken ct)
            {
                Requests.Add(payload);
                if (ThrowOnNext)
                {
                    ThrowOnNext = false;
                    throw new InvalidOperationException("Could not reach the AI server.");
                }
                var reply = Replies.Count > 0 ? Replies.Dequeue() : "{}";
                var content = JsonConvert.SerializeObject(reply);
                return Task.FromResult(JObject.Parse("{\"choices\":[{\"message\":{\"content\":" + content + "}}]}"));
            }

            public Task<List<string>> ListModelsAsync(string provider, string baseUrl, CancellationToken ct) =>
                Task.FromResult(new List<string>());
        }

        // ── Route-condition matrix ────────────────────────────────────────────

        [Fact]
        public void Equals_Matches_Case_Insensitively()
        {
            var decision = new JObject { ["category"] = "billing" };
            Assert.True(Cond("category", "equals", "Billing").Matches(decision, new JObject()));
            Assert.True(Cond("category", "equals", "BILLING").Matches(decision, new JObject()));
            Assert.False(Cond("category", "equals", "technical").Matches(decision, new JObject()));
        }

        [Fact]
        public void NotEquals_Matches_Case_Insensitively()
        {
            var decision = new JObject { ["category"] = "billing" };
            Assert.True(Cond("category", "notEquals", "technical").Matches(decision, new JObject()));
            Assert.False(Cond("category", "notEquals", "BILLING").Matches(decision, new JObject()));
        }

        [Fact]
        public void Contains_Matches_Case_Insensitively()
        {
            var attributes = new JObject { ["subject"] = "My Invoice Problem" };
            Assert.True(Cond("subject", "contains", "invoice").Matches(null, attributes));
            Assert.True(Cond("subject", "contains", "INVOICE").Matches(null, attributes));
            Assert.False(Cond("subject", "contains", "refund").Matches(null, attributes));
        }

        [Theory]
        [InlineData("equals")]
        [InlineData("notEquals")]
        [InlineData("contains")]
        public void Missing_Field_Is_False_For_Every_Op(string op)
        {
            // notEquals must NOT fire on a missing field — missing means "no opinion".
            Assert.False(Cond("absent", op, "anything").Matches(new JObject(), new JObject()));
        }

        [Fact]
        public void Decision_Value_Takes_Precedence_Over_Row_Attributes()
        {
            var decision = new JObject { ["priority"] = "low" };
            var attributes = new JObject { ["priority"] = "high" };
            Assert.True(Cond("priority", "equals", "low").Matches(decision, attributes));
            Assert.False(Cond("priority", "equals", "high").Matches(decision, attributes));
            // Attributes still resolve when the decision lacks the field.
            var emptyDecision = new JObject();
            Assert.True(Cond("priority", "equals", "high").Matches(emptyDecision, attributes));
        }

        [Fact]
        public void Unknown_Op_Falls_Back_To_Equals()
        {
            var decision = new JObject { ["category"] = "billing" };
            Assert.True(Cond("category", "regex", "billing").Matches(decision, new JObject()));
            Assert.False(Cond("category", "regex", "technical").Matches(decision, new JObject()));
        }

        [Fact]
        public void Rule_Requires_All_Conditions_And_Empty_When_Always_Matches()
        {
            var decision = new JObject { ["category"] = "billing", ["priority"] = "high" };
            var rule = new DecisionRouterConfig.RouteRule
            {
                Name = "both",
                When = new List<DecisionRouterConfig.RouteCondition>
                {
                    Cond("category", "equals", "billing"),
                    Cond("priority", "equals", "high")
                }
            };
            Assert.True(rule.Matches(decision, new JObject()));
            rule.When.Add(Cond("tier", "equals", "gold"));
            Assert.False(rule.Matches(decision, new JObject())); // missing field ⇒ condition false ⇒ rule false

            var catchAll = new DecisionRouterConfig.RouteRule { Name = "catch-all" };
            Assert.True(catchAll.Matches(decision, new JObject()));
        }

        // ── First-match-wins + default fallback ───────────────────────────────

        [Fact]
        public void First_Matching_Route_Wins()
        {
            var cfg = SampleConfig();
            cfg.Routes = new List<DecisionRouterConfig.RouteRule>
            {
                new() { Name = "first", FlowId = "flow-a", When = new() { Cond("category", "equals", "billing") } },
                new() { Name = "second", FlowId = "flow-b", When = new() { Cond("category", "equals", "billing") } }
            };
            cfg.DefaultFlowId = "flow-default";

            var (matched, flowId) = cfg.SelectRoute(new JObject { ["category"] = "billing" }, new JObject());
            Assert.Equal("first", matched?.Name);
            Assert.Equal("flow-a", flowId);
        }

        [Fact]
        public void No_Match_Falls_Back_To_DefaultFlowId()
        {
            var cfg = SampleConfig(); // only route needs needs_human=true
            cfg.DefaultFlowId = "ticket-ack";

            var (matched, flowId) = cfg.SelectRoute(new JObject(), new JObject { ["subject"] = "hello" });
            Assert.Null(matched);
            Assert.Equal("ticket-ack", flowId);
        }

        [Fact]
        public void No_Match_No_Default_Selects_No_Flow()
        {
            var cfg = SampleConfig();
            cfg.DefaultFlowId = null;
            var (matched, flowId) = cfg.SelectRoute(new JObject(), new JObject());
            Assert.Null(matched);
            Assert.Equal("", flowId);
        }

        // ── Config validation ─────────────────────────────────────────────────

        [Fact]
        public void Validate_Rejects_Empty_Route_Name()
        {
            var cfg = SampleConfig();
            cfg.Routes.Add(new DecisionRouterConfig.RouteRule { Name = "", FlowId = "x" });
            Assert.Contains("name", cfg.Validate(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Validate_Rejects_Empty_Condition_Field()
        {
            var cfg = SampleConfig();
            cfg.Routes.Add(new DecisionRouterConfig.RouteRule
            {
                Name = "ok",
                When = new List<DecisionRouterConfig.RouteCondition> { new() { Field = "  ", Op = "equals", Value = "1" } }
            });
            Assert.Contains("field", cfg.Validate(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Validate_Passes_For_Well_Formed_Config()
        {
            Assert.Null(SampleConfig().Validate());
        }

        // ── Store round-trip ──────────────────────────────────────────────────

        [Fact]
        public void Config_Round_Trips_Through_Store()
        {
            var path = Path.Combine(_tempDir, "nested", "decision_router.json");
            var cfg = SampleConfig();
            var store = new DecisionRouterConfigStore(path);
            store.Save(cfg);

            Assert.True(File.Exists(path));
            // Wire format is camelCase on disk.
            var raw = File.ReadAllText(path);
            Assert.Contains("\"rowKeyAttribute\"", raw);
            Assert.Contains("\"contextTemplate\"", raw);

            var reloaded = new DecisionRouterConfigStore(path).Get();
            Assert.Equal(cfg.Entity.Name, reloaded.Entity.Name);
            Assert.Equal(cfg.Entity.RowKeyAttribute, reloaded.Entity.RowKeyAttribute);
            Assert.Equal(cfg.Decision.Instructions, reloaded.Decision.Instructions);
            Assert.Equal(cfg.Decision.ContextTemplate, reloaded.Decision.ContextTemplate);
            Assert.Equal(cfg.Decision.Llm.BaseUrl, reloaded.Decision.Llm.BaseUrl);
            Assert.Equal(cfg.Decision.Llm.Model, reloaded.Decision.Llm.Model);
            Assert.Equal(cfg.DefaultFlowId, reloaded.DefaultFlowId);
            Assert.Equal("escalate", reloaded.Routes[0].Name);
            Assert.Equal("needs_human", reloaded.Routes[0].When[0].Field);
            Assert.Equal("equals", reloaded.Routes[0].When[0].Op);
            Assert.Equal("true", reloaded.Routes[0].When[0].Value?.ToString());
            Assert.Equal("category", reloaded.Decision.Fields[0].Name);
            Assert.Equal(new[] { "billing", "technical" }, reloaded.Decision.Fields[0].Choices);
            // Full document equality through the same serializer.
            var settings = new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() };
            Assert.Equal(
                JsonConvert.SerializeObject(cfg, settings),
                JsonConvert.SerializeObject(reloaded, settings));
        }

        [Fact]
        public void Missing_Config_File_Yields_Empty_Default()
        {
            var store = new DecisionRouterConfigStore(Path.Combine(_tempDir, "absent.json"));
            var cfg = store.Get();
            Assert.Equal("", cfg.Entity.Name);
            Assert.Empty(cfg.Routes);
            Assert.Null(cfg.DefaultFlowId);
        }

        [Fact]
        public void Corrupted_Config_File_Falls_Back_To_Empty_Default()
        {
            var path = Path.Combine(_tempDir, "corrupt.json");
            File.WriteAllText(path, "{ this is not json");
            var cfg = new DecisionRouterConfigStore(path).Get();
            Assert.Equal("", cfg.Entity.Name);
        }

        // ── Ingest ────────────────────────────────────────────────────────────

        [Fact]
        public void Ingest_Appends_New_Patches_Existing_On_RowKey()
        {
            var service = BuildService(out var store, out var eav, out _);
            store.Save(SampleConfig());

            var first = service.Ingest(new List<JObject>
            {
                new JObject { ["ticketId"] = "T1", ["subject"] = "broken login" },
                new JObject { ["ticketId"] = "T2", ["subject"] = "billing question" }
            });
            Assert.Equal(2, first.Ingested);
            Assert.Equal(0, first.Patched);
            Assert.Equal(new[] { "T1", "T2" }, first.Keys);

            // Re-ingest: T1 patches in place (merge, not duplicate), T3 appends.
            var second = service.Ingest(new List<JObject>
            {
                new JObject { ["ticketId"] = "T1", ["subject"] = "fixed", ["tier"] = "gold" },
                new JObject { ["ticketId"] = "T3", ["subject"] = "new one" }
            });
            Assert.Equal(1, second.Ingested);
            Assert.Equal(1, second.Patched);
            Assert.Equal(new[] { "T1", "T3" }, second.Keys);

            var rows = eav.ListRows("support_ticket");
            Assert.Equal(3, rows.Count);
            var t1 = rows.Single(r => r.RowKeyId == "T1");
            Assert.Equal("fixed", t1.Values["subject"]?.ToString()); // merged over the old value
            Assert.Equal("gold", t1.Values["tier"]?.ToString());     // new attribute added
            Assert.Equal("support_ticket", t1.EntityType);
        }

        // ── Decide ────────────────────────────────────────────────────────────

        [Fact]
        public async Task Decide_Rule_Only_Mode_Matches_Route_And_Patches_Row()
        {
            var chat = new FakeChatClient();
            var service = BuildService(out var store, out var eav, out _, chat);
            var cfg = SampleConfig();
            cfg.Decision.Fields.Clear(); // rule-only: no LLM even though a base url is set
            store.Save(cfg);
            service.Ingest(new List<JObject>
            {
                new JObject { ["ticketId"] = "T1", ["needs_human"] = "yes", ["subject"] = "angry" },
                new JObject { ["ticketId"] = "T2", ["needs_human"] = "no", ["subject"] = "calm" }
            });

            // Decide only the second row.
            var result = await service.DecideAsync(new List<string> { "T2" }, execute: false, CancellationToken.None);

            Assert.Equal(1, result.Decided);
            Assert.Equal(0, result.Errors);
            Assert.Empty(chat.Requests); // LLM never called in rule-only mode
            var row = Assert.Single(result.Results);
            Assert.Equal("T2", row["rowKeyId"]?.ToString());
            Assert.Equal("T2", row["key"]?.ToString());
            Assert.Equal("", row["route"]?.ToString());           // no condition matched
            Assert.Equal("ticket-ack", row["flowId"]?.ToString()); // default flow selected...
            Assert.Equal("skipped", row["flowStatus"]?.ToString()); // ...but execute=false
            Assert.False(((JObject)row["decision"]!).HasValues);

            var patched = eav.ListRows("support_ticket").Single(r => r.RowKeyId == "T2");
            Assert.Equal("", patched.Values["decisionRoute"]?.ToString());
            Assert.Equal("skipped", patched.Values["decisionStatus"]?.ToString());
            Assert.Equal("", patched.Values["decisionError"]?.ToString());
        }

        [Fact]
        public async Task Decide_Executes_Matched_Flow_Synchronously()
        {
            var service = BuildService(out var store, out var eav, out var steps, new FakeChatClient());
            var cfg = SampleConfig();
            cfg.Decision.Fields.Clear();
            cfg.Routes[0].When[0].Value = "yes";
            store.Save(cfg);
            steps.RegisterStateMachine("ticket-escalate", new StateMachineDefinition
            {
                StartAt = "Done",
                States = new Dictionary<string, StateDefinition>
                {
                    ["Done"] = new StateDefinition { Type = StateType.Succeed }
                }
            });
            service.Ingest(new List<JObject> { new JObject { ["ticketId"] = "T1", ["needs_human"] = "yes" } });

            var result = await service.DecideAsync(null, execute: true, CancellationToken.None);

            var row = Assert.Single(result.Results);
            Assert.Equal("escalate", row["route"]?.ToString());
            Assert.Equal("ticket-escalate", row["flowId"]?.ToString());
            Assert.Equal("Succeeded", row["flowStatus"]?.ToString());
            Assert.Equal("Succeeded", eav.ListRows("support_ticket").Single().Values["decisionStatus"]?.ToString());
        }

        [Fact]
        public async Task Decide_Missing_Flow_Marks_Row_Error_And_Continues()
        {
            var service = BuildService(out var store, out var eav, out _, new FakeChatClient());
            var cfg = SampleConfig();
            cfg.Decision.Fields.Clear();
            cfg.Routes[0].When[0].Value = "yes"; // matches the ingested needs_human values
            store.Save(cfg); // route flowId "ticket-escalate" is never registered; default "ticket-ack" is missing too
            service.Ingest(new List<JObject>
            {
                new JObject { ["ticketId"] = "T1", ["needs_human"] = "no" },  // → default flow (missing)
                new JObject { ["ticketId"] = "T2", ["needs_human"] = "yes" }  // → escalate (missing)
            });

            var result = await service.DecideAsync(null, execute: true, CancellationToken.None);

            Assert.Equal(2, result.Decided);
            Assert.Equal(2, result.Errors);
            var t1 = result.Results[0];
            Assert.Equal("error", t1["flowStatus"]?.ToString());
            Assert.Contains("not found", t1["error"]?.ToString(), StringComparison.OrdinalIgnoreCase);
            var t2 = result.Results[1];
            Assert.Equal("escalate", t2["route"]?.ToString());
            Assert.Equal("error", t2["flowStatus"]?.ToString());
            // The failure is recorded on the row too.
            Assert.NotEqual("", eav.ListRows("support_ticket").Single(r => r.RowKeyId == "T1").Values["decisionError"]?.ToString());
        }

        [Fact]
        public async Task Decide_Uses_Llm_Decision_For_Routing_And_Renders_Context()
        {
            var chat = new FakeChatClient();
            chat.Replies.Enqueue("```json\n{\"category\": \"billing\"}\n```"); // fenced reply
            var service = BuildService(out var store, out _, out _, chat);
            var cfg = SampleConfig();
            cfg.Routes[0] = new DecisionRouterConfig.RouteRule
            {
                Name = "billing-review",
                FlowId = "billing-flow",
                When = new List<DecisionRouterConfig.RouteCondition> { Cond("category", "equals", "billing") }
            };
            cfg.DefaultFlowId = "";
            store.Save(cfg);
            service.Ingest(new List<JObject> { new JObject { ["ticketId"] = "T1", ["subject"] = "double charged", ["tier"] = "gold" } });

            var result = await service.DecideAsync(null, execute: false, CancellationToken.None);

            var row = Assert.Single(result.Results);
            Assert.Equal("billing", row["decision"]?["category"]?.ToString()); // parsed out of the fenced reply
            Assert.Equal("billing-review", row["route"]?.ToString());          // routed on the decision field
            Assert.Equal("billing-flow", row["flowId"]?.ToString());

            // The request: system prompt carries instructions + the field schema, user message the rendered template.
            var payload = Assert.Single(chat.Requests);
            Assert.Equal("test-model", payload["model"]?.ToString());
            var messages = (JArray)payload["messages"]!;
            var system = messages[0]!["content"]!.ToString();
            Assert.Contains("Classify this support ticket.", system);
            Assert.Contains("\"category\"", system);
            Assert.Contains("billing", system);
            Assert.Contains("JSON object", system);
            Assert.Equal("Subject: double charged\nTier: gold", messages[1]!["content"]!.ToString());
        }

        [Fact]
        public async Task Llm_Failure_Is_Isolated_To_The_Failing_Row()
        {
            var chat = new FakeChatClient();
            chat.ThrowOnNext = true; // first row's LLM call fails
            chat.Replies.Enqueue("{\"category\": \"technical\"}");
            var service = BuildService(out var store, out _, out _, chat);
            var cfg = SampleConfig();
            cfg.Routes[0] = new DecisionRouterConfig.RouteRule
            {
                Name = "tech-triage",
                FlowId = "tech-flow",
                When = new List<DecisionRouterConfig.RouteCondition> { Cond("category", "equals", "technical") }
            };
            cfg.DefaultFlowId = "";
            store.Save(cfg);
            service.Ingest(new List<JObject>
            {
                new JObject { ["ticketId"] = "T1", ["subject"] = "a" },
                new JObject { ["ticketId"] = "T2", ["subject"] = "b" }
            });

            var result = await service.DecideAsync(null, execute: false, CancellationToken.None);

            Assert.Equal(2, result.Decided);
            Assert.Equal(1, result.Errors);
            var t1 = result.Results[0];
            Assert.Contains("LLM decision failed", t1["error"]?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("", t1["route"]?.ToString()); // fell back to rule-only: no attribute matched
            var t2 = result.Results[1];
            Assert.Equal("technical", t2["decision"]?["category"]?.ToString());
            Assert.Equal("tech-triage", t2["route"]?.ToString());
            Assert.Null(t2["error"]);
        }

        [Fact]
        public async Task Test_Is_A_Dry_Run_That_Never_Persists()
        {
            var chat = new FakeChatClient();
            var service = BuildService(out var store, out var eav, out _, chat);
            var cfg = SampleConfig();
            cfg.Decision.Fields.Clear(); // rule-only: route on the record itself
            cfg.Routes[0].When[0].Value = "yes";
            store.Save(cfg);

            var result = await service.TestAsync(
                new JObject { ["ticketId"] = "T9", ["needs_human"] = "yes" }, CancellationToken.None);

            Assert.Equal("escalate", result["route"]?.ToString());
            Assert.Equal("ticket-escalate", result["flowId"]?.ToString());
            Assert.Empty(eav.ListRows("support_ticket")); // nothing persisted
            Assert.Empty(chat.Requests);
            Assert.Equal("escalate", store.Get().Routes[0].Name); // config untouched
        }
    }
}
