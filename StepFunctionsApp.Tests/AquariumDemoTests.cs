using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// End-to-end Aquarium Store business scenarios (demos/aquarium/*.json) run through the real
    /// engine with an in-memory broker: every demo flow executes to a business outcome — stock
    /// booked, claims raised, orders approved/rejected, invoices posted, projects chased — and the
    /// ASL features each scenario exercises (queue messaging, rules, forms, human tasks,
    /// parallel/map, retry/catch, duplicate detection, EAV, DuckDB transforms).
    /// </summary>
    public class AquariumDemoTests
    {
        private static string LoadDemo(string fileName)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "demos", "aquarium", fileName)))
                dir = dir.Parent;
            if (dir == null) throw new InvalidOperationException($"demos/aquarium/{fileName} not found from {AppContext.BaseDirectory}");
            return File.ReadAllText(Path.Combine(dir.FullName, "demos", "aquarium", fileName));
        }

        private static async Task<Execution?> WaitForStoreAsync(
            TestEngine engine, string executionId, Func<Execution, bool> done, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            Execution? current = null;
            while (DateTime.UtcNow < deadline)
            {
                current = (await engine.FlowState.LoadAsync(executionId))?.Execution;
                if (current != null && done(current)) return current;
                await Task.Delay(100);
            }
            return current ?? (await engine.FlowState.LoadAsync(executionId))?.Execution;
        }

        private static string TaskIdAt(Execution exec, int occurrence) =>
            exec.History.Where(h => (h.Type == "HumanTaskCreated" || h.Type == "FormCaptureCreated") && h.Data?["taskId"] != null)
                .ElementAt(occurrence - 1).Data!["taskId"]!.ToString();

        private static JToken? SentBodyJson(TestEngine engine, string queue)
        {
            var msg = engine.FakeQueue.Sent.LastOrDefault(s => s.Queue == queue);
            return msg == null ? null : JToken.Parse(Encoding.UTF8.GetString(msg.Body));
        }

        private static string[] SentKinds(TestEngine engine, string queue) =>
            engine.FakeQueue.Sent
                .Where(s => s.Queue == queue)
                .Select(s => JToken.Parse(Encoding.UTF8.GetString(s.Body))["kind"]?.ToString() ?? "")
                .ToArray();

        private static JObject? EavRow(TestEngine engine, string domain, Func<JObject, bool> match) =>
            engine.EavRows.ListRows(domain).Select(r => r.Values).FirstOrDefault(match);

        private static void RegisterCreditRule(TestEngine engine) =>
            engine.RuleEngine.RegisterRule("CreditCheck", new RuleDefinition
            {
                RuleId = "CreditCheck",
                Name = "Order credit check",
                Expression = "SELECT CASE WHEN {creditScore} >= 600 THEN 1 ELSE 0 END",
            });

        private static void SaveShippingForm(TestEngine engine) =>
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

        // ---------- Goods received ----------

        [Fact]
        public async Task GoodsReceipt_CleanShipment_BooksStockAndNotifiesWarehouse()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("goods-received",
                new JObject { ["sku"] = "TANK-190", ["qty"] = 4 }, messageId: "gr-1");

            var exec = await engine.RunAsync(LoadDemo("aq-goods-receipt.json"));

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var row = EavRow(engine, "inventory", v => v["sku"]?.ToString() == "TANK-190");
            Assert.NotNull(row);
            Assert.Equal("available", row!["status"]?.ToString());
            Assert.Equal(4, (int)row!["qty"]!);

            var notice = SentBodyJson(engine, "inventory-updates");
            Assert.NotNull(notice);
            Assert.Equal("stock-booked", notice!["kind"]?.ToString());
            Assert.Equal("TANK-190", notice!["sku"]?.ToString());
            Assert.Null(SentBodyJson(engine, "supplier-exceptions")); // no claim on a clean shipment
        }

        [Fact]
        public async Task GoodsReceipt_DamagedShipment_QuarantinesAndRaisesClaim()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("goods-received", new JObject
            {
                ["sku"] = "PLANT-07",
                ["qty"] = 10,
                ["damageReport"] = "cracked glass, 2 units broken",
            }, messageId: "gr-2");

            var exec = await engine.RunAsync(LoadDemo("aq-goods-receipt.json"));

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var row = EavRow(engine, "inventory", v => v["sku"]?.ToString() == "PLANT-07");
            Assert.NotNull(row);
            Assert.Equal("quarantine", row!["status"]?.ToString());
            Assert.Equal("cracked glass, 2 units broken", row!["damageReport"]?.ToString());

            var claim = SentBodyJson(engine, "supplier-exceptions");
            Assert.NotNull(claim);
            Assert.Equal("damage-claim", claim!["kind"]?.ToString());
            Assert.Equal("PLANT-07", claim!["sku"]?.ToString());
            Assert.Null(SentBodyJson(engine, "inventory-updates")); // damaged stock is not booked
        }

        // ---------- Order processing ----------

        [Fact]
        public async Task OrderProcessing_HighValueOrder_GoesThroughFormAndApproval()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default);
            try
            {
                RegisterCreditRule(engine);
                SaveShippingForm(engine);
                engine.FakeQueue.Preload("orders", new JObject
                {
                    ["orderId"] = "AQ-100",
                    ["creditScore"] = 700,
                    ["total"] = 8000,
                    ["sku"] = "FISH-1",
                }, messageId: "ord-1");

                var exec = await engine.RunAsync(LoadDemo("aq-order-processing.json"));

                // Suspends on the shipping FormCapture first…
                Assert.Equal(ExecutionStatus.Suspended, exec.Status);
                await engine.Service.CompleteHumanTaskAsync(TaskIdAt(exec, 1), new JObject { ["tracking"] = "TRK-9" });

                // …then on the high-value HumanTask approval.
                var afterForm = await WaitForStoreAsync(engine, exec.ExecutionId,
                    e => e.Status == ExecutionStatus.Suspended && e.History.Count(h => h.Data?["taskId"] != null) >= 2);
                Assert.NotNull(afterForm);
                await engine.Service.CompleteHumanTaskAsync(TaskIdAt(afterForm!, 2), new JObject { ["approved"] = true });

                var final = await WaitForStoreAsync(engine, exec.ExecutionId, e => e.Status == ExecutionStatus.Succeeded);
                Assert.NotNull(final);
                Assert.Equal(ExecutionStatus.Succeeded, final!.Status);

                // Parallel fulfilment: both branches ran (reservation + picking notice).
                var fulfilment = (JArray)final.Output!["fulfilment"]!;
                Assert.Equal(2, fulfilment.Count);

                var reserved = EavRow(engine, "inventory", v => v["orderId"]?.ToString() == "AQ-100");
                Assert.NotNull(reserved);
                Assert.Equal("reserved", reserved!["status"]?.ToString());

                var pick = SentBodyJson(engine, "fulfilment");
                Assert.NotNull(pick);
                Assert.Equal("pick", pick!["kind"]?.ToString());
                Assert.Equal("AQ-100", pick!["orderId"]?.ToString());

                // The captured form data is merged into the payload.
                Assert.Contains("TRK-9", final.Output!["shipping"]!.ToString());
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task OrderProcessing_LowCreditOrder_IsRejectedWithoutFulfilment()
        {
            using var engine = new TestEngine();
            RegisterCreditRule(engine);
            engine.FakeQueue.Preload("orders", new JObject
            {
                ["orderId"] = "AQ-101",
                ["creditScore"] = 400,
                ["total"] = 250,
                ["sku"] = "FISH-2",
            }, messageId: "ord-2");

            var exec = await engine.RunAsync(LoadDemo("aq-order-processing.json"));

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var rejected = SentBodyJson(engine, "orders-rejected");
            Assert.NotNull(rejected);
            Assert.Equal("rejected", rejected!["kind"]?.ToString());
            Assert.Equal("AQ-101", rejected!["orderId"]?.ToString());
            Assert.Empty(engine.EavRows.ListRows("inventory")); // nothing reserved
            Assert.Null(SentBodyJson(engine, "fulfilment"));
        }

        // ---------- Supplier invoices ----------

        [Fact]
        public async Task SupplierInvoice_OverThreshold_RequiresApApprovalThenPosts()
        {
            using var engine = new TestEngine();
            await engine.Service.StartAsync(default);
            try
            {
                var exec = await engine.RunAsync(LoadDemo("aq-supplier-invoice.json"), new JObject
                {
                    ["supplier"] = "AquaFarms",
                    ["invoiceNo"] = "INV-1",
                    ["lines"] = new JArray(
                        new JObject { ["qty"] = 100, ["unitPrice"] = 15 },
                        new JObject { ["qty"] = 20, ["unitPrice"] = 25 }), // 1500 + 500 = 2000
                });

                Assert.Equal(ExecutionStatus.Suspended, exec.Status); // > $1000 → AP approval
                await engine.Service.CompleteHumanTaskAsync(TaskIdAt(exec, 1), new JObject { ["approved"] = true });

                var final = await WaitForStoreAsync(engine, exec.ExecutionId, e => e.Status == ExecutionStatus.Succeeded);
                Assert.NotNull(final);

                var posted = EavRow(engine, "invoices", v => v["invoiceNo"]?.ToString() == "INV-1");
                Assert.NotNull(posted);
                Assert.Equal("posted", posted!["status"]?.ToString());
                Assert.Equal(2000, (int)posted!["total"]!);

                var notice = SentBodyJson(engine, "accounts-payable");
                Assert.NotNull(notice);
                Assert.Equal("invoice-posted", notice!["kind"]?.ToString());
                Assert.Equal(2000, (int)notice!["total"]!);
            }
            finally
            {
                await engine.Service.StopAsync(default);
            }
        }

        [Fact]
        public async Task SupplierInvoice_BelowThreshold_PostsWithoutApproval()
        {
            using var engine = new TestEngine();

            var exec = await engine.RunAsync(LoadDemo("aq-supplier-invoice.json"), new JObject
            {
                ["supplier"] = "CoralSupplies",
                ["invoiceNo"] = "INV-2",
                ["lines"] = new JArray(new JObject { ["qty"] = 10, ["unitPrice"] = 30 }), // 300 ≤ 1000
            });

            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var posted = EavRow(engine, "invoices", v => v["invoiceNo"]?.ToString() == "INV-2");
            Assert.NotNull(posted);
            Assert.Equal(300, (int)posted!["total"]!);
            Assert.NotNull(SentBodyJson(engine, "accounts-payable"));
        }

        // ---------- Tank projects ----------

        [Fact]
        public async Task TankProject_WithinBudget_ChasesMissingDeliveryConfirmation()
        {
            using var engine = new TestEngine();

            var exec = await engine.RunAsync(LoadDemo("aq-tank-project.json"), new JObject
            {
                ["projectId"] = "PRJ-1",
                ["bom"] = new JArray(
                    new JObject { ["item"] = "glass", ["qty"] = 2, ["unitCost"] = 400 },
                    new JObject { ["item"] = "frame", ["qty"] = 1, ["unitCost"] = 400 }), // 1200 ≤ 2500
            });

            // No confirmation on supplier-confirmations → Catch routes to ChaseSupplier; the project still succeeds.
            Assert.Equal(ExecutionStatus.Succeeded, exec.Status);
            var kinds = SentKinds(engine, "supplier-orders");
            Assert.Contains("material-order", kinds);
            Assert.Contains("chase", kinds);
            Assert.NotNull(exec.Output!["deliveryError"]);
        }

        [Fact]
        public async Task TankProject_OverBudget_FailsWithCustomError()
        {
            using var engine = new TestEngine();

            var exec = await engine.RunAsync(LoadDemo("aq-tank-project.json"), new JObject
            {
                ["projectId"] = "PRJ-2",
                ["bom"] = new JArray(new JObject { ["item"] = "sump", ["qty"] = 1, ["unitCost"] = 3000 }),
            });

            Assert.Equal(ExecutionStatus.Failed, exec.Status);
            Assert.Equal("BudgetExceeded", exec.ErrorCode);
            Assert.Empty(SentKinds(engine, "supplier-orders")); // guarded before any order is placed
        }

        // ---------- Duplicate guard ----------

        [Fact]
        public async Task DuplicateGuard_RedeliveredOrderIsCaughtNotProcessedTwice()
        {
            using var engine = new TestEngine();
            // The same order delivered twice (broker redelivery): identical messageId.
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-200" }, messageId: "dup-order");
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-200" }, messageId: "dup-order");

            var first = await engine.RunAsync(LoadDemo("aq-duplicate-guard.json"));
            Assert.Equal(ExecutionStatus.Succeeded, first.Status);
            var row = EavRow(engine, "orders", v => v["orderId"]?.ToString() == "AQ-200");
            Assert.NotNull(row);
            Assert.Equal("processing", row!["status"]?.ToString());

            var second = await engine.RunAsync(LoadDemo("aq-duplicate-guard.json"));
            Assert.Equal(ExecutionStatus.Succeeded, second.Status);
            Assert.Equal("duplicate-skipped", second.Output!["status"]?.ToString());

            Assert.Single(engine.EavRows.ListRows("orders")); // exactly one processing, never two
        }
    }
}
