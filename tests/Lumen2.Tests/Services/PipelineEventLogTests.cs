using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class PipelineEventLogTests
{
    [Fact]
    public void Add_EnforcesRingBufferCapInChronologicalOrder()
    {
        var log = new PipelineEventLog(maxEntries: 3);

        log.Add("Stage", "Info", "one");
        log.Add("Stage", "Info", "two");
        log.Add("Stage", "Info", "three");
        log.Add("Stage", "Info", "four");

        log.GetSnapshot().Select(entry => entry.Message).Should().Equal("two", "three", "four");
    }

    [Fact]
    public void Redact_RemovesConfiguredAndBuiltInTokensWithoutChangingNormalText()
    {
        string configuredSecret = "configured" + "-secret-value";
        string googleToken = "AIza" + new string('A', 16);
        string aqToken = "AQ." + new string('B', 16);
        string openAiToken = "sk-" + new string('C', 16);
        var log = new PipelineEventLog(10, () => [configuredSecret]);

        log.Add(
            "Stage",
            "Info",
            $"normal words remain intact; {configuredSecret}; Bearer bearer-test-token; " +
            $"x-goog-api-key: google-test-key-123; {googleToken}; {aqToken}; {openAiToken}");

        var message = log.GetSnapshot().Single().Message;
        message.Should().Contain("normal words remain intact");
        message.Should().NotContain(configuredSecret);
        message.Should().NotContain(googleToken);
        message.Should().NotContain(aqToken);
        message.Should().NotContain(openAiToken);
        message.Should().NotContain("bearer-test-token");
        message.Should().NotContain("google-test-key-123");
        message.Should().Contain("[REDACTED]");

        PipelineEventLog.Redact("short words abc remain", ["", "x", "abc"])
            .Should().Be("short words abc remain");
    }

    [Fact]
    public void Clear_ResetsEntriesAndRaisesChanged()
    {
        var log = new PipelineEventLog();
        int changedCount = 0;
        log.Changed += () => changedCount++;

        log.Add("Stage", "Info", "message");
        log.Clear();

        changedCount.Should().Be(2);
        log.GetSnapshot().Should().BeEmpty();
        log.FormatAsText().Should().BeEmpty();
    }

    [Fact]
    public void FormatAsText_ContainsTimestampedCopyReadyLines()
    {
        var log = new PipelineEventLog();
        log.Add("Translator", "Warning", "fallback selected");

        var text = log.FormatAsText();

        text.Should().Contain("[Translator] Warning: fallback selected");
        text.Should().MatchRegex(@"\d{4}-\d{2}-\d{2}T.*\[Translator\]");
    }
}
