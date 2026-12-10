using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace StepFunctionsApp.Analyzer
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // OPENAI-COMPATIBLE CHAT CLIENT
    // Thin server-side client for the Analyzer agent's tool-calling loop. Mirrors the
    // relay rules of AiProxyController exactly (trailing /v1 stripping,
    // {base}/v1/chat/completions, Ollama /api/tags vs OpenAI /v1/models discovery,
    // "ai-proxy" named HttpClient, human-readable error wording) so both surfaces
    // behave identically against LM Studio / Ollama / llama.cpp endpoints.
    // ═══════════════════════════════════════════════════════════════════════════════

    public interface IOpenAiChatClient
    {
        /// <summary>POST one chat-completions payload; returns the parsed upstream body. Throws InvalidOperationException on network/HTTP failure.</summary>
        Task<JObject> ChatAsync(string baseUrl, JObject payload, CancellationToken ct);

        /// <summary>List model ids: Ollama /api/tags ({models:[{name}]}) or OpenAI-compatible /v1/models ({data:[{id}]}).</summary>
        Task<List<string>> ListModelsAsync(string provider, string baseUrl, CancellationToken ct);
    }

    public class OpenAiChatClient : IOpenAiChatClient
    {
        private const int UpstreamErrorDetailLimit = 300;

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<OpenAiChatClient> _logger;

        public OpenAiChatClient(IHttpClientFactory httpClientFactory, ILogger<OpenAiChatClient> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public async Task<JObject> ChatAsync(string baseUrl, JObject payload, CancellationToken ct)
        {
            var url = $"{StripV1(baseUrl.Trim())}/v1/chat/completions";
            var client = _httpClientFactory.CreateClient("ai-proxy");
            using var content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await client.PostAsync(url, content, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                _logger.LogWarning(ex, "Analyzer: could not reach LLM endpoint at {Url}", url);
                throw new InvalidOperationException($"Could not reach the AI server at {baseUrl.Trim()}. Is it running and reachable from this machine? ({DescribeNetworkError(ex)})");
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Analyzer: upstream {Url} returned HTTP {Status}: {Body}", url, (int)response.StatusCode, Truncate(body));
                    throw new InvalidOperationException($"Upstream AI server returned HTTP {(int)response.StatusCode}. {Truncate(ExtractErrorMessage(body))}");
                }
                try
                {
                    return JObject.Parse(body);
                }
                catch (JsonException)
                {
                    throw new InvalidOperationException("Upstream AI server returned HTTP 200 with a body that is not valid JSON.");
                }
            }
        }

        public async Task<List<string>> ListModelsAsync(string provider, string baseUrl, CancellationToken ct)
        {
            var url = provider.Equals("ollama", StringComparison.OrdinalIgnoreCase)
                ? $"{StripV1(baseUrl.Trim())}/api/tags"
                : $"{StripV1(baseUrl.Trim())}/v1/models";

            var client = _httpClientFactory.CreateClient("ai-proxy");
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync(url, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                _logger.LogWarning(ex, "Analyzer: could not list models at {Url}", url);
                throw new InvalidOperationException($"Could not reach the AI server at {baseUrl.Trim()}. Is it running and reachable from this machine? ({DescribeNetworkError(ex)})");
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Upstream AI server returned HTTP {(int)response.StatusCode} while listing models. {Truncate(ExtractErrorMessage(body))}");

                try
                {
                    var parsed = JObject.Parse(body);
                    if (provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
                        return (parsed["models"] as JArray ?? new JArray())
                            .Select(m => (string?)m?["name"])
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .ToList();
                    return (parsed["data"] as JArray ?? new JArray())
                        .Select(m => (string?)m?["id"])
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .ToList();
                }
                catch (JsonException)
                {
                    return new List<string>();
                }
            }
        }

        /// <summary>Strip a trailing /v1 or /v1/ so callers can append their own path segment — same rule as AiProxyController/UI stripV1Suffix.</summary>
        private static string StripV1(string url)
        {
            var trimmed = url.TrimEnd('/');
            if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^3];
            return trimmed;
        }

        /// <summary>Pull a human-readable message out of an OpenAI-style error body, falling back to the raw text.</summary>
        private static string ExtractErrorMessage(string body)
        {
            try
            {
                var parsed = JObject.Parse(body);
                var message = (string?)parsed?["error"]?["message"] ?? (string?)parsed?["error"];
                if (!string.IsNullOrWhiteSpace(message)) return message;
            }
            catch (JsonException)
            {
                // Not JSON — fall through to raw text.
            }
            return body.Trim();
        }

        private static string Truncate(string value)
        {
            var trimmed = value?.Trim() ?? "";
            return trimmed.Length <= UpstreamErrorDetailLimit ? trimmed : trimmed[..UpstreamErrorDetailLimit] + "…";
        }

        private static string DescribeNetworkError(Exception ex) =>
            ex is TaskCanceledException && !(ex.InnerException is HttpRequestException)
                ? "request timed out"
                : (ex.Message ?? ex.GetType().Name);
    }
}