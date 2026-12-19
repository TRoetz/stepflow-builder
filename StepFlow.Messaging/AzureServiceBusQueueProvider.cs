using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// Azure Service Bus backend for queue://. PeekLock receive → CompleteMessage (ack) / DeadLetterMessage
    /// (reject) gives the same at-least-once + dedup semantics as the RabbitMQ provider (an unacked message is
    /// redelivered when its lock expires). Queues/entities live in the namespace and are provisioned
    /// out-of-band (portal / az CLI / Terraform) — <see cref="EnsureQueueAsync"/> is a no-op.
    /// </summary>
    public class AzureServiceBusQueueProvider : IMessageQueueProvider, IAsyncDisposable
    {
        public const string ProviderName = "servicebus";

        /// <summary>Service Bus long-polls; a zero/negative wait still does one near-immediate check.</summary>
        private static readonly TimeSpan ImmediateWait = TimeSpan.FromMilliseconds(250);

        private readonly ServiceBusOptions _options;
        private readonly ILogger<AzureServiceBusQueueProvider> _logger;
        private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ServiceBusReceiver> _receivers = new(StringComparer.OrdinalIgnoreCase);
        private ServiceBusClient? _client;

        public AzureServiceBusQueueProvider(IOptions<MessagingOptions> options, ILogger<AzureServiceBusQueueProvider> logger)
        {
            _options = options.Value.ServiceBus;
            _logger = logger;
        }

        public string Name => ProviderName;

        public Task EnsureQueueAsync(string queue, CancellationToken ct) => Task.CompletedTask;

        public async Task<ReceivedQueueMessage?> ReceiveAsync(string queue, int waitSeconds, CancellationToken ct)
        {
            try
            {
                var receiver = GetReceiver(queue);
                var wait = waitSeconds <= 0 ? ImmediateWait : TimeSpan.FromSeconds(Math.Min(waitSeconds, 300));
                var received = await receiver.ReceiveMessageAsync(wait, ct);
                if (received == null) return null;

                var appProperties = received.ApplicationProperties;
                return new ReceivedQueueMessage
                {
                    Queue = queue,
                    MessageId = received.MessageId,
                    Body = received.Body.ToArray(),
                    ContentType = received.ContentType ?? "application/json",
                    Properties = appProperties == null
                        ? new Dictionary<string, string>()
                        : appProperties.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? ""),
                    // The leased message stays alive for Complete/DeadLetter; if the process dies first, the
                    // broker's lock expiry redelivers it (no leak beyond one lock window).
                    DeliveryHandle = received,
                };
            }
            catch (ServiceBusException ex) when (ex.Reason is ServiceBusFailureReason.MessagingEntityNotFound or ServiceBusFailureReason.MessagingEntityDisabled)
            {
                throw new StepEngineException("Messaging.QueueNotFound",
                    $"Service Bus queue '{queue}' was not found (or is disabled) — provision it out-of-band: az servicebus queue create --namespace <ns> --name {queue}");
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.ReceiveFailed", $"Service Bus receive on '{queue}' failed: {ex.Message}");
            }
        }

        public async Task AckAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            if (message.DeliveryHandle is not ServiceBusReceivedMessage received) return;
            try
            {
                var receiver = GetReceiver(message.Queue!);
                await receiver.CompleteMessageAsync(received, ct);
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.AckFailed", $"Service Bus complete failed for message '{message.MessageId}': {ex.Message}");
            }
        }

        public async Task DiscardAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            if (message.DeliveryHandle is not ServiceBusReceivedMessage received) return;
            try
            {
                // Dead-letter rather than drop: rejected messages stay inspectable in the queue's $DeadLetter sub-queue.
                var receiver = GetReceiver(message.Queue!);
                await receiver.DeadLetterMessageAsync(received, "StepFlow.Rejected",
                    $"Rejected without requeue (message '{message.MessageId}')", ct);
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.DiscardFailed", $"Service Bus dead-letter failed for message '{message.MessageId}': {ex.Message}");
            }
        }

        public async Task<string?> SendAsync(string queue, QueueMessage message, CancellationToken ct)
        {
            try
            {
                var sender = _senders.GetOrAdd(queue, _ => Client().CreateSender(queue));
                var sbMessage = new ServiceBusMessage(BinaryData.FromBytes(message.Body))
                {
                    MessageId = message.MessageId,
                    ContentType = message.ContentType,
                };
                foreach (var kv in message.Properties) sbMessage.ApplicationProperties[kv.Key] = kv.Value;
                await sender.SendMessageAsync(sbMessage, ct);
                return sbMessage.MessageId;
            }
            catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
            {
                throw new StepEngineException("Messaging.QueueNotFound",
                    $"Service Bus queue '{queue}' was not found — provision it out-of-band: az servicebus queue create --namespace <ns> --name {queue}");
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.SendFailed", $"Service Bus send to '{queue}' failed: {ex.Message}");
            }
        }

        private ServiceBusReceiver GetReceiver(string queue) =>
            _receivers.GetOrAdd(queue, _ => Client().CreateReceiver(queue, new ServiceBusReceiverOptions
            {
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
            }));

        private ServiceBusClient Client()
        {
            if (_client != null) return _client;
            var connectionString = EnvExpansion.Expand(_options.ConnectionString);
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new StepEngineException("Messaging.NoConnectionString",
                    "Azure Service Bus is selected but Messaging:ServiceBus:ConnectionString is empty — set it (env vars %NAME% / ${NAME} are expanded, so secrets can stay out of appsettings)");
            _client = new ServiceBusClient(connectionString);
            return _client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var receiver in _receivers.Values)
            {
                try { await receiver.DisposeAsync(); } catch { /* shutting down */ }
            }
            foreach (var sender in _senders.Values)
            {
                try { await sender.DisposeAsync(); } catch { /* shutting down */ }
            }
            if (_client != null)
            {
                try { await _client.DisposeAsync(); } catch { /* shutting down */ }
                _client = null;
            }
        }
    }
}
