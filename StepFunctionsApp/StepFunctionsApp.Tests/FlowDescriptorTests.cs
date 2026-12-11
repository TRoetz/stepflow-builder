using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;

namespace StepFunctionsApp.Tests
{
    // FlowDescriptor: derived descriptions so catalogs/listings never show blanks,
    // and seed files may carry their own name/description.
    public class FlowDescriptorTests : IDisposable
    {
        private readonly string _tempDir;

        public FlowDescriptorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "flow-descriptor-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        }

        private static StateDefinition State(StateType type, Action<StateDefinition>? configure = null)
        {
            var st = new StateDefinition { Type = type };
            configure?.Invoke(st);
            return st;
        }

        private static StateMachineDefinition SampleFlow() => new()
        {
            StartAt = "Start",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = State(StateType.Pass, s => s.Next = "Check"),
                ["Check"] = State(StateType.Choice, s =>
                {
                    s.Choices = new List<ChoiceRule>
                    {
                        new() { Variable = "$.status", StringEquals = "ok", Next = "Fetch" },
                        new() { Variable = "$.status", StringEquals = "hold", Next = "Done" }
                    };
                    s.Default = "Fetch";
                }),
                ["Fetch"] = State(StateType.Task, s =>
                {
                    s.Resource = "http://api.example.com/orders";
                    s.Next = "Approve";
                    s.Retry = new List<RetryRule> { new() { ErrorEquals = new List<string> { "States.TaskFailed" } } };
                    s.Catch = new List<CatchRule> { new() { ErrorEquals = new List<string> { "States.ALL" }, Next = "Done" } };
                }),
                ["Approve"] = State(StateType.HumanTask, s =>
                {
                    s.Task = JObject.Parse("""{"title":"Approve order","assignee":"ops"}""");
                    s.Completion = JObject.Parse("""{"Type":"form"}""");
                    s.Next = "Waiter";
                }),
                ["Waiter"] = State(StateType.Wait, s => { s.Seconds = 30; s.Next = "Notify"; }),
                ["Notify"] = State(StateType.Task, s => { s.Resource = "flow://Notifier"; s.Next = "Done"; }),
                ["Done"] = State(StateType.Succeed)
            }
        };

        [Fact]
        public void Describe_SummariesStatesCallsApprovalsAndResilience()
        {
            var summary = FlowDescriptor.Describe(SampleFlow());

            Assert.Contains("7 states", summary);
            Assert.Contains("2 tasks", summary);          // Fetch + Notify (flow:// is not an external call)
            Assert.Contains("1 choice", summary);
            Assert.Contains("1 human task", summary);
            Assert.Contains("1 wait", summary);
            Assert.Contains("Calls http://api.example.com/orders", summary);
            Assert.DoesNotContain("flow://Notifier", summary);
            Assert.Contains("Runs sub-flow Notifier", summary);
            Assert.Contains("Human approval: Approve order for ops (form)", summary);
            Assert.Contains("Resilience: 1 retry rule, 1 catch rule.", summary);
        }

        [Fact]
        public void Describe_EmptyFlow_IsExplicit()
        {
            Assert.Equal("Empty flow (no states).", FlowDescriptor.Describe(new StateMachineDefinition()));
            Assert.Equal("Empty flow (no states).", FlowDescriptor.Describe(null));
        }

        [Fact]
        public void ResolveDescription_ExplicitWinsThenCommentThenDerived()
        {
            var def = SampleFlow();

            Assert.Equal("authored", FlowDescriptor.ResolveDescription(def, "  authored  "));

            def.Comment = "Nightly pricing pipeline.";
            Assert.Equal("Nightly pricing pipeline.", FlowDescriptor.ResolveDescription(def, null));
            Assert.Equal("authored", FlowDescriptor.ResolveDescription(def, "authored"));

            def.Comment = null;
            Assert.Contains("states", FlowDescriptor.ResolveDescription(def, null));
        }

        [Fact]
        public void RegisterStateMachine_DerivesDescriptionWhenOmitted()
        {
            var service = NewService();

            var sm = service.RegisterStateMachine("derive-test", SampleFlow());
            Assert.Contains("states", sm.Description);

            // Explicit description wins and survives later description-less re-registers.
            var updated = service.RegisterStateMachine("derive-test", SampleFlow(), "Prices orders nightly.");
            Assert.Equal("Prices orders nightly.", updated.Description);
            var again = service.RegisterStateMachine("derive-test", SampleFlow());
            Assert.Equal("Prices orders nightly.", again.Description);
        }

        [Fact]
        public void ReloadFromDirectory_UsesFileFieldsAndDerivesTheRest()
        {
            File.WriteAllText(Path.Combine(_tempDir, "alpha.json"), """
                { "name": "price-orders", "description": "Prices orders nightly.",
                  "startAt": "Go", "states": { "Go": { "type": "Pass", "next": "End" }, "End": { "type": "Succeed" } } }
                """);
            File.WriteAllText(Path.Combine(_tempDir, "beta.json"),
                """{ "startAt": "Go", "states": { "Go": { "type": "Pass", "next": "End" }, "End": { "type": "Succeed" } } }""");

            var service = NewService();
            service.ReloadFromDirectory(_tempDir);

            var named = service.GetStateMachine("price-orders");
            Assert.NotNull(named);
            Assert.Equal("Prices orders nightly.", named!.Description);
            Assert.Null(service.GetStateMachine("alpha")); // file name is only the fallback identity

            var fallback = service.GetStateMachine("beta");
            Assert.NotNull(fallback);
            Assert.Contains("states", fallback!.Description);
        }

        private static StepFunctionService NewService() => new(
            new StepFunctionInterpreter(new Mock<IResourceInvoker>().Object, NullLogger<StepFunctionInterpreter>.Instance),
            new BpmnConverter(NullLogger<BpmnConverter>.Instance),
            NullLogger<StepFunctionService>.Instance);
    }
}