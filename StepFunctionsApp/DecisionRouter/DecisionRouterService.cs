using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.Analyzer;
using StepFunctionsApp.DynamicApi;
using StepFunctionsApp.StepFunctions;

namespace StepFunctionsApp.DecisionRouter
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // DECISION ROUTER SERVICE — ingest records into the EAV domain, decide each one
    // (optional OpenAI-compatible LLM call, rule-only when unconfigured), match the
    // first route, and execute the matched StepFlow.Asl flow synchronously with
    // { record, decision, rowKeyId } as input. Per-row failure isolation: a broken
    // LLM reply or missing flow fails that record only and the batch continues.
    // ═══════════════════════════════════════════════════════════════════════════════

    public class DecisionRouterService
    {
        private readonly DecisionRouterConfigStore _store;
        private readonly EavRowStore _eavRows;
        private readonly FlowResolver _flowResolver;
        private readonly StepFunctionService _stepFunctions;
        private readonly IOpenAiChatClient _chat;
        private readonly ILogger<DecisionRouterService> _logger;

        public DecisionRouterService(
            DecisionRouterConfigStore store,
            EavRowStore eavRows,
            FlowResolver flowResolver,
            StepFunctionService stepFunctions,
            IOpenAiChatClient chat,
            ILogger<DecisionRouterService> logger)
        {
            _store = store;
            _eavRows = eavRows;
            _flowResolver = flowResolver;
            _stepFunctions = stepFunctions;
            _chat = chat;
            _logger = logger;
        }

        public sealed record IngestOutcome(int Ingested, int Patched, List<string> Keys);

        public sealed record DecideOutcome(int Decided, int Errors, JArray Results);

        // ── Ingest: idempotent upsert keyed on entity.rowKeyAttribute ─────────

        /// <summary>Upserts records into the EAV domain (entity.name): a record whose row-key
        /// attribute matches an existing row is merge-patched in place, everything else is appended.</summary>
        public IngestOutcome Ingest(IList<JObject> records)
        {
            var cfg = _store.Get();
            var domain = RequireDomain(cfg);
            var rowKeyAttr = RowKeyAttribute(cfg);

            // Index existing rows by their row-key attribute value so re-ingests patch instead of duplicate.
            var index = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in _eavRows.ListRows(domain))
            {
                var existingKey = row.Values[rowKeyAttr]?.ToString();
                if (!string.IsNullOrEmpty(existingKey)) index[existingKey] = row.RowKeyId;
            }

            var ingested = 0;
            var patched = 0;
            var keys = new List<string>();
            foreach (var record in records)
            {
                var values = record.DeepClone() as JObject ?? new JObject();
                var key = values[rowKeyAttr]?.ToString();
                string rowKeyId;
                if (!string.IsNullOrEmpty(key) && index.TryGetValue(key, out var existingId))
                {
                    _eavRows.PatchRow(domain, existingId, values);
                    rowKeyId = existingId;
                    patched++;
                }
                else
                {
                    rowKeyId = !string.IsNullOrEmpty(key) ? key : Guid.NewGuid().ToString("N");
                    _eavRows.AppendRow(domain, new EavRow { RowKeyId = rowKeyId, EntityType = domain, Values = values });
                    if (!string.IsNullOrEmpty(key)) index[key] = rowKeyId;
                    ingested++;
                }
                keys.Add(rowKeyId);
            }

            _logger.LogInformation("Decision router ingest: {Ingested} appended, {Patched} patched into '{Domain}'", ingested, patched, domain);
            return new IngestOutcome(ingested, patched, keys);
        }

        // ── Decide: LLM decision → first-match route → ASL flow ───────────────

        /// <summary>Decides the target rows (given keys, else all rows of the domain) sequentially:
        /// optional LLM decision, route match, synchronous flow execution, and the decision outcome
        /// patched back onto each row. execute=false (or no route/default flow) leaves the row at
        /// decisionStatus "skipped".</summary>
        public async Task<DecideOutcome> DecideAsync(IList<string>? keys, bool? execute, CancellationToken ct)
        {
            var cfg = _store.Get();
            var domain = RequireDomain(cfg);
            var rowKeyAttr = RowKeyAttribute(cfg);
            var run = execute ?? true;

            var rows = _eavRows.ListRows(domain).ToList();
            if (keys is { Count: > 0 })
            {
                var wanted = new HashSet<string>(keys, StringComparer.Ordinal);
                rows = rows.Where(r => wanted.Contains(r.RowKeyId)).ToList();
            }

            var results = new JArray();
            var errors = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();

                // 1. Decision: LLM only when the config defines decision fields AND a base url.
                var decision = new JObject();
                string? error = null;
                if (LlmEnabled(cfg))
                {
                    try
                    {
                        decision = await RunDecisionAsync(cfg, row.Values, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        error = $"LLM decision failed: {ex.Message}";
                        decision = new JObject(); // keep routing rule-only for this row
                        _logger.LogWarning(ex, "Decision router: LLM decision failed for row '{Row}'", row.RowKeyId);
                    }
                }

                // 2. Route: first match wins, else the default flow.
                var (matched, flowId) = cfg.SelectRoute(decision, row.Values);
                var routeName = matched?.Name ?? "";

                // 3. Execute the matched flow synchronously with record + decision + row key.
                var status = "skipped";
                if (run && !string.IsNullOrWhiteSpace(flowId))
                {
                    if (_flowResolver.ResolveFlow(flowId) == null)
                    {
                        status = "error";
                        error = Join(error, $"Flow '{flowId}' not found");
                    }
                    else
                    {
                        try
                        {
                            var input = new JObject
                            {
                                ["record"] = row.Values.DeepClone(),
                                ["decision"] = decision.DeepClone(),
                                ["rowKeyId"] = row.RowKeyId
                            };
                            var execution = await _stepFunctions.ExecuteSyncAsync(flowId, input, ct);
                            status = execution.Status.ToString();
                            if (!string.IsNullOrEmpty(execution.ErrorMessage))
                                error = Join(error, execution.ErrorMessage);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            status = "error";
                            error = Join(error, ex.Message);
                        }
                    }
                }

                // 4. Patch the row with the decision fields + routing outcome.
                var patch = new JObject();
                foreach (var prop in decision.Properties()) patch[prop.Name] = prop.Value;
                patch["decisionRoute"] = routeName;
                patch["decisionStatus"] = status;
                patch["decisionError"] = error ?? "";
                _eavRows.PatchRow(domain, row.RowKeyId, patch);

                var result = new JObject
                {
                    ["rowKeyId"] = row.RowKeyId,
                    ["key"] = row.Values[rowKeyAttr]?.ToString() ?? "",
                    ["decision"] = decision,
                    ["route"] = routeName,
                    ["flowId"] = flowId,
                    ["flowStatus"] = status
                };
                if (error != null) result["error"] = error;
                if (error != null) errors++;
                results.Add(result);
            }

            return new DecideOutcome(rows.Count, errors, results);
        }

        // ── Test: dry run — decision + matched route, never executes or persists ──

        /// <summary>Dry run for an ad-hoc record: the LLM decision (when configured) and the route
        /// it matches. Never executes flows and never persists anything.</summary>
        public async Task<JObject> TestAsync(JObject record, CancellationToken ct)
        {
            var cfg = _store.Get();
            var decision = new JObject();
            string? error = null;
            if (LlmEnabled(cfg))
            {
                try
                {
                    decision = await RunDecisionAsync(cfg, record, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    error = $"LLM decision failed: {ex.Message}";
                    decision = new JObject();
                }
            }

            var (matched, flowId) = cfg.SelectRoute(decision, record);
            var result = new JObject
            {
                ["decision"] = decision,
                ["route"] = matched?.Name ?? "",
                ["flowId"] = flowId
            };
            if (error != null) result["error"] = error;
            return result;
        }

        // ── Records: rows of the domain flattened for display ─────────────────

        /// <summary>All rows of the router's EAV domain: rowKeyId + capturedAtUtc + every captured
        /// attribute (decision fields, decisionRoute/decisionStatus/decisionError included).</summary>
        public JObject Records()
        {
            var cfg = _store.Get();
            var domain = RequireDomain(cfg);
            var rows = new JArray();
            foreach (var row in _eavRows.ListRows(domain))
            {
                var obj = new JObject();
                foreach (var prop in row.Values.Properties()) obj[prop.Name] = prop.Value;
                obj["rowKeyId"] = row.RowKeyId;
                obj["capturedAtUtc"] = row.CapturedAtUtc.ToString("O");
                rows.Add(obj);
            }
            return new JObject { ["domain"] = domain, ["rows"] = rows };
        }

        // ── Internals ─────────────────────────────────────────────────────────

        /// <summary>The LLM runs only when decision fields AND a base url are configured;
        /// otherwise decisions stay empty and routing is rule-only.</summary>
        private static bool LlmEnabled(DecisionRouterConfig cfg) =>
            cfg.Decision.Fields.Count > 0 && !string.IsNullOrWhiteSpace(cfg.Decision.Llm.BaseUrl);

        private static string RowKeyAttribute(DecisionRouterConfig cfg) =>
            string.IsNullOrWhiteSpace(cfg.Entity.RowKeyAttribute) ? "id" : cfg.Entity.RowKeyAttribute.Trim();

        private static string RequireDomain(DecisionRouterConfig cfg)
        {
            if (string.IsNullOrWhiteSpace(cfg.Entity.Name))
                throw new InvalidOperationException("entity.name is required — save a decision router config first");
            return cfg.Entity.Name;
        }

        private static string Join(string? existing, string addition) =>
            string.IsNullOrEmpty(existing) ? addition : $"{existing}; {addition}";

        /// <summary>One LLM decision: system prompt (instructions + field schema) + rendered
        /// context template, reply parsed down to the first JSON object.</summary>
        private async Task<JObject> RunDecisionAsync(DecisionRouterConfig cfg, JObject attributes, CancellationToken ct)
        {
            var d = cfg.Decision;
            var instructions = string.IsNullOrWhiteSpace(d.Instructions)
                ? "Analyze the record and decide the output fields."
                : d.Instructions;
            var systemPrompt =
                $"{instructions}\n\n" +
                "Reply with a single JSON object and nothing else — no prose, no markdown fences. " +
                "The object must be keyed exactly by these field names, and enum fields must use only the allowed choices:\n" +
                d.BuildSchema().ToString(Formatting.None);

            var payload = new JObject
            {
                ["messages"] = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = systemPrompt },
                    new JObject { ["role"] = "user", ["content"] = d.RenderContext(attributes) }
                }
            };
            if (!string.IsNullOrWhiteSpace(d.Llm.Model)) payload["model"] = d.Llm.Model;

            var response = await _chat.ChatAsync(d.Llm.BaseUrl, payload, ct);
            var content = response["choices"]?[0]?["message"]?["content"]?.ToString()
                ?? throw new FormatException("LLM response has no choices[0].message.content");
            return ParseDecisionJson(content);
        }

        /// <summary>Extracts the first JSON object from a model reply, tolerating code fences and surrounding prose.</summary>
        private static JObject ParseDecisionJson(string content)
        {
            var start = content.IndexOf('{');
            var end = content.LastIndexOf('}');
            if (start < 0 || end <= start)
                throw new FormatException($"model reply contains no JSON object: {(content.Length > 200 ? content[..200] : content)}");
            return JObject.Parse(content[start..(end + 1)]);
        }
    }
}
