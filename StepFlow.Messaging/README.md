# StepFlow.Messaging

Broker-agnostic queue messaging for StepFlow flows — the `queue://` resource scheme. Receive-and-ack or send from a Task state against **RabbitMQ** (durable quorum queues, manual acks) or **Azure Service Bus** (PeekLock → complete/dead-letter), with windowed duplicate detection and at-least-once delivery semantics.

A flow pulls work off a queue and processes it with the rest of the state machine, or publishes results for downstream consumers:

```json
{
  "StartAt": "GetOrder",
  "States": {
    "GetOrder": {
      "Type": "Task",
      "Resource": "queue://orders",
      "Parameters": { "operation": "receive", "waitSeconds": 30 },
      "ResultPath": "$.order",
      "Next": "Process"
    },
    "Process": {
      "Type": "Task",
      "Resource": "queue://orders-processed",
      "Parameters": { "operation": "send", "body": { "orderId.$": "$.order.body.id", "status": "done" } },
      "End": true
    }
  }
}
```

## Package

| | |
|---|---|
| **Id** | `StepFlow.Messaging` |
| **Version** | 1.0.0 |
| **Target framework** | net10.0 |

## Dependencies

Project references (in this repo):

- `StepFlow.Metadata` — shared infra types

NuGet:

| Package | Used for |
|---|---|
| `RabbitMQ.Client` 7.3.1 | AMQP 0-9-1 client (async `IChannel`; quorum declares, manual acks) |
| `Azure.Messaging.ServiceBus` 7.21.0 | Service Bus receive/send clients |
| `Microsoft.Extensions.Options` / `Logging.Abstractions` 10.0.10 | config binding + logging |

## What's inside

| Area | Types |
|---|---|
| **Orchestration** | `QueueMessageService` — resolves the broker per queue, runs `receive`/`send`, enforces duplicate detection, translates broker failures into stable `Messaging.*` error codes |
| **Providers** | `IMessageQueueProvider` + `RabbitMqQueueProvider` (shared channel under a lock, transport-failure retry, passive-check-then-quorum-declare) and `AzureServiceBusQueueProvider` (long-poll PeekLock, sender cache) |
| **Models** | `QueueMessage` / `ReceivedQueueMessage` (provider-neutral message + delivery handle), `MessagingOptions` (`Messaging:` appsettings section: broker connections, per-queue overrides, quorum policy) |
| **Duplicate detection** | `QueueDeduplicationStore` — processed-key window (messageId, else SHA-256 of the body), in-memory with optional JSON-file persistence (`flow-state/queue-dedup.json`) |

## Delivery semantics

- **At-least-once receive**: messages are pulled unacked and acknowledged only after the flow processed and dedup-marked them. A crash between processing and ack redelivers into dedup, never into double processing.
- **Duplicate detection**: within `Messaging:DuplicateDetection:WindowSeconds`, a message whose key (producer `messageId`, else body hash) was already processed errors `Messaging.DuplicateMessage`, or — with `OnDuplicate: "skip"` — is consumed and returns `{ duplicate: true, skipped: true }`.
- **Quorum queues**: queues the engine creates are declared durable + `x-queue-type=quorum` and messages are persistent. Existing queues are never redeclared (passive check first), so classic/pre-created queues keep working.
- **Poison messages**: a body that doesn't match its content type is rejected without requeue (dead-lettered when a DLX/DLQ is configured) and raises `Messaging.MessageParseFailed`.

## Usage

```xml
<PackageReference Include="StepFlow.Messaging" Version="1.0.0" />
```

```csharp
using StepFunctionsApp.StepFunctions; // original namespace kept for compatibility

services.Configure<MessagingOptions>(config.GetSection(MessagingOptions.SectionName));
services.AddSingleton<QueueDeduplicationStore>(sp =>
{
    var store = new QueueDeduplicationStore(sp.GetRequiredService<ILogger<QueueDeduplicationStore>>());
    store.Initialize(config["Messaging:DuplicateDetection:StorePath"] ?? QueueDeduplicationStore.DefaultPath);
    return store;
});
services.AddSingleton<RabbitMqQueueProvider>();
services.AddSingleton<IMessageQueueProvider>(sp => sp.GetRequiredService<RabbitMqQueueProvider>());
services.AddSingleton<AzureServiceBusQueueProvider>();                       // optional
services.AddSingleton<IMessageQueueProvider>(sp => sp.GetRequiredService<AzureServiceBusQueueProvider>());
services.AddSingleton<QueueMessageService>();
```

Then route `queue://` Task states through whatever `IResourceInvoker` the host uses (StepFlow.Asl's `CompositeResourceInvoker` does).

### Configuration (`appsettings.json`)

```json
{
  "Messaging": {
    "Provider": "rabbitmq",
    "DefaultWaitSeconds": 0,
    "RabbitMq": {
      "HostName": "192.168.10.31",
      "Port": 5672,
      "UserName": "stepflow",
      "Password": "%RABBITMQ_PASSWORD%",
      "VirtualHost": "/",
      "UseTls": false,
      "UseQuorumQueues": true
    },
    "ServiceBus": { "ConnectionString": "" },
    "DuplicateDetection": { "Enabled": true, "WindowSeconds": 3600, "OnDuplicate": "error" },
    "Queues": {
      "orders": { "Provider": "rabbitmq", "WaitSeconds": 30, "UseQuorumQueues": true }
    }
  }
}
```

Broker credentials support `%ENV%` / `${ENV}` expansion, so secrets stay out of appsettings. Service Bus entities are provisioned out-of-band (portal / az CLI / Terraform) — the provider never declares them.

## Error codes

| Code | Cause |
|---|---|
| `Messaging.NoMessage` | Queue still empty after `waitSeconds` — Catch it to poll on a schedule |
| `Messaging.QueueNotFound` | Queue missing on the broker (receive-only queue never created) |
| `Messaging.QueueDeclareFailed` | Declare/check refused (e.g. 406 incompatible arguments on an existing queue) |
| `Messaging.MessageParseFailed` | Body doesn't match its content type — consumed without requeue |
| `Messaging.DuplicateMessage` | Key already processed within the window (see `OnDuplicate`) |
| `Messaging.ProviderUnknown` | Configured provider not registered in DI |
| `Messaging.SendFailed` / `ReceiveFailed` / `AckFailed` / `DiscardFailed` | Broker operation failed |
