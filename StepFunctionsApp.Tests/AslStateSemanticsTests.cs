using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Interpreter-level semantics of the ASL dialect: every state type, the input/output pipeline
    /// (InputPath → Parameters → task → ResultSelector → ResultPath → OutputPath), Retry/Catch rules,
    /// definition validation and checkpoint invocation — against a scripted fake invoker.
    /// </summary>
    public class AslStateSemanticsTests
    {
        private static async Task<(Execution Execution, int Checkpoints)> RunAsync(
            FakeInvoker invoker, string definitionJson, JToken? input = null)
        {
            var checkpoints = 0;
            var interpreter = new StepFunctionInterpreter(invoker, NullLogger<StepFunctionInterpreter>.Instance);
            var definition = JObject.Parse(definitionJson).ToObject<StateMachineDefinition>()
                ?? throw new InvalidOperationException("definition did not parse");
            var execution = await interpreter.ExecuteAsync(
                definition, input ?? new JObject(), "exec-test", "sm-test", default,
                e => { checkpoints++; return Task.CompletedTask; });
            return (execution, checkpoints);
        }

        // ---------- Pass / Succeed / Fail ----------

        [Fact]
        public async Task Pass_IsIdentity()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """{ "StartAt": "P", "States": { "P": { "Type": "Pass", "End": true } } }""",
                new JObject { ["a"] = 1 });

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal(1, (int)exec.Output!["a"]!);
        }

        [Fact]
        public async Task Pass_WithParametersTemplate_ResolvesDollarRefs()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "P", "States": { "P": {
                    "Type": "Pass",
                    "Parameters": { "greeting.$": "$.name", "fixed": 42, "whole.$": "$" },
                    "End": true } } }
                """,
                new JObject { ["name"] = "tommi" });

            Assert.Equal("tommi", exec.Output!["greeting"]?.ToString());
            Assert.Equal(42, (int)exec.Output!["fixed"]!);
            Assert.Equal("tommi", exec.Output!["whole"]?["name"]?.ToString());
        }

        [Fact]
        public async Task Succeed_EndsExecutionWithCurrentPayload()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "A", "States": {
                    "A": { "Type": "Pass", "Result": { "done": true }, "Next": "B" },
                    "B": { "Type": "Succeed" } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal(true, (bool?)exec.Output!["done"]);
        }

        [Fact]
        public async Task Fail_SetsErrorCodeAndCause()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "F", "States": { "F": { "Type": "Fail", "Error": "OutOfStock", "Cause": "no fish left", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("OutOfStock", exec.ErrorCode);
        }

        // ---------- Choice ----------

        [Fact]
        public async Task Choice_FirstMatchingRuleWins()
        {
            var invoker = new FakeInvoker();
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "C", "States": {
                    "C": { "Type": "Choice", "Choices": [
                        { "Variable": "$.score", "NumericGreaterThan": 50, "Next": "High" },
                        { "Variable": "$.score", "NumericGreaterThan": 10, "Next": "Mid" } ] },
                    "High": { "Type": "Pass", "Result": "high", "End": true },
                    "Mid": { "Type": "Pass", "Result": "mid", "End": true } } }
                """,
                new JObject { ["score"] = 90 });

            Assert.Equal("high", exec.Output?.ToString());
        }

        [Fact]
        public async Task Choice_FallsToDefault()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "C", "States": {
                    "C": { "Type": "Choice", "Choices": [
                        { "Variable": "$.score", "NumericGreaterThan": 50, "Next": "High" } ],
                        "Default": "Low" },
                    "High": { "Type": "Pass", "Result": "high", "End": true },
                    "Low": { "Type": "Pass", "Result": "low", "End": true } } }
                """,
                new JObject { ["score"] = 10 });

            Assert.Equal("low", exec.Output?.ToString());
        }

        [Fact]
        public async Task Choice_NoMatchAndNoDefault_FailsExecution()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "C", "States": {
                    "C": { "Type": "Choice", "Choices": [
                        { "Variable": "$.score", "NumericGreaterThan": 50, "Next": "High" } ], "End": true },
                    "High": { "Type": "Pass", "End": true } } }
                """,
                new JObject { ["score"] = 10 });

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.NoChoiceMatched", exec.ErrorCode);
        }

        [Fact]
        public async Task Choice_IsPresentRule()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "C", "States": {
                    "C": { "Type": "Choice", "Choices": [
                        { "Variable": "$.damageReport", "IsPresent": true, "Next": "Damaged" } ],
                        "Default": "Clean" },
                    "Damaged": { "Type": "Pass", "Result": "damaged", "End": true },
                    "Clean": { "Type": "Pass", "Result": "clean", "End": true } } }
                """,
                new JObject { ["damageReport"] = "cracked glass" });

            Assert.Equal("damaged", exec.Output?.ToString());
        }

        // ---------- Wait ----------

        [Fact]
        public async Task Wait_ProgressesToNextState()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "W", "States": {
                    "W": { "Type": "Wait", "Seconds": 0, "Next": "E" },
                    "E": { "Type": "Succeed" } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
        }

        // ---------- Task / Retry / Catch ----------

        [Fact]
        public async Task Task_Failure_PropagatesErrorCode()
        {
            var invoker = new FakeInvoker().OnThrows("svc://down",
                new StepEngineException("States.TaskFailed", "service down"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": { "Type": "Task", "Resource": "svc://down", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.TaskFailed", exec.ErrorCode);
        }

        [Fact]
        public async Task Retry_SucceedsAfterTransientFailures()
        {
            var invoker = new FakeInvoker().OnFlaky("svc://flaky", 2, new JObject { ["ok"] = true });

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://flaky",
                    "Retry": [ { "ErrorEquals": ["Flaky.Error"], "IntervalSeconds": 0, "MaxAttempts": 3, "BackoffRate": 2 } ],
                    "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal(3, invoker.Calls.Count); // two failures + one success
        }

        [Fact]
        public async Task Retry_ExhaustsAndFails()
        {
            var invoker = new FakeInvoker().OnFlaky("svc://flaky", 5, new JObject { ["ok"] = true });

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://flaky",
                    "Retry": [ { "ErrorEquals": ["Flaky.Error"], "IntervalSeconds": 0, "MaxAttempts": 2 } ],
                    "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("Flaky.Error", exec.ErrorCode);
            Assert.Equal(3, invoker.Calls.Count); // MaxAttempts counts retries: initial attempt + 2 retries
        }

        [Fact]
        public async Task Retry_OnlyMatchesListedErrors()
        {
            var invoker = new FakeInvoker().OnThrows("svc://other",
                new StepEngineException("States.Runtime", "different failure"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://other",
                    "Retry": [ { "ErrorEquals": ["Flaky.Error"], "IntervalSeconds": 0, "MaxAttempts": 5 } ],
                    "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Single(invoker.Calls); // no retry for an unmatched error
        }

        [Fact]
        public async Task Catch_RoutesToNextState()
        {
            var invoker = new FakeInvoker().OnThrows("svc://down",
                new StepEngineException("Flaky.Error", "boom"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": {
                    "T": { "Type": "Task", "Resource": "svc://down",
                        "Catch": [ { "ErrorEquals": ["Flaky.Error"], "Next": "Handled" } ],
                        "End": true },
                    "Handled": { "Type": "Pass", "Result": "recovered", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal("recovered", exec.Output?.ToString());
        }

        [Fact]
        public async Task Catch_WithResultPath_MergesErrorDetails()
        {
            var invoker = new FakeInvoker().OnThrows("svc://down",
                new StepEngineException("Flaky.Error", "boom"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": {
                    "T": { "Type": "Task", "Resource": "svc://down",
                        "Catch": [ { "ErrorEquals": ["Flaky.Error"], "Next": "Handled", "ResultPath": "$.error" } ],
                        "End": true },
                    "Handled": { "Type": "Pass", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal("Flaky.Error", exec.Output!["error"]?["Error"]?.ToString());
        }

        [Fact]
        public async Task Catch_WithoutResultPath_ReplacesPayload()
        {
            var invoker = new FakeInvoker().OnThrows("svc://down",
                new StepEngineException("Flaky.Error", "boom"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": {
                    "T": { "Type": "Task", "Resource": "svc://down",
                        "Catch": [ { "ErrorEquals": ["Flaky.Error"], "Next": "Handled" } ],
                        "End": true },
                    "Handled": { "Type": "Pass", "End": true } } }
                """,
                new JObject { ["original"] = "payload" });

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.Equal("Flaky.Error", exec.Output!["Error"]?.ToString()); // original payload replaced
        }

        [Fact]
        public async Task Catch_FirstMatchingRuleWins()
        {
            var invoker = new FakeInvoker().OnThrows("svc://down",
                new StepEngineException("Flaky.Error", "boom"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": {
                    "T": { "Type": "Task", "Resource": "svc://down",
                        "Catch": [
                            { "ErrorEquals": ["Flaky.Error"], "Next": "First" },
                            { "ErrorEquals": ["States.ALL"], "Next": "All" } ],
                        "End": true },
                    "First": { "Type": "Pass", "Result": "first", "End": true },
                    "All": { "Type": "Pass", "Result": "all", "End": true } } }
                """);

            Assert.Equal("first", exec.Output?.ToString());
        }

        // ---------- Parallel / Map ----------

        [Fact]
        public async Task Parallel_RunsEveryBranchAndJoinsResults()
        {
            var invoker = new FakeInvoker()
                .On("svc://a", _ => new JObject { ["branch"] = "a" })
                .On("svc://b", _ => new JObject { ["branch"] = "b" });

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "P", "States": { "P": {
                    "Type": "Parallel",
                    "Branches": [
                        { "StartAt": "A", "States": { "A": { "Type": "Task", "Resource": "svc://a", "End": true } } },
                        { "StartAt": "B", "States": { "B": { "Type": "Task", "Resource": "svc://b", "End": true } } }
                    ],
                    "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var results = (JArray)exec.Output!;
            Assert.Equal(2, results.Count);
            Assert.Contains(results, r => r["branch"]?.ToString() == "a");
            Assert.Contains(results, r => r["branch"]?.ToString() == "b");
        }

        [Fact]
        public async Task Parallel_BranchFailure_FailsTheExecution()
        {
            var invoker = new FakeInvoker()
                .On("svc://ok", _ => new JObject { ["branch"] = "ok" })
                .OnThrows("svc://bad", new StepEngineException("Branch.Error", "branch down"));

            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "P", "States": { "P": {
                    "Type": "Parallel",
                    "Branches": [
                        { "StartAt": "A", "States": { "A": { "Type": "Task", "Resource": "svc://ok", "End": true } } },
                        { "StartAt": "B", "States": { "B": { "Type": "Task", "Resource": "svc://bad", "End": true } } }
                    ],
                    "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("Branch.Error", exec.ErrorCode);
        }

        [Fact]
        public async Task Map_IteratesItemsAndCollectsOutputs()
        {
            var invoker = new FakeInvoker();
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "M", "States": { "M": {
                    "Type": "Map",
                    "ItemsPath": "$.items",
                    "Iterator": { "StartAt": "Tag", "States": {
                        "Tag": { "Type": "Pass", "Parameters": { "item.$": "$", "tagged": true }, "End": true } } },
                    "End": true } } }
                """,
                new JObject { ["items"] = new JArray(1, 2, 3) });

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var results = (JArray)exec.Output!;
            Assert.Equal(3, results.Count);
            Assert.All(results, r => Assert.Equal(true, (bool?)r["tagged"]));
            Assert.Equal(new[] { 1, 2, 3 }, results.Select(r => (int)r["item"]!));
        }

        [Fact]
        public async Task Map_NonArrayItemsPath_FailsRuntime()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "M", "States": { "M": {
                    "Type": "Map", "ItemsPath": "$.items",
                    "Iterator": { "StartAt": "Tag", "States": { "Tag": { "Type": "Pass", "End": true } } },
                    "End": true } } }
                """,
                new JObject { ["items"] = "not-an-array" });

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.Runtime", exec.ErrorCode);
        }

        // ---------- Input/output pipeline ----------

        [Fact]
        public async Task InputPath_SelectsSubtreeForTheTask()
        {
            var invoker = new FakeInvoker().On("svc://echo", input => input);
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://echo", "InputPath": "$.payload", "End": true } } }
                """,
                new JObject { ["payload"] = new JObject { ["sku"] = "TANK-190" }, ["noise"] = 1 });

            Assert.Equal("TANK-190", exec.Output!["sku"]?.ToString());
            Assert.Null(exec.Output!["noise"]);
        }

        [Fact]
        public async Task ResultSelector_ShapesTaskResult()
        {
            var invoker = new FakeInvoker().On("svc://full",
                _ => new JObject { ["keep"] = "yes", ["drop"] = "no" });
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://full",
                    "ResultSelector": { "kept.$": "$.keep" },
                    "End": true } } }
                """);

            Assert.Equal("yes", exec.Output!["kept"]?.ToString());
            Assert.Null(exec.Output!["drop"]);
        }

        [Fact]
        public async Task ResultPath_MergesTaskResultIntoInput()
        {
            var invoker = new FakeInvoker().On("svc://ok", _ => new JObject { ["result"] = 7 });
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://ok", "ResultPath": "$.step", "End": true } } }
                """,
                new JObject { ["existing"] = true });

            Assert.Equal(true, (bool?)exec.Output!["existing"]);
            Assert.Equal(7, (int)exec.Output!["step"]!["result"]!);
        }

        [Fact]
        public async Task OutputPath_SelectsFromFinalPayload()
        {
            var invoker = new FakeInvoker().On("svc://ok", _ => new JObject { ["result"] = new JObject { ["v"] = 1 } });
            var (exec, _) = await RunAsync(invoker,
                """
                { "StartAt": "T", "States": { "T": {
                    "Type": "Task", "Resource": "svc://ok", "OutputPath": "$.result", "End": true } } }
                """);

            Assert.Equal(1, (int)exec.Output!["v"]!);
        }

        // ---------- Definition validation & checkpoints ----------

        [Fact]
        public async Task StartAtPointingAtMissingState_FailsRuntime()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "Ghost", "States": { "Real": { "Type": "Pass", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.Runtime", exec.ErrorCode);
        }

        [Fact]
        public async Task TaskWithoutResource_FailsRuntime()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "T", "States": { "T": { "Type": "Task", "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.Runtime", exec.ErrorCode);
        }

        [Fact]
        public async Task TerminalStateWithoutNextOrEnd_FailsRuntime()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "P", "States": { "P": { "Type": "Pass" } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.Runtime", exec.ErrorCode);
        }

        [Fact]
        public async Task Checkpoint_IsInvokedDuringRun()
        {
            var (exec, checkpoints) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "A", "States": {
                    "A": { "Type": "Pass", "Next": "B" },
                    "B": { "Type": "Pass", "Next": "C" },
                    "C": { "Type": "Succeed" } } }
                """);

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            Assert.True(checkpoints > 0, "expected at least one checkpoint callback");
        }

        [Fact]
        public async Task History_RecordsStateTransitions()
        {
            var (exec, _) = await RunAsync(new FakeInvoker(),
                """
                { "StartAt": "A", "States": {
                    "A": { "Type": "Pass", "Next": "B" },
                    "B": { "Type": "Succeed" } } }
                """);

            Assert.NotEmpty(exec.History);
            Assert.Contains(exec.History, h => h.State == "A");
            Assert.Contains(exec.History, h => h.State == "B");
        }
    }
}
