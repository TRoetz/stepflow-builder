using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// The step-naming contract: placeholder state keys are rejected at save/register time
    /// while meaningful business names pass, so AI- and human-authored flows stay readable.
    /// </summary>
    public class FlowNamingValidatorTests
    {
        [Theory]
        [InlineData("3556ccb6-66d6-4776-85fb-380cba79f50e")] // raw UUID from an old canvas export
        [InlineData("State1")]
        [InlineData("step_2")]
        [InlineData("New Step")]
        [InlineData("NewFlow")]
        [InlineData("Untitled")]
        [InlineData("untitled-3")]
        [InlineData("reactflow__node-5")]
        [InlineData("42")]
        [InlineData("Task")]
        public void PlaceholderNamesAreRejected(string name)
            => Assert.False(FlowNamingValidator.IsMeaningfulStateName(name));

        [Theory]
        [InlineData("ValidateOrder")]
        [InlineData("Approve-Invoice")]
        [InlineData("SQL-Query")]
        [InlineData("Intake")]
        [InlineData("P")]
        [InlineData("ComputeTotalV2")]
        public void MeaningfulNamesAreAccepted(string name)
            => Assert.True(FlowNamingValidator.IsMeaningfulStateName(name));

        [Fact]
        public void FindPlaceholderNamesListsOnlyOffenders()
        {
            var offenders = FlowNamingValidator.FindPlaceholderNames(new[]
            {
                "ValidateOrder", "State1", "8b14d9a0-1111-2222-3333-444455556666", "BookStock"
            });

            Assert.Equal(new[] { "State1", "8b14d9a0-1111-2222-3333-444455556666" }, offenders);
        }

        [Fact]
        public void ValidateStateNamesReportsOffendersWithGuidance()
        {
            var error = FlowNamingValidator.ValidateStateNames(new[] { "ValidateOrder", "State1" });

            Assert.NotNull(error);
            Assert.Contains("State1", error);
            Assert.Contains("meaningful business names", error);
        }

        [Fact]
        public void AllMeaningfulNamesValidateClean()
            => Assert.Null(FlowNamingValidator.ValidateStateNames(new[] { "Intake", "BookStock", "RaiseClaim" }));
    }
}