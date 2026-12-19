using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// queue:// orchestrator. Resolves the broker for a queue (per-queue override → Messaging:Provider),
    /// then runs the requested operation:
    ///   receive — ensure queue → pull unacked → duplicate check → parse body → dedup-mark → ack → envelope;
    ///   send    — ensure queue → build message (body/messageId/contentType/properties) → publish → envelope.
    /// Broker failures are translated into stable Messaging.* engine error codes so Retry/Catch clauses can act on them.
    /// </summary>
    public class QueueMessageService
    {
        /// <summary>Input fields that configure the operation itself and never become part of a simple-mode send body.</summary>
        private static readonly HashSet<string> ControlFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "operation", "queue", "body", "messageId", "contentType", "properties", "waitSeconds",
        };

        private readonly IReadOnlyDictionary<string, IMessageQueueProvider> _providers;
        private readonly MessagingOptions _options;
        private readonly QueueDeduplicationStore _dedup;
        private readonly ILogger<QueueMessageService> _logger;
        private readonly ConcurrentDictionary<string, byte> _ensuredQueues = new();

        public QueueMessageService(
            IEnumerable<IMessageQueueProvider> providers,
            IOptions<MessagingOptions> options,
            QueueDeduplicationStore dedup,
            ILogger<QueueMessageService> logger)
        {
            _providers = providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            _options = options.Value;
            _dedup = dedup;
            _logger = logger;
        }

        /// <summary>Runs a queue operation. <paramref name="input"/> carries the operation fields (see <see cref="ControlFields"/>); a null/non-object input means a plain receive.</summary>
        public async Task<JToken> ExecuteAsync(string queueName, JToken? input, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(queueName))
                throw new StepEngineException("Messaging.QueueRequired", "queue:// requires a queue name — e.g. resource \"queue://orders\"");

            var queue = queueName.Trim();
            var obj = input as JObject ?? new JObject();
            var operation = (obj["operation"]?.ToString() ?? "receive").Trim().ToLowerInvariant();

            return operation switch
            {
                "receive" or "get" or "pull" => await ReceiveAsync(queue, obj, ct),
                "send" or "publish" or "put" => await SendAsync(queue, obj, ct),
                _ => throw new StepEngineException("Messaging.UnknownOperation",
                    $"Unknown queue operation '{operation}' — expected 'receive' or 'send' (resource queue://<queueName>)"),
            };
        }

        private async Task<JToken> ReceiveAsync(string queue, JObject input, CancellationToken ct)
        {
            var provider = ResolveProvider(queue);
            await EnsureQueueAsync(provider, queue, ct);

            var waitSeconds = ResolveWaitSeconds(queue, input);
            ReceivedQueueMessage? received;
            try
            {
                received = await provider.ReceiveAsync(queue, waitSeconds, ct);
            }
            catch (StepEngineException) { throw; }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.ReceiveFailed", $"Receive from queue '{queue}' failed: {ex.Message}");
            }

            if (received == null)
                throw new StepEngineException("Messaging.NoMessage",
                    $"Queue '{queue}' was still empty after {waitSeconds}s — raise 'waitSeconds' (Parameters) to block until a message arrives, or Catch this error to poll on a schedule");

            // Duplicate detection key: messageId when the producer set one, else SHA-256 of the body.
            var dedupKey = BuildDedupKey(provider.Name, queue, received);
            if (_options.DuplicateDetection.Enabled && _dedup.IsDuplicate(dedupKey))
            {
                await provider.AckAsync(received, ct); // consume the duplicate so redeliveries can't loop
                _logger.LogWarning("Duplicate message {MessageId} on queue {Queue} rejected (OnDuplicate={Action})",
                    received.MessageId ?? "<content-hash>", queue, _options.DuplicateDetection.OnDuplicate);

                if (_options.DuplicateDetection.OnDuplicate == DuplicateAction.Error)
                    throw new StepEngineException("Messaging.DuplicateMessage",
                        $"Duplicate message on queue '{queue}' (messageId '{received.MessageId ?? "<content-hash>"}') within the {_options.DuplicateDetection.WindowSeconds}s window — set Messaging:DuplicateDetection:OnDuplicate to 'skip' to consume-and-continue, or make producer message ids unique");

                return DuplicateEnvelope(provider.Name, queue, received);
            }

            JToken body;
            try
            {
                body = ParseBody(received, queue);
            }
            catch (StepEngineException)
            {
                // Poison message: reject without requeue so the broker doesn't redeliver it into an infinite
                // loop (dead-lettered when a DLX/DLQ is configured).
                await provider.DiscardAsync(received, ct);
                throw;
            }

            var envelope = new JObject
            {
                ["provider"] = provider.Name,
                ["queue"] = queue,
                ["messageId"] = received.MessageId,
                ["contentType"] = received.ContentType,
                ["properties"] = PropertiesToken(received.Properties),
                ["receivedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["body"] = body,
            };

            if (_options.DuplicateDetection.Enabled)
                _dedup.Mark(dedupKey, TimeSpan.FromSeconds(_options.DuplicateDetection.WindowSeconds));
            await provider.AckAsync(received, ct); // mark-then-ack: a crash between the two redelivers into dedup, never into double processing
            return envelope;
        }

        private async Task<JToken> SendAsync(string queue, JObject input, CancellationToken ct)
        {
            var provider = ResolveProvider(queue);
            // Publishing to a queue that doesn't exist is silently dropped by RabbitMQ's default exchange —
            // always declare (quorum when configured) before the first send.
            await EnsureQueueAsync(provider, queue, ct);

            var bodyProp = input["body"];
            JToken bodyToken = bodyProp != null && bodyProp.Type != JTokenType.Null ? bodyProp : StripControlFields(input);
            var isText = bodyToken.Type == JTokenType.String;
            var contentType = NullSafeString(input["contentType"]) ?? (isText ? "text/plain" : "application/json");
            var bytes = isText && contentType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)
                ? Encoding.UTF8.GetBytes(bodyToken.ToString())
                : Encoding.UTF8.GetBytes(bodyToken.ToString(Formatting.None));

            var messageId = NullSafeString(input["messageId"]);
            var message = new QueueMessage
            {
                MessageId = string.IsNullOrWhiteSpace(messageId) ? Guid.NewGuid().ToString() : messageId!,
                Body = bytes,
                ContentType = contentType,
                Properties = input["properties"] as JObject is JObject props
                    ? props.Properties().ToDictionary(p => p.Name, p => p.Value?.ToString() ?? "")
                    : new Dictionary<string, string>(),
            };

            var sentId = await provider.SendAsync(queue, message, ct);
            _logger.LogInformation("Sent message {MessageId} to queue {Queue} via {Provider}", message.MessageId, queue, provider.Name);

            return new JObject
            {
                ["provider"] = provider.Name,
                ["queue"] = queue,
                ["operation"] = "send",
                ["messageId"] = sentId ?? message.MessageId,
                ["contentType"] = contentType,
                ["sentAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            };
        }

        private IMessageQueueProvider ResolveProvider(string queue)
        {
            var name = (_options.Queues.TryGetValue(queue, out var endpoint) ? endpoint?.Provider : null) ?? _options.Provider;
            if (string.IsNullOrWhiteSpace(name) || !_providers.TryGetValue(name, out var provider))
                throw new StepEngineException("Messaging.ProviderUnknown",
                    $"Messaging provider '{name}' is not available — expected 'rabbitmq' or 'servicebus' (Messaging:Provider, or per-queue Messaging:Queues:{queue}:Provider)");
            return provider;
        }

        private async Task EnsureQueueAsync(IMessageQueueProvider provider, string queue, CancellationToken ct)
        {
            var key = provider.Name + ":" + queue;
            if (_ensuredQueues.ContainsKey(key)) return;
            await provider.EnsureQueueAsync(queue, ct);
            _ensuredQueues[key] = 0; // cache on success only — a failed declare retries on the next step
        }

        private int ResolveWaitSeconds(string queue, JObject input)
        {
            var raw = input["waitSeconds"]?.Value<int?>()
                ?? (_options.Queues.TryGetValue(queue, out var endpoint) ? endpoint?.WaitSeconds : null)
                ?? _options.DefaultWaitSeconds;
            return Math.Clamp(raw, 0, 3600);
        }

        private static string BuildDedupKey(string provider, string queue, ReceivedQueueMessage message)
        {
            var id = !string.IsNullOrWhiteSpace(message.MessageId)
                ? message.MessageId!
                : "sha256:" + Convert.ToHexString(SHA256.HashData(message.Body)).ToLowerInvariant();
            return $"{provider}:{queue}:{id}";
        }

        private static JToken ParseBody(ReceivedQueueMessage message, string queue)
        {
            var text = Encoding.UTF8.GetString(message.Body);
            if (message.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                try { return JToken.Parse(text); }
                catch (JsonException ex)
                {
                    throw new StepEngineException("Messaging.MessageParseFailed",
                        $"Message on queue '{queue}' is not valid JSON ({ex.Message}) — consumed and rejected without requeue; configure a dead-letter queue to retain poison messages");
                }
            }
            return new JValue(text); // non-JSON content types pass through as text
        }

        private static JObject StripControlFields(JObject input)
        {
            var copy = new JObject();
            foreach (var prop in input.Properties())
            {
                if (!ControlFields.Contains(prop.Name)) copy[prop.Name] = prop.Value;
            }
            return copy;
        }

        private static string? NullSafeString(JToken? token) =>
            token == null || token.Type == JTokenType.Null ? null : token.ToString();

        private static JObject DuplicateEnvelope(string provider, string queue, ReceivedQueueMessage message) => new()
        {
            ["provider"] = provider,
            ["queue"] = queue,
            ["messageId"] = message.MessageId,
            ["duplicate"] = true,
            ["skipped"] = true,
            ["receivedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
        };

        private static JToken PropertiesToken(IDictionary<string, string> properties)
        {
            var obj = new JObject();
            foreach (var kv in properties) obj[kv.Key] = kv.Value;
            return obj;
        }
    }
}
