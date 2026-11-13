using System.Globalization;

namespace Lumen2.Playback;

/// <summary>
/// Collects playback statistics from <see cref="MpvPlayer"/> for the stats overlay.
/// </summary>
public sealed class StatsCollector
{
    private readonly MpvPlayer _player;

    /// <summary>Creates a statistics collector backed by <paramref name="player"/>.</summary>
    public StatsCollector(MpvPlayer player)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
    }

    public string DecoderInUse => _player.GetPropertyString("video-codec") ?? "N/A";
    public string HwdecCurrent => _player.GetPropertyString("hwdec-current") ?? "Unknown";
    public long DroppedFrames => _player.GetPropertyLong("decoder-frame-drop-count") ?? 0;
    public double Fps => _player.GetPropertyDouble("estimated-vf-fps") ?? 0;
    public string VideoFormat => _player.GetPropertyString("video-format") ?? "N/A";
    public int VideoWidth => (int)(_player.GetPropertyLong("width") ?? 0);
    public int VideoHeight => (int)(_player.GetPropertyLong("height") ?? 0);
    public string AudioCodec => _player.GetPropertyString("audio-codec-name") ?? "N/A";
    public int AudioSampleRate => (int)(_player.GetPropertyLong("audio-params/samplerate") ?? 0);
    public int AudioChannels => (int)(_player.GetPropertyLong("audio-params/channel-count") ?? 0);

    /// <summary>
    /// Builds a formatted dictionary of playback statistics using <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public Dictionary<string, string> GetStats() =>
        BuildStatsDictionary(
            DecoderInUse,
            HwdecCurrent,
            VideoWidth,
            VideoHeight,
            VideoFormat,
            Fps,
            DroppedFrames,
            AudioCodec,
            AudioSampleRate,
            AudioChannels);

    /// <summary>
    /// Formats a stats dictionary cleanly with <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public static Dictionary<string, string> BuildStatsDictionary(
        string decoderInUse,
        string hwdecCurrent,
        int videoWidth,
        int videoHeight,
        string videoFormat,
        double fps,
        long droppedFrames,
        string audioCodec,
        int audioSampleRate,
        int audioChannels)
    {
        double safeFps = double.IsFinite(fps) ? fps : 0.0;

        return new Dictionary<string, string>
        {
            ["Decoder"] = decoderInUse,
            ["HW Decode"] = hwdecCurrent,
            ["Video"] = string.Create(CultureInfo.InvariantCulture, $"{videoWidth}x{videoHeight} {videoFormat}"),
            ["FPS"] = safeFps.ToString("F1", CultureInfo.InvariantCulture),
            ["Dropped Frames"] = droppedFrames.ToString(CultureInfo.InvariantCulture),
            ["Audio"] = string.Create(CultureInfo.InvariantCulture, $"{audioCodec} {audioSampleRate}Hz {audioChannels}ch"),
            ["Render API"] = "D3D11",
        };
    }
}
