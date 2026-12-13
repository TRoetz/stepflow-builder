using Newtonsoft.Json.Linq;

namespace StepFunctionsApp.DecisionRouter
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // DECISION ROUTER CONFIG — one JSON document that wires the whole feature:
    // entity schema (EAV domain), the per-record LLM decision request, and
    // first-match-wins routes from decision output to StepFlow.Asl flows.
    // Persisted server-side (decision_router.json) and editable via
    // PUT /api/decision-router/config. Wire shape is camelCase.
    // ═══════════════════════════════════════════════════════════════════════════════

    public class DecisionRouterConfig
    {
        public EntityConfig Entity { get; set; } = new();
        public DecisionConfig Decision { get; set; } = new();

        /// <summary>Routing rules, evaluated in order — first match wins.</summary>
        public List<RouteRule> Routes { get; set; } = new();

        /// <summary>Flow executed when no route matches (null/empty = no flow execution).</summary>
        public string? DefaultFlowId { get; set; }

        // ── Entity: the EAV schema records live in ────────────────────────────

        public class EntityConfig
        {
            /// <summary>EAV domain name — ingested records are stored here.</summary>
            public string Name { get; set; } = "";

            /// <summary>Attribute used as the ingest row key, so re-ingests patch instead of duplicate.</summary>
            public string RowKeyAttribute { get; set; } = "id";

            public List<AttributeConfig> Attributes { get; set; } = new();
        }

        public class AttributeConfig
        {
            public string Name { get; set; } = "";
            /// <summary>EAV data type: string | number | boolean | date.</summary>
            public string Type { get; set; } = "string";
            public string? Description { get; set; }
        }

        // ── Decision: the per-record LLM decision request ─────────────────────

        public class DecisionConfig
        {
            public string Instructions { get; set; } = "";

            /// <summary>Context template; {{attribute}} tokens are replaced with row values.</summary>
            public string ContextTemplate { get; set; } = "";

            public List<DecisionFieldConfig> Fields { get; set; } = new();

            public LlmConfig Llm { get; set; } = new();

            /// <summary>The compact decision schema embedded in the LLM system prompt.</summary>
            public JObject BuildSchema()
            {
                var schema = new JObject();
                foreach (var f in Fields)
                {
                    if (string.IsNullOrWhiteSpace(f.Name)) continue;
                    var type = string.IsNullOrWhiteSpace(f.Type) ? "enum" : f.Type;
                    var field = new JObject
                    {
                        ["type"] = type,
                        ["description"] = f.Description ?? ""
                    };
                    if (type == "enum" && f.Choices is { Count: > 0 }) field["choices"] = new JArray(f.Choices);
                    schema[f.Name] = field;
                }
                return schema;
            }

            /// <summary>Renders the context template: every {{attribute}} token becomes the row's value for it.</summary>
            public string RenderContext(JObject attributes)
            {
                var text = ContextTemplate ?? "";
                foreach (var prop in attributes.Properties())
                {
                    var value = prop.Value?.Type == JTokenType.Null ? "" : prop.Value.ToString();
                    text = text.Replace("{{" + prop.Name + "}}", value);
                }
                return text;
            }
        }

        public class DecisionFieldConfig
        {
            public string Name { get; set; } = "";
            /// <summary>enum | boolean | integer | number | string.</summary>
            public string Type { get; set; } = "enum";
            public List<string>? Choices { get; set; }
            public string? Description { get; set; }
        }

        public class LlmConfig
        {
            /// <summary>OpenAI-compatible base url; empty (or no decision fields) disables the LLM — routing stays rule-only.</summary>
            public string BaseUrl { get; set; } = "";
            public string Model { get; set; } = "";
            public string Provider { get; set; } = "";
        }

        // ── Routes: decision output → StepFlow.Asl flow ───────────────────────

        public class RouteRule
        {
            public string Name { get; set; } = "";
            /// <summary>ASL flow id/name to execute when the rule matches.</summary>
            public string FlowId { get; set; } = "";

            /// <summary>All conditions must hold. Fields resolve from the decision output first, then row attributes.</summary>
            public List<RouteCondition> When { get; set; } = new();

            public bool Matches(JObject? decision, JObject attributes) =>
                When.All(c => c.Matches(decision, attributes));
        }

        public class RouteCondition
        {
            public string Field { get; set; } = "";
            /// <summary>equals | notEquals | contains (case-insensitive; unknown ops fall back to equals).</summary>
            public string Op { get; set; } = "equals";
            public JToken? Value { get; set; }

            /// <summary>Resolves the field from the decision output first, then row attributes. Missing field ⇒ false.</summary>
            public bool Matches(JObject? decision, JObject attributes)
            {
                var raw = (decision?[Field] ?? attributes[Field])?.ToString();
                if (raw == null) return false;
                var expected = Value?.Type == JTokenType.Null ? "" : Value?.ToString() ?? "";
                return Op switch
                {
                    "notEquals" => !string.Equals(raw, expected, StringComparison.OrdinalIgnoreCase),
                    "contains" => raw.Contains(expected, StringComparison.OrdinalIgnoreCase),
                    _ => string.Equals(raw, expected, StringComparison.OrdinalIgnoreCase) // equals (default)
                };
            }
        }

        // ── Evaluation & validation ───────────────────────────────────────────

        /// <summary>First-match-wins route selection: the first route whose conditions all hold wins;
        /// otherwise the default flow. Empty result flow id = no flow execution.</summary>
        public (RouteRule? Matched, string FlowId) SelectRoute(JObject? decision, JObject attributes)
        {
            foreach (var route in Routes)
                if (route.Matches(decision, attributes)) return (route, route.FlowId);
            return (null, DefaultFlowId ?? "");
        }

        /// <summary>Config validity check run on PUT: routes need a name, conditions need a field.</summary>
        public string? Validate()
        {
            for (var i = 0; i < Routes.Count; i++)
            {
                var route = Routes[i];
                if (string.IsNullOrWhiteSpace(route.Name))
                    return $"routes[{i}] requires a non-empty name";
                for (var j = 0; j < route.When.Count; j++)
                {
                    if (string.IsNullOrWhiteSpace(route.When[j].Field))
                        return $"route '{route.Name}' condition[{j}] requires a non-empty field";
                }
            }
            return null;
        }
    }
}
