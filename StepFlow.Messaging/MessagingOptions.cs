using System;
using System.Collections.Generic;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>Binding for the appsettings.json "Messaging" section — broker connections, quorum-queue policy, duplicate detection and per-queue overrides.</summary>
    public class MessagingOptions
    {
        public const string SectionName = "Messaging";

        /// <summary>Default broker for queue:// resources: "rabbitmq" or "servicebus". Per-queue overrides live in <see cref="Queues"/>.</summary>
        public string Provider { get; set; } = "rabbitmq";

        /// <summary>Seconds a receive step waits for a message when neither the state (waitSeconds) nor the per-queue override sets one. 0 = single immediate check.</summary>
        public int DefaultWaitSeconds { get; set; } = 0;

        public RabbitMqOptions RabbitMq { get; set; } = new();

        public ServiceBusOptions ServiceBus { get; set; } = new();

        public DuplicateDetectionOptions DuplicateDetection { get; set; } = new();

        /// <summary>Per-queue overrides keyed by queue name. Lookup is case-insensitive, but the queue name itself keeps its case — RabbitMQ names are case-sensitive.</summary>
        public Dictionary<string, QueueEndpointOptions> Queues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Per-queue settings under Messaging:Queues (provider choice, receive wait, quorum policy).</summary>
    public class QueueEndpointOptions
    {
        /// <summary>Overrides <see cref="MessagingOptions.Provider"/> for this queue ("rabbitmq" or "servicebus").</summary>
        public string? Provider { get; set; }

        /// <summary>Overrides the receive wait (seconds) for this queue; clamped to 0–3600.</summary>
        public int? WaitSeconds { get; set; }

        /// <summary>RabbitMQ only: overrides Messaging:RabbitMq:UseQuorumQueues for this queue.</summary>
        public bool? UseQuorumQueues { get; set; }
    }

    /// <summary>RabbitMQ broker connection. Password supports %ENV% / ${ENV} expansion so secrets can stay out of appsettings.</summary>
    public class RabbitMqOptions
    {
        public string HostName { get; set; } = "localhost";
        public int Port { get; set; } = 5672;
        public string UserName { get; set; } = "guest";
        public string Password { get; set; } = "guest";
        public string VirtualHost { get; set; } = "/";
        public bool UseTls { get; set; } = false;

        /// <summary>Queues the engine creates are declared durable + quorum (x-queue-type=quorum). Existing queues are never redeclared (passive check first), so classic queues keep working.</summary>
        public bool UseQuorumQueues { get; set; } = true;
    }

    /// <summary>Azure Service Bus connection. Entities are provisioned out-of-band (portal / az CLI / Terraform).</summary>
    public class ServiceBusOptions
    {
        /// <summary>Namespace connection string. Supports %ENV% / ${ENV} expansion.</summary>
        public string ConnectionString { get; set; } = "";
    }

    /// <summary>Receive-side duplicate detection: redelivered or re-sent messages whose key (messageId, else SHA-256 of the body) was already processed within the window.</summary>
    public class DuplicateDetectionOptions
    {
        /// <summary>When false, every delivery is processed (no key store writes).</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>How long a processed-message key stays effective (seconds).</summary>
        public int WindowSeconds { get; set; } = 3600;

        /// <summary>JSON file the key store persists to (survives restarts). Null/empty = memory-only. The builder host defaults this to flow-state/queue-dedup.json.</summary>
        public string? StorePath { get; set; }

        /// <summary>"error" throws Messaging.DuplicateMessage (Catch-able); "skip" consumes the duplicate and returns an envelope with duplicate=true, skipped=true.</summary>
        public DuplicateAction OnDuplicate { get; set; } = DuplicateAction.Error;
    }

    public enum DuplicateAction
    {
        Error,
        Skip,
    }
}
