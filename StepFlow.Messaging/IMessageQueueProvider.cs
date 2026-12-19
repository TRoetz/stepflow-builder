using System.Threading;
using System.Threading.Tasks;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>A queue broker backend for the queue:// resource scheme. One implementation per broker family; <see cref="QueueMessageService"/> picks one by <see cref="Name"/>.</summary>
    public interface IMessageQueueProvider
    {
        /// <summary>Stable lowercase identifier used in config and result envelopes: "rabbitmq" or "servicebus".</summary>
        string Name { get; }

        /// <summary>Ensures the queue exists. RabbitMQ: passive check, then durable quorum declare when absent (existing queues are never redeclared). Service Bus: no-op — entities are provisioned out-of-band.</summary>
        Task EnsureQueueAsync(string queue, CancellationToken ct);

        /// <summary>Pulls one UNACKED message, polling until <paramref name="waitSeconds"/> elapses. Returns null when the queue is still empty.</summary>
        Task<ReceivedQueueMessage?> ReceiveAsync(string queue, int waitSeconds, CancellationToken ct);

        /// <summary>Permanently removes a received message (RabbitMQ basicAck / Service Bus CompleteMessage).</summary>
        Task AckAsync(ReceivedQueueMessage message, CancellationToken ct);

        /// <summary>Rejects a received message without requeue — dead-lettered when the broker has a DLQ configured, otherwise dropped (RabbitMQ basicNack requeue=false / Service Bus DeadLetterMessage).</summary>
        Task DiscardAsync(ReceivedQueueMessage message, CancellationToken ct);

        /// <summary>Enqueues a message; returns the effective message id (broker-assigned or the supplied one).</summary>
        Task<string?> SendAsync(string queue, QueueMessage message, CancellationToken ct);
    }
}
