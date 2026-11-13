using System.Globalization;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class SubtitleTextCleanerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    [InlineData("<|nospeech|>")]
    [InlineData("...")]
    [InlineData("♪ ♫")]
    [InlineData("[Music]")]
    [InlineData("(applause)")]
    [InlineData("【音乐】")]
    [InlineData("（笑声）")]
    [InlineData("*sighs*")]
    [InlineData("请不吝点赞 订阅 转发")]
    [InlineData("打赏支持明镜")]
    [InlineData("Subtitles by Amara.org")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("no no no no")]
    [InlineData("I think I think I think I think")]
    [InlineData("supercalifragilisticexpialidociousmorechars")]
    public void IsHallucinationOrNoise_FiltersSfxSpamAndLoops(string? text)
    {
        SubtitleTextCleaner.CleanSegmentText(text).Should().BeNull();
    }

    [Fact]
    public void CleanSegmentText_DropsConsecutiveDuplicateLines_AndPreservesValidDialogue()
    {
        SubtitleTextCleaner.CleanSegmentText("  Hello   world!  ")
            .Should().Be("Hello world!");

        SubtitleTextCleaner.CleanSegmentText("hello world", previousText: "Hello world!")
            .Should().BeNull();

        SubtitleTextCleaner.CleanSegmentText("How are you today?", previousText: "Hello world!")
            .Should().Be("How are you today?");
    }

    [Fact]
    public void WrapEnglishBalanced_BalancesIntoAtMostTwoLinesWithAssBreak()
    {
        string shortLine = SubtitleTextCleaner.WrapEnglishBalanced("Good morning everyone.");
        shortLine.Should().Be("Good morning everyone.");
        shortLine.Should().NotContain(@"\N");

        string twoLine = SubtitleTextCleaner.WrapEnglishBalanced(
            "We need to leave before the storm arrives tonight.");
        string[] parts = twoLine.Split(@"\N");
        parts.Should().HaveCount(2);
        parts[0].Length.Should().BeLessThanOrEqualTo(42);
        parts[1].Length.Should().BeLessThanOrEqualTo(42);
        Math.Abs(parts[0].Length - parts[1].Length).Should().BeLessThanOrEqualTo(12);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void FormatAssDialogueEvent_EscapesSpecialCharsAndUsesInvariantFormatting(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            string escaped = SubtitleTextCleaner.EscapeAssText(@"Check {braces} and C:\New");
            escaped.Should().Be(@"Check \{braces\} and C:\\New");

            string defaultDialogue = SubtitleTextCleaner.FormatAssDialogueEvent("Welcome home.");
            defaultDialogue.Should().Be(
                @"Dialogue: 0,0:00:00.00,9:59:59.00,Default,,0,0,0,,{\an2\fs42\bord2\shad1\1c&H00FFFFFF&\3c&H80000000&}Welcome home.");

            string styledDialogue = SubtitleTextCleaner.FormatAssDialogueEvent(
                "Yellow line",
                fontSize: 48,
                subColor: "#FFFFFF00");
            styledDialogue.Should().Contain(@"{\an2\fs48\bord2\shad1\1c&H0000FFFF&\3c&H80000000&}Yellow line");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void OptimizeTiming_ExtendsThreeQuartersAcrossSmallGapsAndClampsMinimumWithoutOverlap()
    {
        var cues = new List<TranslatedCue>
        {
            // Gap to cue 2 is 800ms (< 1000ms) -> extend end by 3/4 * 800ms = 600ms (to 2.6s)
            new(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(2.0), "First line"),
            // Duration is 200ms (< 600ms), gap to cue 3 is 1500ms (>= 1000ms) -> clamp to 600ms (end = 3.4s)
            new(TimeSpan.FromSeconds(2.8), TimeSpan.FromSeconds(3.0), "Short line"),
            // Duration is 200ms, gap to cue 4 is 150ms -> cannot exceed cue 4 start (4.65s)
            new(TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(4.7), "Tight line"),
            // Last cue duration 300ms -> extends to minimum 600ms (end = 5.45s)
            new(TimeSpan.FromSeconds(4.85), TimeSpan.FromSeconds(5.15), "Final line")
        };

        IReadOnlyList<TranslatedCue> optimized = SubtitleTextCleaner.OptimizeTiming(cues);

        optimized.Should().HaveCount(4);
        optimized[0].End.Should().Be(TimeSpan.FromSeconds(2.6));
        optimized[1].End.Should().Be(TimeSpan.FromSeconds(3.4));
        optimized[2].End.Should().Be(TimeSpan.FromSeconds(4.85));
        optimized[3].Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(600));

        for (int i = 0; i < optimized.Count - 1; i++)
        {
            optimized[i].End.Should().BeLessThanOrEqualTo(optimized[i + 1].Start);
            optimized[i].Duration.Should().BeGreaterThan(TimeSpan.Zero);
        }
    }
}
