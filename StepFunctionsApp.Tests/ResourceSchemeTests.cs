using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using StepFlow.DataModel.Entities.DataSource;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Resource-scheme coverage through the real CompositeResourceInvoker: internal://, eav://,
    /// sql://, rule://, rules://, transform://, flow://, ai://, tool://, http(s)://, dataexchange://,
    /// ssh:// and fetch:// — including their error paths.
    /// </summary>
    public class ResourceSchemeTests
    {
        private static string CreateSqliteDb(string dir, string name, string setupSql)
        {
            var path = Path.Combine(dir, name);
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = setupSql;
            command.ExecuteNonQuery();
            return path;
        }

        // ---------- internal:// ----------

        [Fact]
        public async Task Internal_Echo_ReturnsDeepClone()
        {
            using var engine = new TestEngine();
            var input = new JObject { ["a"] = new JObject { ["b"] = 1 } };

            var result = await engine.Invoker.InvokeAsync("internal://echo", input, default);

            Assert.True(JToken.DeepEquals(input, result));
            ((JObject)input["a"]!)["b"] = 999; // mutate the original
            Assert.Equal(1, (int)result["a"]!["b"]!); // clone unaffected
        }

        [Fact]
        public async Task Internal_StatusResources_Respond()
        {
            using var engine = new TestEngine();

            Assert.NotNull(await engine.Invoker.InvokeAsync("internal://engine/status", new JObject(), default));
            Assert.NotNull(await engine.Invoker.InvokeAsync("internal://rules/status", new JObject(), default));
            Assert.NotNull(await engine.Invoker.InvokeAsync("internal://transform/status", new JObject(), default));
        }

        [Fact]
        public async Task Internal_Unknown_ThrowsTaskFailed()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync("internal://nope", new JObject(), default));
            Assert.Equal("States.TaskFailed", ex.ErrorCode);
        }

        // ---------- eav:// ----------

        [Fact]
        public async Task Eav_WriteReadUpdatePatchDelete_RoundTrip()
        {
            using var engine = new TestEngine();

            var written = await engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "write",
                ["values"] = new JObject { ["sku"] = "X", ["qty"] = 1 },
            }, default);
            Assert.Equal(1, (int)written["count"]!);

            var rows = (JArray)await engine.Invoker.InvokeAsync("eav://widgets", new JObject { ["operation"] = "read" }, default);
            Assert.Single(rows);
            Assert.Equal("X", rows[0]!["sku"]?.ToString());

            var rowKeyId = engine.EavRows.ListRows("widgets").First().RowKeyId;

            var updated = await engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "update",
                ["rowKeyId"] = rowKeyId,
                ["values"] = new JObject { ["sku"] = "Y" },
            }, default);
            Assert.Equal(true, (bool?)updated["updated"]);

            var patched = await engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "patch",
                ["rowKeyId"] = rowKeyId,
                ["values"] = new JObject { ["qty"] = 9 },
            }, default);
            Assert.Equal(true, (bool?)patched["patched"]);

            rows = (JArray)await engine.Invoker.InvokeAsync("eav://widgets", new JObject { ["operation"] = "read" }, default);
            Assert.Equal("Y", rows[0]!["sku"]?.ToString());
            Assert.Equal(9, (int)rows[0]!["qty"]!);

            var removed = await engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "delete",
                ["rowKeyId"] = rowKeyId,
            }, default);
            Assert.Equal(true, (bool?)removed["removed"]);

            rows = (JArray)await engine.Invoker.InvokeAsync("eav://widgets", new JObject { ["operation"] = "read" }, default);
            Assert.Empty(rows);
        }

        [Fact]
        public async Task Eav_UpdateMissingRow_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(() => engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "update",
                ["rowKeyId"] = "no-such-row",
                ["values"] = new JObject { ["sku"] = "Z" },
            }, default));
            Assert.Equal("States.TaskFailed", ex.ErrorCode);
        }

        [Fact]
        public async Task Eav_UnknownOperation_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(() => engine.Invoker.InvokeAsync("eav://widgets", new JObject
            {
                ["operation"] = "explode",
            }, default));
            Assert.Equal("States.TaskFailed", ex.ErrorCode);
        }

        // ---------- sql:// ----------

        [Fact]
        public async Task Sql_QueryAndNonQuery_ReturnRowsAndChanges()
        {
            using var engine = new TestEngine();
            var db = CreateSqliteDb(engine.Root, "shop.sqlite",
                "CREATE TABLE orders (id INTEGER PRIMARY KEY, total REAL); INSERT INTO orders (total) VALUES (10), (20);");

            var query = await engine.Invoker.InvokeAsync("sql://ignored", new JObject
            {
                ["connectionString"] = db,
                ["query"] = "SELECT COUNT(*) AS n FROM orders",
            }, default);
            Assert.Equal(1, (int)query["count"]!);
            Assert.Equal(2, (int)query["rows"]![0]!["n"]!);

            var insert = await engine.Invoker.InvokeAsync("sql://ignored", new JObject
            {
                ["connectionString"] = db,
                ["query"] = "INSERT INTO orders (total) VALUES (30)",
            }, default);
            Assert.Equal(1, (int)insert["changes"]!);
        }

        [Fact]
        public async Task Sql_LogicalDataSourceName_ResolvesFromConfig()
        {
            using var engine = new TestEngine(config: new Dictionary<string, string>
            {
                ["SqlDataSources:shop"] = CreateSqliteDb(Path.GetTempPath(), $"logical-{Guid.NewGuid():N}.sqlite",
                    "CREATE TABLE t (v INTEGER); INSERT INTO t (v) VALUES (42);"),
            });

            var result = await engine.Invoker.InvokeAsync("sql://shop", new JObject
            {
                ["query"] = "SELECT v FROM t",
            }, default);

            Assert.Equal(42, (int)result["rows"]![0]!["v"]!);
        }

        [Fact]
        public async Task Sql_MissingQuery_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync("sql://some.sqlite", new JObject(), default));
            Assert.Equal("States.TaskFailed", ex.ErrorCode);
        }

        // ---------- rule:// (SQL rules) ----------

        [Fact]
        public async Task Rule_EvaluatesExpressionWithParameterSubstitution()
        {
            using var engine = new TestEngine();
            engine.RuleEngine.RegisterRule("CreditCheck", new RuleDefinition
            {
                RuleId = "CreditCheck",
                Name = "Credit check",
                Expression = "SELECT CASE WHEN {score} >= 600 THEN 1 ELSE 0 END",
            });

            var pass = await engine.Invoker.InvokeAsync("rule://CreditCheck", new JObject { ["score"] = 700 }, default);
            Assert.Equal(true, (bool?)pass["Status"]);
            Assert.Equal(false, (bool?)pass["HasErrored"]);

            var fail = await engine.Invoker.InvokeAsync("rule://CreditCheck", new JObject { ["score"] = 500 }, default);
            Assert.Equal(false, (bool?)fail["Status"]);
        }

        [Fact]
        public async Task Rule_UnknownRule_ReportsErrored()
        {
            using var engine = new TestEngine();

            var result = await engine.Invoker.InvokeAsync("rule://NoSuchRule", new JObject(), default);

            Assert.Equal(false, (bool?)result["Status"]);
            Assert.Equal(true, (bool?)result["HasErrored"]);
        }

        // ---------- rules:// (Microsoft RulesEngine workflows) ----------

        [Fact]
        public async Task MsRules_Workflow_EvaluatesLambdaExpression()
        {
            using var engine = new TestEngine();
            engine.MsRules.RegisterWorkflow("credit", JArray.Parse(
                """[{"RuleName":"min-score","Expression":"score >= 600","ErrorMessage":"credit too low"}]"""));

            var pass = (JObject)await engine.Invoker.InvokeAsync("rules://credit", new JObject { ["score"] = 700 }, default);
            Assert.Equal(true, (bool?)pass["success"]);

            var fail = (JObject)await engine.Invoker.InvokeAsync("rules://credit", new JObject { ["score"] = 500 }, default);
            Assert.Equal(false, (bool?)fail["success"]);
        }

        // ---------- transform:// ----------

        [Fact]
        public async Task Transform_Query_WithInlineData_ReturnsRows()
        {
            using var engine = new TestEngine();

            var result = await engine.Invoker.InvokeAsync("transform://query", new JObject
            {
                ["table"] = "lines",
                ["data"] = new JArray(
                    new JObject { ["qty"] = 100, ["unitPrice"] = 15 },
                    new JObject { ["qty"] = 20, ["unitPrice"] = 25 }),
                ["sql"] = "SELECT SUM(qty * unitPrice) AS total FROM lines",
            }, default);

            Assert.Equal(1, (int)result["rowCount"]!);
            Assert.Equal(2000, (int)result["rows"]![0]!["total"]!);
        }

        [Fact]
        public async Task Transform_Jsonata_EvaluatesExpression()
        {
            using var engine = new TestEngine();

            var result = await engine.Invoker.InvokeAsync("transform://jsonata", new JObject
            {
                ["expression"] = "$.lines[0].qty",
                ["input_data"] = new JObject { ["lines"] = new JArray(new JObject { ["qty"] = 3 }) },
            }, default);

            Assert.Equal(3, (int)result);
        }

        [Fact]
        public async Task Transform_Jsonata_MissingExpression_Throws()
        {
            using var engine = new TestEngine();

            await Assert.ThrowsAnyAsync<Exception>(
                () => engine.Invoker.InvokeAsync("transform://jsonata", new JObject(), default));
        }

        // ---------- flow:// ----------

        [Fact]
        public async Task Flow_SubFlow_ReturnsChildOutput()
        {
            using var engine = new TestEngine();
            var childId = engine.Register(
                """{ "StartAt": "P", "States": { "P": { "Type": "Pass", "Result": { "child": "ok" }, "End": true } } }""",
                name: "child-flow");

            var result = await engine.Invoker.InvokeAsync($"flow://{childId}", new JObject(), default);

            Assert.Equal("ok", result["child"]?.ToString());
        }

        [Fact]
        public async Task Flow_FailedSubFlow_PropagatesErrorCode()
        {
            using var engine = new TestEngine();
            var childId = engine.Register(
                """{ "StartAt": "F", "States": { "F": { "Type": "Fail", "Error": "ChildFail", "End": true } } }""",
                name: "failing-child");

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync($"flow://{childId}", new JObject(), default));
            Assert.Equal("ChildFail", ex.ErrorCode);
        }

        // ---------- ai:// and tool:// ----------

        [Fact]
        public async Task Ai_ReturnsModelResult()
        {
            using var engine = new TestEngine();
            engine.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"answer\":\"approve\"}"),
            };

            var result = await engine.Invoker.InvokeAsync("ai://decision", new JObject { ["question"] = "ok?" }, default);

            Assert.Equal("approve", result["answer"]?.ToString());
            Assert.Contains("/api/ai/ask", engine.Http.Requests[0].RequestUri!.ToString());
        }

        [Fact]
        public async Task Ai_IsError_ThrowsTaskFailed()
        {
            using var engine = new TestEngine();
            engine.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"isError\":true,\"errorMessage\":\"model down\"}"),
            };

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync("ai://decision", new JObject(), default));
            Assert.Equal("States.TaskFailed", ex.ErrorCode);
            Assert.Contains("model down", ex.Message);
        }

        [Fact]
        public async Task Tool_CallsToolEndpoint()
        {
            using var engine = new TestEngine();
            engine.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":\"ok\"}"),
            };

            var result = await engine.Invoker.InvokeAsync("tool://echo-tool", new JObject { ["x"] = 1 }, default);

            Assert.Equal("ok", result["result"]?.ToString());
            Assert.Contains("/api/tools/echo-tool/execute", engine.Http.Requests[0].RequestUri!.ToString());
        }

        // ---------- http(s):// ----------

        [Fact]
        public async Task Http_PostsInputAndReturnsBody()
        {
            using var engine = new TestEngine();
            engine.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}"),
            };

            var result = await engine.Invoker.InvokeAsync("https://example.test/api", new JObject { ["a"] = 1 }, default);

            Assert.Equal(true, (bool?)result["ok"]);
            Assert.Single(engine.Http.Requests);
        }

        // ---------- dataexchange:// ----------

        [Fact]
        public async Task DataExchange_MissingProfile_Throws()
        {
            using var engine = new TestEngine();

            await Assert.ThrowsAnyAsync<Exception>(
                () => engine.Invoker.InvokeAsync("dataexchange://no-such-profile", new JObject(), default));
        }

        [Fact]
        public void DataExchange_ProfileStore_SaveGetLoadAll_RoundTrip()
        {
            using var engine = new TestEngine();

            var profile = new DataExchangeProfile { DataExchangeProfileName = "Supplier Invoices" };
            var id = engine.Profiles.Save(profile);

            Assert.False(string.IsNullOrWhiteSpace(id));
            var loaded = engine.Profiles.Get(id);
            Assert.NotNull(loaded);
            Assert.Equal("Supplier Invoices", loaded!.DataExchangeProfileName);
            Assert.Single(engine.Profiles.LoadAll());
            Assert.True(File.Exists(Path.Combine(engine.Root, id, "profile.json")));
        }

        // ---------- ssh:// and fetch:// (error paths — real brokers need live infra) ----------

        [Fact]
        public async Task Ssh_UnknownHost_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync("ssh://ghost-host", new JObject { ["command"] = "dir" }, default));
            Assert.StartsWith("Ssh.", ex.ErrorCode);
        }

        [Fact]
        public async Task Fetch_UnknownHost_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.Invoker.InvokeAsync("fetch://ghost-host?proto=scp", new JObject(), default));
            Assert.True(ex.ErrorCode.StartsWith("Ssh.") || ex.ErrorCode.StartsWith("Fetch."), ex.ErrorCode);
        }
    }
}
