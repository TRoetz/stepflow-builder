using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>Provider-neutral queue message. The body is raw bytes; <see cref="QueueMessageService"/> parses it (JSON vs text) based on <see cref="ContentType"/>.</summary>
    public class QueueMessage
    {
        public string? MessageId { get; set; }

        public byte[] Body { get; set; } = Array.Empty<byte>();

        /// <summary>"application/json" by default; the receive envelope's `body` is parsed as JSON for json content types and passed through as text otherwise.</summary>
        public string ContentType { get; set; } = "application/json";

        /// <summary>Broker metadata — RabbitMQ headers / Service Bus application properties, exposed as string → string.</summary>
        public IDictionary<string, string> Properties { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>A received message that has NOT been acknowledged yet. <see cref="DeliveryHandle"/> is provider-specific (RabbitMQ: delivery tag; Service Bus: the leased message) — hand it back to AckAsync/DiscardAsync.</summary>
    public class ReceivedQueueMessage : QueueMessage
    {
    /// <summary>Queue this message was received from (set by the provider; ack/discard route by it).</summary>
    public string? Queue { get; set; }

        public object? DeliveryHandle { get; set; }
    }

    /// <summary>%ENV% / ${ENV} expansion for config values (same syntax as sql:// datasource paths), so broker credentials can live in the environment.</summary>
    internal static class EnvExpansion
    {
        private static readonly Regex Pattern = new(@"%([A-Za-z_][A-Za-z0-9_]*)%|\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

        public static string Expand(string value) =>
            Pattern.Replace(value, m =>
            {
                var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                return Environment.GetEnvironmentVariable(name) ?? "";
            });
    }
}
