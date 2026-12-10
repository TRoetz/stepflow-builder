using System.Text;
using System.Text.RegularExpressions;
using StepFunctionsApp.StepFunctions;

namespace StepFunctionsApp.Visualization
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // MERMAID EXPORT
    // Renders Amazon States Language definitions as Mermaid flowchart text so AI
    // harnesses (MCP flow_to_mermaid / system_to_mermaid) and REST consumers can
    // visualize a flow — or a whole system of flows — without opening the canvas.
    // Pure functions: no engine, no IO.
    //
    // Shape vocabulary:
    //   rectangle      Task / Pass
    //   diamond        Choice          (edges carry the condition)
    //   hexagon        Wait
    //   parallelogram  HumanTask / FormCapture (execution suspends for a human)
    //   stadium        Succeed / Fail / Start / ghost flow:// targets
    //   subgraph       Parallel (one nested subgraph per branch) / Map (iterator body)
    // ═══════════════════════════════════════════════════════════════════════════════

    public static class FlowMermaidExporter
    {
        private const int MaxConditionLength = 70;

        private const string Legend =
            "%% Task/Pass=box Choice=diamond Wait=hexagon HumanTask/FormCapture=parallelogram Succeed/Fail=stadium";

        /// <summary>Render one flow definition as a Mermaid flowchart (flowchart TD).</summary>
        public static string ExportFlow(StateMachineDefinition def, string? title = null)
        {
            var d = new Diagram();
            d.Line("flowchart TD");
            if (!string.IsNullOrWhiteSpace(title)) d.Line($"%% {title.Trim()}");
            d.Line(Legend);

            var entry = d.EmitEntryNode("s");
            if (def?.States is { Count: > 0 })
            {
                var ids = d.EmitChain(def, "s");
                d.Line($"{entry} --> {ids[ResolveStart(def)]}");
            }
            else
            {
                d.Line($"{entry}([\"Start — empty flow\"])");
            }
            d.EmitClassDefs();
            return d.ToString();
        }

        /// <summary>
        /// Render every registered flow as one Mermaid diagram: a subgraph per flow plus
        /// extra edges for flow:// sub-flow calls. Unresolved flow:// targets get a dashed
        /// edge to a ghost stadium so dangling calls stay visible.
        /// </summary>
        public static string ExportSystem(IReadOnlyList<(string Name, StateMachineDefinition Definition)> flows)
        {
            var d = new Diagram();
            d.Line("flowchart TD");
            d.Line("%% System view: one subgraph per flow; flow:// calls drawn as cross-subgraph edges");
            d.Line(Legend);

            if (flows.Count == 0)
            {
                d.EmitEntryNode("s");
                d.EmitClassDefs();
                return d.ToString();
            }

            var scopes = new List<Dictionary<string, string>>();   // flow index -> state name -> node id
            var entries = new List<string>();                      // flow index -> entry node id

            for (var i = 0; i < flows.Count; i++)
            {
                var (name, def) = flows[i];
                var prefix = $"f{i + 1}";
                d.Line($"subgraph {prefix} [\"{Esc(name)}\"]");
                d.Indent();
                d.Line("direction TB");
                entries.Add(d.EmitEntryNode(prefix));
                Dictionary<string, string> ids = new(StringComparer.Ordinal);
                if (def?.States is { Count: > 0 })
                {
                    ids = d.EmitChain(def, prefix);
                    d.Line($"{entries[i]} --> {ids[ResolveStart(def)]}");
                }
                else
                {
                    d.Line($"{entries[i]}([\"Start — empty flow\"])");
                }
                scopes.Add(ids);
                d.Outdent();
                d.Line("end");
            }

            // Second pass: flow:// sub-flow calls become cross-subgraph edges.
            var ghosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < flows.Count; i++)
            {
                var def = flows[i].Definition;
                if (def?.States == null) continue;
                foreach (var (stateName, state) in def.States)
                {
                    if (state.Type != StateType.Task || string.IsNullOrWhiteSpace(state.Resource)) continue;
                    if (!state.Resource!.StartsWith("flow://", StringComparison.OrdinalIgnoreCase)) continue;
                    var target = state.Resource["flow://".Length..].Trim();
                    if (target.Length == 0) continue;
                    if (!scopes[i].TryGetValue(stateName, out var sourceId)) continue;

                    var targetIndex = IndexOfFlow(flows, target);
                    if (targetIndex >= 0)
                    {
                        var targetEntry = EntryNodeOf(flows[targetIndex].Definition, scopes[targetIndex], targetIndex);
                        d.Line($"{sourceId} -->|{Esc("flow://" + target)}| {targetEntry}");
                    }
                    else
                    {
                        if (!ghosts.TryGetValue(target, out var ghost))
                        {
                            ghost = d.UniqueId($"ghost_{Sanitize(target)}");
                            d.Line($"{ghost}([\"{Esc("flow://" + target + " (not found)")}\"])");
                            d.UseClass(ghost, "bad");
                            ghosts[target] = ghost;
                        }
                        d.Line($"{sourceId} -.-> {ghost}");
                    }
                }
            }

            d.EmitClassDefs();
            return d.ToString();
        }

        private static string ResolveStart(StateMachineDefinition def) =>
            !string.IsNullOrWhiteSpace(def.StartAt) && def.States.ContainsKey(def.StartAt)
                ? def.StartAt
                : def.States.Keys.First();

        private static int IndexOfFlow(IReadOnlyList<(string Name, StateMachineDefinition Definition)> flows, string target)
        {
            for (var i = 0; i < flows.Count; i++)
                if (string.Equals(flows[i].Name, target, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        private static string EntryNodeOf(StateMachineDefinition? def, Dictionary<string, string> scope, int flowIndex)
        {
            if (def?.States is not { Count: > 0 }) return $"f{flowIndex + 1}_Entry";
            var startAt = ResolveStart(def);
            return scope.TryGetValue(startAt, out var id) ? id : $"f{flowIndex + 1}_Entry";
        }

        private static string Sanitize(string s) => Regex.Replace(s, @"[^A-Za-z0-9_]", "_");

        private static string Esc(string s) => s
            .Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')
            .Replace("|", "#124;")
            .Replace("\"", "#quot;")
            .Replace("<", "#lt;")
            .Replace(">", "#gt;")
            .Replace("{", "#123;")
            .Replace("}", "#125;");

        private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "...";

        // ── Labels ────────────────────────────────────────────────────────────────

        private static string BuildLabel(string stateName, StateDefinition st)
        {
            var detail = DetailFor(st);
            return detail is null ? Esc(stateName) : $"{Esc(stateName)}<br/>{detail}";
        }

        private static string? DetailFor(StateDefinition st)
        {
            switch (st.Type)
            {
                case StateType.Task when !string.IsNullOrWhiteSpace(st.Resource):
                    return Esc(Trunc(st.Resource!, 80));
                case StateType.Wait:
                    return Esc(WaitDetail(st));
                case StateType.HumanTask:
                    return Esc(HumanTaskDetail(st));
                case StateType.FormCapture:
                    return Esc(FormCaptureDetail(st));
                case StateType.Fail when !string.IsNullOrWhiteSpace(st.Error):
                    return Esc("error: " + Trunc(st.Error!, 60));
                default:
                    return null;
            }
        }

        private static string WaitDetail(StateDefinition st)
        {
            if (st.Seconds is > 0) return $"wait {st.Seconds}s";
            if (!string.IsNullOrWhiteSpace(st.SecondsPath)) return $"wait {st.SecondsPath}";
            if (!string.IsNullOrWhiteSpace(st.Timestamp)) return $"wait until {st.Timestamp}";
            if (!string.IsNullOrWhiteSpace(st.TimestampPath)) return $"wait until {st.TimestampPath}";
            return "wait";
        }

        private static string HumanTaskDetail(StateDefinition st)
        {
            var title = st.Task?["title"]?.ToString();
            var assignee = st.Task?["assignee"]?.ToString();
            var text = string.IsNullOrWhiteSpace(title) ? "human task" : title!;
            if (!string.IsNullOrWhiteSpace(assignee)) text += $" · {assignee}";
            var completion = (st.Completion?["Type"] ?? st.Completion?["type"])?.ToString();
            if (!string.IsNullOrEmpty(completion)) text += $" · {completion}";
            return Trunc(text, 80);
        }

        private static string FormCaptureDetail(StateDefinition st)
        {
            var completion = (st.Completion?["Type"] ?? st.Completion?["type"])?.ToString();
            return string.IsNullOrEmpty(completion) ? "form capture" : $"form capture · {completion}";
        }

        /// <summary>Human-readable condition for a choice rule edge label.</summary>
        private static string DescribeRule(ChoiceRule r)
        {
            if (!string.IsNullOrWhiteSpace(r.Expression)) return Trunc(r.Expression!, MaxConditionLength);
            var v = r.Variable ?? "";
            string Op(string symbol, string value) => $"{v} {symbol} {value}";

            if (r.StringEquals != null) return Op("=", $"\"{r.StringEquals}\"");
            if (r.StringEqualsPath != null) return Op("=", r.StringEqualsPath);
            if (r.StringGreaterThan != null) return Op(">", $"\"{r.StringGreaterThan}\"");
            if (r.StringLessThan != null) return Op("<", $"\"{r.StringLessThan}\"");
            if (r.NumericEquals != null) return Op("=", r.NumericEquals.Value.ToString("G"));
            if (r.NumericGreaterThan != null) return Op(">", r.NumericGreaterThan.Value.ToString("G"));
            if (r.NumericGreaterThanEquals != null) return Op(">=", r.NumericGreaterThanEquals.Value.ToString("G"));
            if (r.NumericLessThan != null) return Op("<", r.NumericLessThan.Value.ToString("G"));
            if (r.NumericLessThanEquals != null) return Op("<=", r.NumericLessThanEquals.Value.ToString("G"));
            if (r.BooleanEquals != null) return Op("=", r.BooleanEquals.Value ? "true" : "false");
            if (r.TimestampEquals != null) return Op("@=", r.TimestampEquals);
            if (r.TimestampGreaterThan != null) return Op(">", r.TimestampGreaterThan);
            if (r.TimestampLessThan != null) return Op("<", r.TimestampLessThan);
            if (r.IsPresent != null) return r.IsPresent.Value ? $"{v} present" : $"{v} absent";
            if (r.IsNull != null) return r.IsNull.Value ? $"{v} null" : $"{v} not null";
            if (r.IsString != null) return r.IsString.Value ? $"{v} is string" : $"{v} not string";
            if (r.IsNumeric != null) return r.IsNumeric.Value ? $"{v} is numeric" : $"{v} not numeric";
            if (r.IsBoolean != null) return r.IsBoolean.Value ? $"{v} is boolean" : $"{v} not boolean";
            if (r.StringMatches != null) return Op("~", $"\"{r.StringMatches}\"");
            if (r.And is { Count: > 0 }) return "(" + string.Join(" and ", r.And.Select(DescribeRule)) + ")";
            if (r.Or is { Count: > 0 }) return "(" + string.Join(" or ", r.Or.Select(DescribeRule)) + ")";
            if (r.Not != null) return "!(" + DescribeRule(r.Not) + ")";
            return Trunc(v.Length > 0 ? v : "otherwise", MaxConditionLength);
        }

        // ── Diagram builder ───────────────────────────────────────────────────────

        private sealed class Diagram
        {
            private readonly StringBuilder _sb = new();
            private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<string>> _classes = new(StringComparer.Ordinal);
            private readonly List<string> _classOrder = new();
            private readonly HashSet<string> _missingDeclared = new(StringComparer.Ordinal);
            private int _indent;

            public void Line(string text) => _sb.AppendLine(new string(' ', _indent * 2) + text);
            public void Indent() => _indent++;
            public void Outdent() => _indent--;
            public override string ToString() => _sb.ToString().TrimEnd() + "\n";

            public string UniqueId(string candidate)
            {
                var id = candidate;
                for (var n = 2; !_usedIds.Add(id); n++) id = $"{candidate}_{n}";
                return id;
            }

            public void UseClass(string nodeId, string className)
            {
                if (!_classes.TryGetValue(className, out var list))
                {
                    _classes[className] = list = new List<string>();
                    _classOrder.Add(className);
                }
                if (!list.Contains(nodeId)) list.Add(nodeId);
            }

            public void EmitClassDefs()
            {
                if (_classOrder.Count == 0) return;
                Line("%%");
                foreach (var className in _classOrder)
                {
                    Line(ClassDef(className));
                    Line($"class {string.Join(",", _classes[className])} {className};");
                }
            }

            private static string ClassDef(string className) => className switch
            {
                "choice" => "classDef choice fill:#eef2ff,stroke:#818cf8,color:#312e81;",
                "human" => "classDef human fill:#fff7ed,stroke:#fb923c,color:#7c2d12;",
                "wait" => "classDef wait fill:#ecfeff,stroke:#22d3ee,color:#155e75;",
                "ok" => "classDef ok fill:#f0fdf4,stroke:#4ade80,color:#14532d;",
                "bad" => "classDef bad fill:#fef2f2,stroke:#f87171,color:#7f1d1d;",
                "entry" => "classDef entry fill:#f8fafc,stroke:#94a3b8,color:#334155;",
                _ => $"classDef {className};"
            };

            /// <summary>Emits the Start stadium node; the caller wires it to the first state.</summary>
            public string EmitEntryNode(string prefix)
            {
                var id = UniqueId($"{prefix}_Entry");
                Line($"{id}([\"Start\"])");
                UseClass(id, "entry");
                return id;
            }

            /// <summary>
            /// Emits all nodes and intra-chain edges of one state chain (top level, a parallel
            /// branch, or a map iterator) and returns the state-name -> node-id map.
            /// </summary>
            public Dictionary<string, string> EmitChain(StateMachineDefinition def, string prefix)
            {
                var ids = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var name in def.States.Keys)
                    ids[name] = UniqueId($"{prefix}_{Sanitize(name)}");

                foreach (var (name, st) in def.States)
                    EmitNodeOrSubgraph(name, st, ids);

                foreach (var (name, st) in def.States)
                    EmitEdges(st, ids[name], ids);

                return ids;
            }

            private void EmitNodeOrSubgraph(string name, StateDefinition st, Dictionary<string, string> ids)
            {
                var id = ids[name];
                switch (st.Type)
                {
                    case StateType.Parallel:
                        Line($"subgraph {id}[\"Parallel\"]");
                        Indent();
                        Line("direction TB");
                        var branches = st.Branches ?? new List<StateMachineDefinition>();
                        for (var b = 0; b < branches.Count; b++)
                        {
                            var branch = branches[b];
                            if (branch?.States is not { Count: > 0 }) continue;
                            Line($"subgraph {id}_b{b + 1}[\"Branch {b + 1}\"]");
                            Indent();
                            Line("direction TB");
                            EmitChain(branch, $"{id}_b{b + 1}");
                            Outdent();
                            Line("end");
                        }
                        Outdent();
                        Line("end");
                        break;

                    case StateType.Map:
                        var mapLabel = "Map" +
                            (!string.IsNullOrWhiteSpace(st.ItemsPath) ? $" · {st.ItemsPath}" : "") +
                            (st.MaxConcurrency is > 0 ? $" · max {st.MaxConcurrency}" : "");
                        Line($"subgraph {id}[\"{Esc(mapLabel)}\"]");
                        Indent();
                        Line("direction TB");
                        if (st.Iterator?.States is { Count: > 0 })
                        {
                            Line($"subgraph {id}_it[\"Iterator\"]");
                            Indent();
                            Line("direction TB");
                            EmitChain(st.Iterator, $"{id}_it");
                            Outdent();
                            Line("end");
                        }
                        Outdent();
                        Line("end");
                        break;

                    default:
                        Line($"{id}{ShapeFor(st.Type, BuildLabel(name, st))}");
                        switch (st.Type)
                        {
                            case StateType.Choice: UseClass(id, "choice"); break;
                            case StateType.HumanTask:
                            case StateType.FormCapture: UseClass(id, "human"); break;
                            case StateType.Wait: UseClass(id, "wait"); break;
                            case StateType.Succeed: UseClass(id, "ok"); break;
                            case StateType.Fail: UseClass(id, "bad"); break;
                        }
                        break;
                }
            }

            private static string ShapeFor(StateType type, string label) => type switch
            {
                StateType.Choice => $"{{\"{label}\"}}",
                StateType.Wait => $"{{{{\"{label}\"}}}}",
                StateType.HumanTask or StateType.FormCapture => $"[/\"{label}\"/]",
                StateType.Succeed or StateType.Fail => $"([\"{label}\"])",
                _ => $"[\"{label}\"]"
            };

            private void EmitEdges(StateDefinition st, string id, Dictionary<string, string> ids)
            {
                if (st.Type == StateType.Choice)
                {
                    foreach (var rule in st.Choices ?? new List<ChoiceRule>())
                    {
                        if (string.IsNullOrWhiteSpace(rule.Next) || !ids.TryGetValue(rule.Next!, out var target)) continue;
                        Line($"{id} -->|{Esc(Trunc(DescribeRule(rule), MaxConditionLength))}| {target}");
                    }
                    if (!string.IsNullOrWhiteSpace(st.Default) && ids.TryGetValue(st.Default!, out var defTarget))
                        Line($"{id} -->|default| {defTarget}");
                }
                else if (!string.IsNullOrWhiteSpace(st.Next))
                {
                    Line($"{id} --> {ResolveTarget(st.Next!, ids)}");
                }

                foreach (var catchRule in st.Catch ?? new List<CatchRule>())
                {
                    if (string.IsNullOrWhiteSpace(catchRule.Next) || !ids.TryGetValue(catchRule.Next!, out var target)) continue;
                    var errors = catchRule.ErrorEquals is { Count: > 0 }
                        ? "catch " + string.Join(", ", catchRule.ErrorEquals)
                        : "catch";
                    Line($"{id} -.->|{Esc(errors)}| {target}");
                }
            }

            /// <summary>
            /// Resolves a next/catch target; a name that is not a declared state gets an
            /// inline "(missing)" node on first use so the dangling reference stays visible.
            /// </summary>
            private string ResolveTarget(string target, Dictionary<string, string> ids)
            {
                if (ids.TryGetValue(target, out var known)) return known;
                var id = UniqueId($"missing_{Sanitize(target)}");
                if (_missingDeclared.Add(id))
                    Line($"{id}[\"{Esc(target)}<br/>(missing)\"]");
                return id;
            }
        }
    }
}