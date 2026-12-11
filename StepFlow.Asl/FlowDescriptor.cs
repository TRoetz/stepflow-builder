using System.Text;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// Derives human-readable descriptions for flows from their ASL definition.
    /// Applied whenever a flow is registered without an explicit description (MCP
    /// save_flow, REST POST, seed files, workspace boot reload, recovery
    /// re-registration) so catalogs and listings never show blank descriptions.
    /// </summary>
    public static class FlowDescriptor
    {
        private const int MaxCallList = 3;      // distinct resources named in the summary
        private const int MaxResourceLength = 64;

        /// <summary>
        /// Resolves the description to store: the explicit value wins, then the ASL
        /// <c>Comment</c> field, then the derived one-line summary.
        /// </summary>
        public static string ResolveDescription(StateMachineDefinition? definition, string? explicitDescription)
        {
            if (!string.IsNullOrWhiteSpace(explicitDescription)) return explicitDescription.Trim();
            if (!string.IsNullOrWhiteSpace(definition?.Comment)) return definition.Comment!.Trim();
            return Describe(definition);
        }

        /// <summary>
        /// One-line summary of what a flow does, derived from its states: state counts
        /// by type, external resources called, sub-flows run, human approvals, and
        /// retry/catch resilience. Deterministic — same definition, same summary.
        /// </summary>
        public static string Describe(StateMachineDefinition? definition)
        {
            if (definition?.States is not { Count: > 0 } states) return "Empty flow (no states).";

            var counts = new Dictionary<StateType, int>();
            var calls = new List<string>();
            var subFlows = new List<string>();
            var approvals = new List<string>();
            var retries = 0;
            var catches = 0;

            void Walk(StateMachineDefinition def)
            {
                foreach (var st in def.States.Values)
                {
                    counts[st.Type] = counts.GetValueOrDefault(st.Type) + 1;
                    switch (st.Type)
                    {
                        case StateType.Task:
                            if (!string.IsNullOrWhiteSpace(st.Resource))
                            {
                                if (st.Resource!.StartsWith("flow://", StringComparison.OrdinalIgnoreCase))
                                    subFlows.Add(st.Resource["flow://".Length..].Trim());
                                else if (!st.Resource.StartsWith("internal://", StringComparison.OrdinalIgnoreCase))
                                    calls.Add(Shorten(st.Resource.Trim()));
                            }
                            if (st.Retry is { Count: > 0 }) retries++;
                            if (st.Catch is { Count: > 0 }) catches++;
                            break;
                        case StateType.Wait:
                            break;
                        case StateType.HumanTask or StateType.FormCapture:
                            approvals.Add(DescribeApproval(st));
                            break;
                    }
                    if (st.Type == StateType.Parallel)
                        foreach (var branch in st.Branches ?? new List<StateMachineDefinition>())
                            if (branch != null) Walk(branch);
                    if (st.Type == StateType.Map && st.Iterator != null) Walk(st.Iterator);
                }
            }
            Walk(definition);

            var sb = new StringBuilder();
            sb.Append(states.Count).Append(states.Count == 1 ? " state" : " states");
            var breakdown = new List<string>();
            AddCount(breakdown, counts, StateType.Task, "task");
            AddCount(breakdown, counts, StateType.Choice, "choice");
            AddCount(breakdown, counts, StateType.Wait, "wait");
            AddCount(breakdown, counts, StateType.HumanTask, "human task");
            AddCount(breakdown, counts, StateType.FormCapture, "form capture");
            AddCount(breakdown, counts, StateType.Parallel, "parallel");
            AddCount(breakdown, counts, StateType.Map, "map");
            if (breakdown.Count > 0) sb.Append(": ").Append(string.Join(", ", breakdown));
            sb.Append('.');

            if (calls.Count > 0)
                sb.Append(" Calls ").Append(string.Join(", ", calls.Distinct().Take(MaxCallList)));
            if (calls.Distinct().Count() > MaxCallList)
                sb.Append($" (+{calls.Distinct().Count() - MaxCallList} more)");
            if (calls.Count > 0) sb.Append('.');

            var flows = subFlows.Distinct().ToList();
            if (flows.Count > 0)
                sb.Append($" Runs sub-flow{(flows.Count == 1 ? "" : "s")} ").Append(string.Join(", ", flows.Take(MaxCallList))).Append('.');

            if (approvals.Count > 0)
                sb.Append(" Human approval: ").Append(string.Join("; ", approvals.Distinct())).Append('.');

            var resilience = new List<string>();
            if (retries > 0) resilience.Add($"{retries} retry rule{(retries == 1 ? "" : "s")}");
            if (catches > 0) resilience.Add($"{catches} catch rule{(catches == 1 ? "" : "s")}");
            if (resilience.Count > 0)
                sb.Append(" Resilience: ").Append(string.Join(", ", resilience)).Append('.');

            return sb.ToString();
        }

        private static void AddCount(List<string> breakdown, Dictionary<StateType, int> counts, StateType type, string label)
        {
            if (counts.TryGetValue(type, out var n) && n > 0)
                breakdown.Add($"{n} {label}{(n == 1 ? "" : "s")}");
        }

        private static string DescribeApproval(StateDefinition st)
        {
            var title = st.Task?["title"]?.ToString();
            var assignee = st.Task?["assignee"]?.ToString();
            var completion = (st.Completion?["Type"] ?? st.Completion?["type"])?.ToString();
            var text = string.IsNullOrWhiteSpace(title)
                ? (st.Type == StateType.FormCapture ? "form capture" : "human task")
                : title.Trim();
            if (!string.IsNullOrWhiteSpace(assignee)) text += $" for {assignee.Trim()}";
            if (string.Equals(completion, "form", StringComparison.OrdinalIgnoreCase)) text += " (form)";
            return text;
        }

        private static string Shorten(string resource) =>
            resource.Length <= MaxResourceLength ? resource : resource[..(MaxResourceLength - 1)] + "…";
    }
}