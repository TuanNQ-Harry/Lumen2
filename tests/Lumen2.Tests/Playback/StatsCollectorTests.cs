using System.Globalization;
using FluentAssertions;
using Lumen2.Playback;

namespace Lumen2.Tests.Playback;

public sealed class StatsCollectorTests
{
    [Fact]
    public void Constructor_NullPlayer_ThrowsArgumentNullException()
    {
        Action act = () => _ = new StatsCollector(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void GetStats_UninitializedPlayer_ReturnsDefaults()
    {
        using var player = new MpvPlayer();
        var collector = new StatsCollector(player);

        Dictionary<string, string> stats = collector.GetStats();

        stats["Decoder"].Should().Be("N/A");
        stats["HW Decode"].Should().Be("Unknown");
        stats["Video"].Should().Be("0x0 N/A");
        stats["FPS"].Should().Be("0.0");
        stats["Dropped Frames"].Should().Be("0");
        stats["Audio"].Should().Be("N/A 0Hz 0ch");
        stats["Render API"].Should().Be("D3D11");
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void BuildStatsDictionary_UsesInvariantCultureRegardlessOfThreadCulture(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            Dictionary<string, string> stats = StatsCollector.BuildStatsDictionary(
                decoderInUse: "h264",
                hwdecCurrent: "d3d11va",
                videoWidth: 1920,
                videoHeight: 1080,
                videoFormat: "nv12",
                fps: 23.976,
                droppedFrames: 12,
                audioCodec: "aac",
                audioSampleRate: 48000,
                audioChannels: 2);

            stats["Decoder"].Should().Be("h264");
            stats["HW Decode"].Should().Be("d3d11va");
            stats["Video"].Should().Be("1920x1080 nv12");
            stats["FPS"].Should().Be("24.0");
            stats["Dropped Frames"].Should().Be("12");
            stats["Audio"].Should().Be("aac 48000Hz 2ch");
            stats["Render API"].Should().Be("D3D11");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void BuildStatsDictionary_NonFiniteFps_FallsBackToZero(double nonFiniteFps)
    {
        Dictionary<string, string> stats = StatsCollector.BuildStatsDictionary(
            decoderInUse: "hevc",
            hwdecCurrent: "d3d11va",
            videoWidth: 3840,
            videoHeight: 2160,
            videoFormat: "p010",
            fps: nonFiniteFps,
            droppedFrames: 0,
            audioCodec: "opus",
            audioSampleRate: 48000,
            audioChannels: 2);

        stats["FPS"].Should().Be("0.0");
    }
}
