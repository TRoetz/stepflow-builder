using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// RabbitMQ backend for queue:// — BasicGetAsync/BasicPublishAsync on one shared channel (IChannel is
    /// not thread-safe; <see cref="_channelLock"/> serializes operations and recreates the channel when the
    /// broker closes it). Queues the engine creates are durable quorum queues; existing queues pass a passive
    /// check first and are never redeclared, so classic/pre-created queues keep working.
    /// Delivery is at-least-once: messages are acked only after the service processed and dedup-marked them.
    /// Sent messages are persistent so quorum replicas survive broker restarts.
    /// </summary>
    public class RabbitMqQueueProvider : IMessageQueueProvider, IDisposable
    {
        public const string ProviderName = "rabbitmq";

        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

        private readonly MessagingOptions _messaging;
        private readonly RabbitMqOptions _options;
        private readonly ILogger<RabbitMqQueueProvider> _logger;
        private readonly SemaphoreSlim _channelLock = new(1, 1);
        private IConnection? _connection;
        private IChannel? _channel;
        private bool _disposed;

        public RabbitMqQueueProvider(IOptions<MessagingOptions> options, ILogger<RabbitMqQueueProvider> logger)
        {
            _messaging = options.Value;
            _options = options.Value.RabbitMq;
            _logger = logger;
        }

        public string Name => ProviderName;

        public async Task EnsureQueueAsync(string queue, CancellationToken ct)
        {
            // Passive check first: an existing queue (any type) must never be redeclared with
            // mismatched arguments — RabbitMQ would close the channel with 406 PRECONDITION_FAILED.
            try
            {
                await ChannelOpAsync("queue.declare passive", ch => ch.QueueDeclarePassiveAsync(queue, ct), ct);
                return; // exists — keep whatever type/arguments it has
            }
            catch (Exception ex) when (ServerReplyCode(ex) == 404)
            {
                // Absent — the 404 closed the check channel; the declare below runs on a fresh one.
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.QueueDeclareFailed",
                    $"Could not check queue '{queue}' on RabbitMQ {_options.HostName}:{_options.Port}{_options.VirtualHost}: {ex.Message}");
            }

            try
            {
                await ChannelOpAsync("queue.declare", ch => ch.QueueDeclareAsync(
                    queue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: UseQuorum(queue) ? new Dictionary<string, object?> { ["x-queue-type"] = "quorum" } : null,
                    passive: false,
                    noWait: false,
                    ct), ct);
            }
            catch (Exception ex) when (ServerReplyCode(ex) == 406)
            {
                throw new StepEngineException("Messaging.QueueDeclareFailed",
                    $"Queue '{queue}' exists with incompatible arguments (e.g. a different queue type) — RabbitMQ refuses redeclaration; delete or recreate the queue manually");
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.QueueDeclareFailed",
                    $"Could not declare queue '{queue}' on RabbitMQ: {ex.Message}");
            }

            _logger.LogInformation("Declared queue {Queue} on RabbitMQ {Host}{Vhost} ({Type})",
                queue, _options.HostName, _options.VirtualHost, UseQuorum(queue) ? "quorum" : "classic");
        }

        public async Task<ReceivedQueueMessage?> ReceiveAsync(string queue, int waitSeconds, CancellationToken ct)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, waitSeconds));
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                BasicGetResult? get;
                try
                {
                    get = await ChannelOpAsync("basic.get", ch => ch.BasicGetAsync(queue, autoAck: false, ct), ct);
                }
                catch (Exception ex) when (ServerReplyCode(ex) == 404)
                {
                    throw new StepEngineException("Messaging.QueueNotFound",
                        $"Queue '{queue}' does not exist on RabbitMQ {_options.HostName}:{_options.Port}{_options.VirtualHost} — queues are auto-declared when a send step runs; create receive-only queues out-of-band or add a send step first");
                }
                catch (Exception ex)
                {
                    throw new StepEngineException("Messaging.ReceiveFailed",
                        $"RabbitMQ receive on '{queue}' failed: {ex.Message}");
                }

                if (get != null)
                {
                    var headers = get.BasicProperties?.Headers;
                    return new ReceivedQueueMessage
                    {
                        Queue = queue,
                        MessageId = get.BasicProperties?.MessageId,
                        Body = get.Body.ToArray(),
                        ContentType = get.BasicProperties?.ContentType ?? "application/json",
                        Properties = headers == null
                            ? new Dictionary<string, string>()
                            : headers.Where(h => h.Value != null).ToDictionary(h => h.Key, h => h.Value!.ToString()!),
                        DeliveryHandle = get.DeliveryTag,
                    };
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;
                await Task.Delay(remaining < PollInterval ? remaining : PollInterval, ct);
            }
        }

        public async Task AckAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            try
            {
                await ChannelOpAsync("basic.ack", async ch => { await ch.BasicAckAsync((ulong)message.DeliveryHandle!, multiple: false, ct); return 0; }, ct);
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.AckFailed", $"RabbitMQ ack failed (delivery tag {message.DeliveryHandle}): {ex.Message}");
            }
        }

        public async Task DiscardAsync(ReceivedQueueMessage message, CancellationToken ct)
        {
            try
            {
                await ChannelOpAsync("basic.nack", async ch => { await ch.BasicNackAsync((ulong)message.DeliveryHandle!, multiple: false, requeue: false, ct); return 0; }, ct);
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.DiscardFailed", $"RabbitMQ nack failed (delivery tag {message.DeliveryHandle}): {ex.Message}");
            }
        }

        public async Task<string?> SendAsync(string queue, QueueMessage message, CancellationToken ct)
        {
            try
            {
                await ChannelOpAsync("basic.publish", async ch =>
                {
                    var props = new BasicProperties
                    {
                        MessageId = message.MessageId,
                        ContentType = message.ContentType,
                        Persistent = true, // durable: quorum replicas must survive a broker restart
                    };
                    if (message.Properties.Count > 0)
                        props.Headers = message.Properties.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
                    await ch.BasicPublishAsync(exchange: "", routingKey: queue, mandatory: false, basicProperties: props, body: message.Body, cancellationToken: ct);
                    return 0;
                }, ct);
            }
            catch (Exception ex) when (ServerReplyCode(ex) == 404)
            {
                throw new StepEngineException("Messaging.QueueNotFound", $"Queue '{queue}' does not exist on RabbitMQ — it disappeared between declare and publish");
            }
            catch (Exception ex)
            {
                throw new StepEngineException("Messaging.SendFailed", $"RabbitMQ publish to '{queue}' failed: {ex.Message}");
            }
            return message.MessageId;
        }

        private bool UseQuorum(string queue) =>
            _messaging.Queues.TryGetValue(queue, out var endpoint) && endpoint.UseQuorumQueues != null
                ? endpoint.UseQuorumQueues.Value
                : _options.UseQuorumQueues;

        /// <summary>Runs a channel operation under the serialization lock, retrying once on a fresh channel/connection when the broker killed the transport.</summary>
        private async Task<T> ChannelOpAsync<T>(string opName, Func<IChannel, Task<T>> op, CancellationToken ct)
        {
            await _channelLock.WaitAsync(ct);
            try
            {
                try
                {
                    return await op(await EnsureChannelLockedAsync(ct));
                }
                catch (Exception ex) when (ServerReplyCode(ex) is 404 or 406)
                {
                    // Server-side failure (404/406/...): the channel is closed — drop it so the next op gets a
                    // fresh one, and don't spend the transport retry on it.
                    DisposeChannelLocked();
                    throw;
                }
                catch (Exception ex) when (IsTransportFailure(ex))
                {
                    DisposeChannelLocked();
                    return await op(await EnsureChannelLockedAsync(ct));
                }
            }
            finally
            {
                _channelLock.Release();
            }
        }

        private static bool IsTransportFailure(Exception ex) =>
            ex is AlreadyClosedException or OperationInterruptedException or BrokerUnreachableException or ConnectFailureException
               or IOException or SocketException or ObjectDisposedException;

        /// <summary>Broker reply code (404 absent, 406 precondition) when the client reported a server-side
        /// channel failure; null for transport-level failures. 7.x closes the channel on protocol errors and
        /// surfaces them as OperationInterruptedException, so both carriers are checked.</summary>
        private static ushort? ServerReplyCode(Exception ex) => ex switch
        {
            OperationInterruptedException oie => oie.ShutdownReason?.ReplyCode,
            ProtocolException pe => pe.ReplyCode,
            _ => null,
        };

        private async Task<IChannel> EnsureChannelLockedAsync(CancellationToken ct)
        {
            if (_channel is { IsOpen: true }) return _channel;
            DisposeChannelLocked();
            if (_connection is not { IsOpen: true })
            {
                if (_connection != null)
                {
                    try { await _connection.DisposeAsync(); } catch { /* reconnecting anyway */ }
                }
                _connection = null;

                var factory = new ConnectionFactory
                {
                    HostName = _options.HostName,
                    Port = _options.Port,
                    UserName = _options.UserName,
                    Password = EnvExpansion.Expand(_options.Password),
                    VirtualHost = _options.VirtualHost,
                    AutomaticRecoveryEnabled = true,
                    ClientProvidedName = "stepflow",
                };
                if (_options.UseTls)
                {
                    factory.Ssl.Enabled = true;
                    factory.Ssl.ServerName = _options.HostName;
                }

                _connection = await factory.CreateConnectionAsync(ct);
                _logger.LogInformation("Connected to RabbitMQ {Host}:{Port}{Vhost}", _options.HostName, _options.Port, _options.VirtualHost);
            }
            _channel = await _connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: false,
                    publisherConfirmationTrackingEnabled: false,
                    outstandingPublisherConfirmationsRateLimiter: null,
                    consumerDispatchConcurrency: null),
                ct);
            return _channel;
        }

        private void DisposeChannelLocked()
        {
            try { _channel?.Dispose(); } catch { /* channel already dead */ }
            _channel = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _channelLock.Wait();
            try
            {
                DisposeChannelLocked();
                try { _connection?.Dispose(); } catch { /* shutting down */ }
                _connection = null;
            }
            finally
            {
                _channelLock.Release();
                _channelLock.Dispose();
            }
        }
    }
}
