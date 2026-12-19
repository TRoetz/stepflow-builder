using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// Enforces the step-naming contract for ASL state keys: every step must carry a meaningful,
    /// human-readable business name. Placeholder names (raw UUIDs, "State1", "New Step", "Untitled",
    /// bare numbers) are rejected at every save/register entry point so AI-authored and human-authored
    /// flows stay readable in the catalog, on the canvas and in execution history.
    /// </summary>
    public static class FlowNamingValidator
    {
        private static readonly RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;

        private static readonly Regex[] PlaceholderPatterns =
        {
            new(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", Options),              // raw UUID
            new(@"^(state|step|node|task)([\s_\-]*\d*)?$", Options),                                       // State, State1, step_2, task
            new(@"^new([\s_\-]*(state|step|node|task|flow))?([\s_\-]*\d*)?$", Options),                    // New, New Step, new_flow
            new(@"^untitled([\s_\-]*\d*)?$", Options),                                                     // Untitled, untitled-3
            new(@"^reactflow__", Options),                                                                 // canvas-internal ids
            new(@"^\d+$", Options),                                                                        // bare number
        };

        /// <summary>True when the state key reads as a meaningful business name.</summary>
        public static bool IsMeaningfulStateName(string name)
            => !string.IsNullOrWhiteSpace(name) && !PlaceholderPatterns.Any(p => p.IsMatch(name));

        /// <summary>The placeholder-named state keys among the supplied names, in enumeration order.</summary>
        public static IReadOnlyList<string> FindPlaceholderNames(IEnumerable<string> stateNames)
            => stateNames.Where(n => !IsMeaningfulStateName(n)).ToList();

        /// <summary>Validation message for a batch of state keys; null when every name is meaningful.</summary>
        public static string? ValidateStateNames(IEnumerable<string> stateNames)
        {
            var offenders = FindPlaceholderNames(stateNames);
            return offenders.Count == 0
                ? null
                : "State names must be meaningful business names (e.g. ValidateOrder, ApproveInvoice) — " +
                  "placeholder names are rejected: " + string.Join(", ", offenders) + ". " +
                  "Name every step after the business action it performs and give each state a Comment describing its purpose.";
        }
    }
}