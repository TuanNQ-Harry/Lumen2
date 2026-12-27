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
    [InlineData("今天天气真不错")]
    [InlineData("我们一起去吧 yes")]
    [InlineData("Thanks for watching!")]
    [InlineData("Please subscribe to my channel.")]
    [InlineData("Ah!")]
    [InlineData("Ah! Ah! Ah!")]
    [InlineData("Ugh!")]
    [InlineData("Hmm.")]
    [InlineData("♪Ah~ah~ah~ah~ah~♪")]
    [InlineData("♫ How can I be sure? ♫")]
    [InlineData("(sighs softly)")]
    [InlineData("(loud music playing in background)")]
    [InlineData("(字幕君:测试)")]
    [InlineData("= The First Episode of The First Episode of The First Episode =")]
    [InlineData("=== Ending Banner ===")]
    [InlineData("中文字幕提供")]
    [InlineData("MING PAO CANADA // MING PAO TORONTO")]
    [InlineData("我们需要使用简体中文。")]
    public void IsHallucinationOrNoise_FiltersSfxSpamAndLoops(string? text)
    {
        SubtitleTextCleaner.CleanSegmentText(text).Should().BeNull();
    }

    [Fact]
    public void CleanSegmentText_UnwrapsMultiWordBracketedSpeechStripsDoubledQuotesAndFormatsDualSpeaker()
    {
        SubtitleTextCleaner.CleanSegmentText("[Qiu Yu, I don't think you're a man who resists]")
            .Should().Be("Qiu Yu, I don't think you're a man who resists");

        SubtitleTextCleaner.CleanSegmentText("(Sister, I've been waiting for you all evening.)")
            .Should().Be("Sister, I've been waiting for you all evening.");

        SubtitleTextCleaner.CleanSegmentText("\"\"My parents went out for work a month ago.\"\"")
            .Should().Be("My parents went out for work a month ago.");

        SubtitleTextCleaner.WrapEnglishBalanced("-I don't drink alcohol. -You can't drink what you want.", maxCharsPerLine: 42)
            .Should().Be(@"- I don't drink alcohol.\N- You can't drink what you want.");

        var cues = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Why don't you"),
            new(TimeSpan.FromSeconds(3.1), TimeSpan.FromSeconds(5), "take a look at this?"),
            new(TimeSpan.FromSeconds(5.1), TimeSpan.FromSeconds(7), "sure, let's check now.")
        };
        IReadOnlyList<TranslatedCue> normalized = SubtitleTextCleaner.FilterAndNormalizeCues(cues);
        normalized[0].EnglishText.Should().Be("Why don't you");
        normalized[1].EnglishText.Should().Be("take a look at this?");
        normalized[2].EnglishText.Should().Be("Sure, let's check now.");
    }

    [Fact]
    public void CleanSegmentText_NormalizesMandarinHomophoneMistranslations_AndSplitsOverlongMultiSentenceCues()
    {
        SubtitleTextCleaner.CleanSegmentText("Give me the oxygen in your body.")
            .Should().Be("Give me the yang energy in your body.");

        SubtitleTextCleaner.CleanSegmentText("As long as you lose the needle, you will die with no doubt.")
            .Should().Be("As long as you lose your chastity, you will die with no doubt.");

        SubtitleTextCleaner.CleanSegmentText("Only when you are washed by the golden leaves of Zhiyang")
            .Should().Be("Only when you are washed by the yang essence of Zhiyang");

        SubtitleTextCleaner.CleanSegmentText("So, little当妇, you will accompany me tonight.")
            .Should().Be("So, little vixen, you will accompany me tonight.");

        var overlong = new List<TranslatedCue>
        {
            new(
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(15),
                "Definitely, I agree with you. Xiao Feng, get ready because Li Ling'er will arrive in two days.")
        };

        IReadOnlyList<TranslatedCue> split = SubtitleTextCleaner.OptimizeTiming(overlong);
        split.Should().HaveCount(2);
        split[0].EnglishText.Should().Be("Definitely, I agree with you.");
        split[1].EnglishText.Should().Be("Xiao Feng, get ready because Li Ling'er will arrive in two days.");
        split[0].Start.Should().Be(TimeSpan.FromSeconds(10));
        split[1].End.Should().Be(TimeSpan.FromSeconds(15));
        split[0].End.Should().BeLessThanOrEqualTo(split[1].Start);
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
                @"{\an2\fs42\bord2\shad1\1c&H00FFFFFF&\3c&H000000&}Welcome home.");
            defaultDialogue.Should().NotStartWith("Dialogue:");

            string styledDialogue = SubtitleTextCleaner.FormatAssDialogueEvent(
                "Yellow line",
                fontSize: 48,
                subColor: "#FFFFFF00");
            styledDialogue.Should().Be(@"{\an2\fs48\bord2\shad1\1c&H0000FFFF&\3c&H000000&}Yellow line");

            string fontStyledDialogue = SubtitleTextCleaner.FormatAssDialogueEvent(
                "Custom font line",
                fontSize: 36,
                subColor: "#8000FFFF",
                subFontName: "Segoe {UI}\\Bold");
            fontStyledDialogue.Should().Contain(@"\1a&H7F&").And.Contain(@"\1c&H00FFFF00&");

            string topContrastDialogue = SubtitleTextCleaner.FormatAssDialogueEvent(
                "Top high contrast line",
                fontSize: 40,
                subColor: null,
                subFontName: null,
                topPosition: true,
                highContrastBacking: true);
            topContrastDialogue.Should().Contain(@"\p1").And.Contain(@"Top high contrast line");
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

    [Fact]
    public void FormatAssDialogueEvent_AppliesVerticalMarginPosOnlyWhenPositive()
    {
        string bottomOffset = SubtitleTextCleaner.FormatAssDialogueEvent(
            "Raised subtitle line",
            fontSize: 40,
            topPosition: false,
            subMarginVertical: 60,
            playResX: 1280,
            playResY: 720);
        bottomOffset.Should().Contain(@"\an2\pos(640,636)\fs40");

        string topPortraitOffset = SubtitleTextCleaner.FormatAssDialogueEvent(
            "Portrait top offset",
            fontSize: 38,
            topPosition: true,
            subMarginVertical: 80,
            playResX: 720,
            playResY: 1280);
        topPortraitOffset.Should().Contain(@"\an8\pos(360,104)\fs38");
    }

    [Fact]
    public void FormatAssDialogueEvent_UsesSeparateValidBackingEventSizedForThreeLines()
    {
        string output = SubtitleTextCleaner.FormatAssDialogueEvent(
            "one two three four five six seven eight nine ten eleven twelve",
            fontSize: 40,
            maxCharsPerLine: 24,
            highContrastBacking: true,
            playResX: 1280,
            playResY: 720);

        output.Should().NotContain(@"\1c&H80000000&");
        output.Should().Contain(@"\1c&H000000&\1a&H66&");
        output.Should().Contain("\n");
        output.IndexOf(@"\p1", StringComparison.Ordinal).Should().BeLessThan(output.IndexOf("\n", StringComparison.Ordinal));
        output.Split('\n')[1].Should().NotContain(@"\p1");
        output.Split('\n')[0].Should().Contain("l 0 166");
    }

    [Theory]
    [InlineData(1, "\\an8\\pos(640,7)")]
    [InlineData(50, "\\an8\\pos(640,360)")]
    [InlineData(100, "\\an2\\pos(640,716)")]
    public void FormatAssDialogueEvent_PercentagePositionUsesClippedSafeAnchorAndAlignedBacking(int percent, string expectedTextPosition)
    {
        string output = SubtitleTextCleaner.FormatAssDialogueEvent(
            "Positioned subtitle",
            fontSize: 42,
            highContrastBacking: true,
            playResX: 1280,
            playResY: 720,
            verticalPositionPercent: percent);

        output.Should().Contain(expectedTextPosition);
        output.Should().NotContain(@"\1c&H80000000&");
        output.Split('\n').Should().HaveCount(2);
        output.Split('\n')[1].Should().Contain("Positioned subtitle");
    }
}
