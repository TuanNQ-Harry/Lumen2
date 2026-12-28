using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class DubDurationEstimatorTests
{
    [Fact]
    public void EstimatesLanguageRatesAndMinimums()
    {
        DubDurationEstimator.EstimateSeconds("xin chào bạn", "vi").Should().BeApproximately(3 / 4.2, 0.001);
        DubDurationEstimator.EstimateSeconds("hello world", "en").Should().BeApproximately(2 / 2.6, 0.001);
        DubDurationEstimator.EstimateSeconds("你好世界", "zh").Should().BeApproximately(4 / 4.5, 0.001);
        DubDurationEstimator.EstimateSeconds("(laughs)", "en").Should().Be(0.0);
        DubDurationEstimator.EstimateSeconds("   ", "en").Should().Be(0.0);
    }

    [Fact]
    public void PunctuationAddsPausesAndBudgetUsesTolerance()
    {
        DubDurationEstimator.EstimateSeconds("one, two!", "en").Should().BeGreaterThan(DubDurationEstimator.EstimateSeconds("one two", "en"));
        DubDurationEstimator.ExceedsSlotBudget("one two three four five", "en", 1.0, 1.0, 1.05).Should().BeTrue();
        DubDurationEstimator.ExceedsSlotBudget("one", "en", 1.0, 1.0, 1.05).Should().BeFalse();
    }
}
