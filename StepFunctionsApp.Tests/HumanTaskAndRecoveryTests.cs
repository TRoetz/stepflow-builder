using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Suspension/resume lifecycle: HumanTask + FormCapture suspend-and-complete, checkpoint
    /// persistence, resume-from-checkpoint and boot auto-resume of interrupted executions.
    /// </summary>
    public class HumanTaskAndRecoveryTests
    {
        private const string SimpleFlow =
            """{ "StartAt": "P", "States": { "P": { "Type": "Pass", "End": true } } }""";

        /// <summary>Polls until the probe yields a matching execution (or the timeout expires).</summary>
        private static async Task<Execution?> WaitForAsync(
            Func<Task<Execution?>> probe, Func<Execution, bool> done, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            Execution? current = null;
            while (DateTime.UtcNow < deadline)
            {
                current = await probe();
                if (current != null && done(current)) return current;
                await Task.Delay(100);
            }
            return current ?? await probe();
        }

        private static string TaskIdOf(Execution exec) =>
            exec.History.First(h => h.Data?["taskId"] != null).Data!["taskId"]!.ToString();

        // ---------- HumanTask ----------

        [Fact]
        public async Task HumanTask_SuspendsThenResumesOnCompletion()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default);
            try
            {
                var exec = await engine.RunAsync(
                    """
                    { "StartAt": "Approve", "States": { "Approve": {
                        "Type": "HumanTask",
                        "Task": { "title": "Approve order", "assignee": "manager" },
                        "ResultPath": "$.approval",
                        "End": true } } }
                    """,
                    new JObject { ["orderId"] = "AQ-9" });

                Assert.Equal(ExecutionStatus.Suspended, exec.Status);
                var taskId = TaskIdOf(exec);

                var completed = await engine.Service.CompleteHumanTaskAsync(taskId, new JObject { ["approved"] = true });
                Assert.NotNull(completed);

                // The background resume loop picks the completion up and drives the execution to Succeeded.
                var final = await WaitForAsync(
                    () => engine.FlowState.LoadAsync(exec.ExecutionId).ContinueWith(t => t.Result?.Execution),
                    e => e.Status != ExecutionStatus.Suspended);

                Assert.Equal(ExecutionStatus.Succeeded, final!.Status);
                Assert.Equal(true, (bool?)final.Output!["approval"]!["approved"]);
                Assert.Equal("AQ-9", final.Output!["orderId"]?.ToString()); // pre-task payload preserved
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task CompleteUnknownTask_ReturnsNull()
        {
            using var engine = new TestEngine();
            Assert.Null(await engine.Service.CompleteHumanTaskAsync("no-such-task"));
        }

        [Fact]
        public async Task CompletingTwice_DoesNotResumeTwice()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default);
            try
            {
                var exec = await engine.RunAsync(
                    """
                    { "StartAt": "Approve", "States": { "Approve": {
                        "Type": "HumanTask", "Task": { "title": "t" }, "End": true } } }
                    """);
                var taskId = TaskIdOf(exec);

                await engine.Service.CompleteHumanTaskAsync(taskId, new JObject { ["approved"] = true });

                // Second completion is rejected — the task is no longer pending, so the flow cannot re-run.
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => engine.Service.CompleteHumanTaskAsync(taskId, new JObject { ["approved"] = true }));
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task HumanTaskWithoutStore_FailsRuntime()
        {
            var interpreter = new StepFunctionInterpreter(new FakeInvoker(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<StepFunctionInterpreter>.Instance);
            var definition = JObject.Parse(
                    """{ "StartAt": "H", "States": { "H": { "Type": "HumanTask", "Task": { "title": "t" }, "End": true } } }""")
                .ToObject<StateMachineDefinition>()!;

            var exec = await interpreter.ExecuteAsync(definition, new JObject(), "e1", "sm1", default, e => Task.CompletedTask);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("States.Runtime", exec.ErrorCode);
        }

        // ---------- FormCapture ----------

        [Fact]
        public async Task FormCapture_SuspendsThenResumesWithSubmittedForm()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default);
            try
            {
                engine.Forms.Save(new FormDefinition
                {
                    FormId = "shipping-details",
                    Title = "Shipping details",
                    Page = new JObject
                    {
                        ["RootElements"] = new JArray
                        {
                            new JObject { ["type"] = "textfield", ["key"] = "tracking", ["label"] = "Tracking #" },
                        },
                    },
                });

                var exec = await engine.RunAsync(
                    """
                    { "StartAt": "Capture", "States": { "Capture": {
                        "Type": "FormCapture",
                        "Task": { "formId": "shipping-details" },
                        "ResultPath": "$.shipping",
                        "End": true } } }
                    """);

                Assert.Equal(ExecutionStatus.Suspended, exec.Status);
                var taskId = TaskIdOf(exec);

                await engine.Service.CompleteHumanTaskAsync(taskId, new JObject { ["tracking"] = "TRK-1" });

                var final = await WaitForAsync(
                    () => engine.FlowState.LoadAsync(exec.ExecutionId).ContinueWith(t => t.Result?.Execution),
                    e => e.Status != ExecutionStatus.Suspended);

                Assert.Equal(ExecutionStatus.Succeeded, final!.Status);
                Assert.Contains("TRK-1", final.Output!.ToString());
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task FormCapture_MissingFormDefinition_Fails()
        {
            using var engine = new TestEngine();
            var exec = await engine.RunAsync(
                """
                { "StartAt": "Capture", "States": { "Capture": {
                    "Type": "FormCapture", "Task": { "formId": "no-such-form" }, "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
        }

        // ---------- Checkpoints & recovery ----------

        [Fact]
        public async Task CompletedExecution_IsCheckpointedToDisk()
        {
            using var engine = new TestEngine();

            var exec = await engine.RunAsync(SimpleFlow);
            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);

            var files = Directory.GetFiles(Path.Combine(engine.Root, "flow-state"), "*.json", SearchOption.AllDirectories);
            Assert.NotEmpty(files);

            var record = await engine.Service.LoadStoredExecutionAsync(exec.ExecutionId);
            Assert.NotNull(record);
            Assert.Equal(exec.ExecutionId, record!.ExecutionId);
            Assert.NotNull(record.Definition.States);
        }

        [Fact]
        public async Task ResumeStoredExecution_RunsFromCheckpoint()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default); // the pump consumes the enqueued resume
            try
            {
                var definition = JObject.Parse(SimpleFlow).ToObject<StateMachineDefinition>()!;
                await engine.FlowState.SaveAsync(new FlowStateRecord
                {
                    ExecutionId = "exec-resume-1",
                    Definition = definition,
                    Execution = new Execution
                    {
                        ExecutionId = "exec-resume-1",
                        Status = ExecutionStatus.Suspended, // manual resume targets Suspended (or Failed) records
                        CurrentState = "P",
                        PendingInput = new JObject { ["n"] = 7 },
                        Input = new JObject { ["n"] = 7 },
                        StateMachineId = "sm-1",
                    },
                });

                var resumed = await engine.Service.ResumeStoredExecutionAsync("exec-resume-1");
                Assert.Equal(ExecutionStatus.Running, resumed.Status); // queued for the pump

                var final = await WaitForAsync(
                    () => engine.FlowState.LoadAsync("exec-resume-1").ContinueWith(t => t.Result?.Execution),
                    e => e.Status == ExecutionStatus.Succeeded);

                Assert.Equal(ExecutionStatus.Succeeded, final!.Status);
                Assert.Equal(7, (int)final.Output!["n"]!);
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task BootAutoResume_PicksUpRunningCheckpoint()
        {
            var root = Path.Combine(Path.GetTempPath(), "stepflow-boot-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                // "Crash": a Running execution is left on disk, then the host goes away.
                using (var firstHost = new TestEngine(sharedRoot: root))
                {
                    var definition = JObject.Parse(SimpleFlow).ToObject<StateMachineDefinition>()!;
                    await firstHost.FlowState.SaveAsync(new FlowStateRecord
                    {
                        ExecutionId = "exec-boot",
                        Definition = definition,
                        Execution = new Execution
                        {
                            ExecutionId = "exec-boot",
                            Status = ExecutionStatus.Running,
                            CurrentState = "P", // resume target: ResumeAsync throws States.Resume without it
                            Input = new JObject(),
                            StateMachineId = "sm-1",
                        },
                    });
                } // disposed with sharedRoot → the directory survives

                // "Restart": a fresh host over the same workspace auto-resumes the Running execution.
                using var secondHost = new TestEngine(sharedRoot: root);
                await secondHost.Service.StartAsync(default);
                try
                {
                    var final = await WaitForAsync(
                        () => secondHost.FlowState.LoadAsync("exec-boot").ContinueWith(t => t.Result?.Execution),
                        e => e.Status == ExecutionStatus.Succeeded);

                    Assert.Equal(ExecutionStatus.Succeeded, final!.Status);
                }
                finally
                {
                    await secondHost.Service.StopAsync(default);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public async Task DefinitionTimeout_MarksExecutionTimedOut()
        {
            using var engine = new TestEngine();

            var exec = await engine.RunAsync(
                """
                { "StartAt": "LongWait", "TimeoutSeconds": 1,
                  "States": { "LongWait": { "Type": "Wait", "Seconds": 5, "End": true } } }
                """);

            Assert.Equal(ExecutionStatus.TimedOut, exec.Status);
            Assert.Equal("States.Timeout", exec.ErrorCode);
        }
    }
}
