using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// queue:// contract tests against the real QueueMessageService with an in-memory broker:
    /// receive/send envelopes, wait-second resolution, duplicate detection modes, poison handling,
    /// error codes and ack/discard bookkeeping.
    /// </summary>
    public class QueueMessagingTests
    {
        private static JObject ReceiveOp(int? waitSeconds = null) =>
            waitSeconds == null ? new JObject { ["operation"] = "receive" }
                                : new JObject { ["operation"] = "receive", ["waitSeconds"] = waitSeconds };

        [Fact]
        public async Task Receive_ReturnsEnvelopeWithParsedJsonBody()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-1", ["qty"] = 12 }, messageId: "msg-1");

            var result = await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);

            Assert.Equal("fake", result["provider"]?.ToString());
            Assert.Equal("orders", result["queue"]?.ToString());
            Assert.Equal("application/json", result["contentType"]?.ToString());
            Assert.Equal("msg-1", result["messageId"]?.ToString());
            Assert.Equal("AQ-1", result["body"]?["orderId"]?.ToString());
            Assert.Equal(12, (int)result["body"]!["qty"]!);
            Assert.False(string.IsNullOrWhiteSpace(result["receivedAtUtc"]?.ToString()));
            // mark-then-ack: the message was acknowledged exactly once, after processing.
            Assert.Single(engine.FakeQueue.Acked);
        }

        [Fact]
        public async Task Receive_TextContentType_PassesBodyThroughAsText()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.PreloadText("notes", "hello tank crew", messageId: "t-1", contentType: "text/plain");

            var result = await engine.QueueService.ExecuteAsync("notes", ReceiveOp(), default);

            Assert.Equal("text/plain", result["contentType"]?.ToString());
            Assert.Equal("hello tank crew", result["body"]?.ToString());
        }

        [Fact]
        public async Task Receive_EmptyQueue_ThrowsNoMessage()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));
            Assert.Equal("Messaging.NoMessage", ex.ErrorCode);
        }

        [Fact]
        public async Task Receive_UsesWaitSecondsFromInput()
        {
            using var engine = new TestEngine();

            await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(waitSeconds: 5), default));

            Assert.Equal(new[] { 5 }, engine.FakeQueue.ReceiveWaits);
        }

        [Fact]
        public async Task Receive_UsesWaitSecondsFromQueueOverride()
        {
            using var engine = new TestEngine(m =>
                m.Queues["orders"] = new QueueEndpointOptions { WaitSeconds = 7 });

            await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal(new[] { 7 }, engine.FakeQueue.ReceiveWaits);
        }

        [Fact]
        public async Task Receive_UsesGlobalDefaultWaitSeconds()
        {
            using var engine = new TestEngine(m => m.DefaultWaitSeconds = 3);

            await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal(new[] { 3 }, engine.FakeQueue.ReceiveWaits);
        }

        [Fact]
        public async Task Receive_MarksDedupKeyAndAcks()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-2" }, messageId: "msg-2");

            var result = await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);

            var dedupKey = $"fake:orders:{result["messageId"]}";
            Assert.True(engine.Dedup.IsDuplicate(dedupKey));
            Assert.Single(engine.FakeQueue.Acked);
        }

        [Fact]
        public async Task Duplicate_ByMessageId_ThrowsAndConsumesRedelivery()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-3" }, messageId: "dup-1");
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-3" }, messageId: "dup-1");

            await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);
            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.DuplicateMessage", ex.ErrorCode);
            // Both deliveries were acked — the duplicate is consumed, never requeued into a loop.
            Assert.Equal(2, engine.FakeQueue.Acked.Count);
        }

        [Fact]
        public async Task Duplicate_SkipAction_ReturnsSkippedEnvelope()
        {
            using var engine = new TestEngine(m => m.DuplicateDetection.OnDuplicate = DuplicateAction.Skip);
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-4" }, messageId: "dup-2");
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-4" }, messageId: "dup-2");

            await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);
            var second = await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);

            Assert.Equal(true, (bool?)second["duplicate"]);
            Assert.Equal(true, (bool?)second["skipped"]);
            Assert.Equal(2, engine.FakeQueue.Acked.Count);
        }

        [Fact]
        public async Task Duplicate_WithoutMessageId_FallsBackToBodyHash()
        {
            using var engine = new TestEngine();
            // No message ids at all: the dedup key must be SHA-256 of the body.
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-5" });
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-5" });

            await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);
            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.DuplicateMessage", ex.ErrorCode);
        }

        [Fact]
        public async Task Duplicate_Disabled_ProcessesEveryDelivery()
        {
            using var engine = new TestEngine(m => m.DuplicateDetection.Enabled = false);
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-6" }, messageId: "dup-3");
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-6" }, messageId: "dup-3");

            var first = await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);
            var second = await engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default);

            Assert.Equal("AQ-6", first["body"]?["orderId"]?.ToString());
            Assert.Equal("AQ-6", second["body"]?["orderId"]?.ToString());
            Assert.Equal(2, engine.FakeQueue.Acked.Count);
        }

        [Fact]
        public async Task PoisonJson_ThrowsParseFailedAndIsDiscardedNotRequeued()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.PreloadText("orders", "{broken json", messageId: "poison-1", contentType: "application/json");

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.MessageParseFailed", ex.ErrorCode);
            Assert.Single(engine.FakeQueue.Discarded); // rejected without requeue
            Assert.Empty(engine.FakeQueue.Acked);
        }

        [Fact]
        public async Task BrokerFailure_IsWrappedAsReceiveFailed()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.FailNextReceiveWith = new InvalidOperationException("broker down");

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.ReceiveFailed", ex.ErrorCode);
            Assert.Contains("broker down", ex.Message);
        }

        [Fact]
        public async Task MissingQueue_PropagatesQueueNotFound()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.QueueMissing = true;

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.QueueNotFound", ex.ErrorCode);
        }

        [Fact]
        public async Task UnknownOperation_Throws()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", new JObject { ["operation"] = "purge" }, default));

            Assert.Equal("Messaging.UnknownOperation", ex.ErrorCode);
        }

        [Fact]
        public async Task UnknownProvider_Throws()
        {
            using var engine = new TestEngine(m => m.Provider = "nope");

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal("Messaging.ProviderUnknown", ex.ErrorCode);
        }

        [Fact]
        public async Task Send_ReturnsReceiptAndEnqueuesToProvider()
        {
            using var engine = new TestEngine();

            var receipt = await engine.QueueService.ExecuteAsync("orders", new JObject
            {
                ["operation"] = "send",
                ["body"] = new JObject { ["orderId"] = "AQ-7", ["status"] = "received" },
            }, default);

            Assert.Equal("send", receipt["operation"]?.ToString());
            Assert.Equal("orders", receipt["queue"]?.ToString());
            Assert.Equal("fake", receipt["provider"]?.ToString());
            Assert.False(string.IsNullOrWhiteSpace(receipt["messageId"]?.ToString()));

            var sent = Assert.Single(engine.FakeQueue.Sent);
            Assert.Equal("application/json", sent.ContentType);
            var body = JObject.Parse(Encoding.UTF8.GetString(sent.Body));
            Assert.Equal("AQ-7", body["orderId"]?.ToString());
        }

        [Fact]
        public async Task Send_PreservesExplicitMessageIdAndProperties()
        {
            using var engine = new TestEngine();

            await engine.QueueService.ExecuteAsync("orders", new JObject
            {
                ["operation"] = "send",
                ["messageId"] = "m-9",
                ["body"] = new JObject { ["orderId"] = "AQ-8" },
                ["properties"] = new JObject { ["source"] = "erp", ["priority"] = "5" },
            }, default);

            var sent = Assert.Single(engine.FakeQueue.Sent);
            Assert.Equal("m-9", sent.MessageId);
            Assert.Equal("erp", sent.Properties["source"]);
            Assert.Equal("5", sent.Properties["priority"]);
        }

        [Fact]
        public async Task Send_WithoutExplicitBody_StripsControlFields()
        {
            using var engine = new TestEngine();

            await engine.QueueService.ExecuteAsync("orders", new JObject
            {
                ["operation"] = "send",
                ["queue"] = "orders",
                ["waitSeconds"] = 5,
                ["orderId"] = "AQ-9",
            }, default);

            var sent = Assert.Single(engine.FakeQueue.Sent);
            var body = JObject.Parse(Encoding.UTF8.GetString(sent.Body));
            Assert.Equal("AQ-9", body["orderId"]?.ToString());
            Assert.DoesNotContain("operation", body.Properties().Select(p => p.Name));
            Assert.DoesNotContain("queue", body.Properties().Select(p => p.Name));
            Assert.DoesNotContain("waitSeconds", body.Properties().Select(p => p.Name));
        }

        [Fact]
        public async Task Send_TextBody_DefaultsToTextPlain()
        {
            using var engine = new TestEngine();

            await engine.QueueService.ExecuteAsync("orders", new JObject
            {
                ["operation"] = "send",
                ["body"] = "restock needed",
            }, default);

            var sent = Assert.Single(engine.FakeQueue.Sent);
            Assert.Equal("text/plain", sent.ContentType);
            Assert.Equal("restock needed", Encoding.UTF8.GetString(sent.Body));
        }

        [Fact]
        public async Task QueueResource_RoutesThroughCompositeInvoker()
        {
            using var engine = new TestEngine();
            engine.FakeQueue.Preload("orders", new JObject { ["orderId"] = "AQ-10" }, messageId: "msg-10");

            var received = await engine.Invoker.InvokeAsync("queue://orders", ReceiveOp(), default);
            Assert.Equal("AQ-10", received["body"]?["orderId"]?.ToString());

            var sent = await engine.Invoker.InvokeAsync("queue://orders", new JObject
            {
                ["operation"] = "send",
                ["body"] = new JObject { ["orderId"] = "AQ-11" },
            }, default);
            Assert.Equal("send", sent["operation"]?.ToString());
        }

        [Fact]
        public async Task EnsureQueue_IsDeclaredOncePerQueue()
        {
            using var engine = new TestEngine();

            // Two receives against the same (empty) queue: the declare must be cached after the first success.
            await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));
            await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("orders", ReceiveOp(), default));

            Assert.Equal(1, engine.FakeQueue.EnsureCalls);
        }

        [Fact]
        public async Task MissingQueueName_ThrowsQueueRequired()
        {
            using var engine = new TestEngine();

            var ex = await Assert.ThrowsAsync<StepEngineException>(
                () => engine.QueueService.ExecuteAsync("", ReceiveOp(), default));
            Assert.Equal("Messaging.QueueRequired", ex.ErrorCode);
        }
    }

    /// <summary>%VAR% / ${VAR} expansion used for broker credentials and datasource paths.</summary>
    public class EnvExpansionTests : IDisposable
    {
        private const string VarName = "SF_TEST_ENV_VAR";

        public EnvExpansionTests() => Environment.SetEnvironmentVariable(VarName, "abc123");
        public void Dispose() => Environment.SetEnvironmentVariable(VarName, null);

        [Fact]
        public void PercentSyntax_ExpandsOccurrences()
        {
            var result = EnvExpansion.Expand($"user=%{VarName}%;pass=%{VarName}%");
            Assert.Equal("user=abc123;pass=abc123", result);
        }

        [Fact]
        public void DollarBraceSyntax_Expands()
        {
            Assert.Equal("abc123", EnvExpansion.Expand($"$%{{{VarName}}}".Replace("$%", "$")));
        }

        [Fact]
        public void UnsetVariable_ExpandsToEmpty()
        {
            Assert.Equal("user=;ok", EnvExpansion.Expand("user=%SF_DEFINITELY_UNSET%;ok"));
        }

        [Fact]
        public void MixedText_WithoutPlaceholders_IsPreserved()
        {
            Assert.Equal("amqp://localhost:5672", EnvExpansion.Expand("amqp://localhost:5672"));
        }
    }
}
