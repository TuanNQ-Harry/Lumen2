using System.Globalization;
using System.IO;
using Lumen2.App.Helpers;
using Lumen2.Core;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.App.ViewModels;

/// <summary>Displays technical and filesystem metadata for a single media item.</summary>
public sealed class MediaInfoViewModel : ViewModelBase
{
    private readonly PlaylistItem _item;
    private readonly MediaProbeService? _probeService;
    private string _durationText;
    private string _resolutionText;
    private string _fileSizeText;
    private string _modifiedText;
    private bool _isProbing;

    /// <summary>Creates a metadata ViewModel for <paramref name="item"/>.</summary>
    public MediaInfoViewModel(
        PlaylistItem item,
        MediaProbeService? probeService = null,
        IReadOnlyDictionary<string, string>? livePlaybackStats = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        _item = item;
        _probeService = probeService;
        _durationText = DisplayFormatHelper.FormatDuration(item.Duration);
        _resolutionText = DisplayFormatHelper.FormatResolution(item.PixelWidth, item.PixelHeight, "Unknown");
        _fileSizeText = FormatSizeOrFallback(item.FileSize);
        _modifiedText = FormatModifiedTimestamp(item.FilePath);

        if (livePlaybackStats is { Count: > 0 })
        {
            HasLiveStats = true;
            string dec = livePlaybackStats.GetValueOrDefault("Decoder", "N/A");
            string hw = livePlaybackStats.GetValueOrDefault("HW Decode", "Unknown");
            LiveDecoderText = $"{dec} (HW: {hw})";
            LiveVideoStreamText = livePlaybackStats.GetValueOrDefault("Video", "N/A");
            string fps = livePlaybackStats.GetValueOrDefault("FPS", "0.0");
            string drops = livePlaybackStats.GetValueOrDefault("Dropped Frames", "0");
            LiveFpsDropsText = $"{fps} FPS (Dropped: {drops})";
            string audio = livePlaybackStats.GetValueOrDefault("Audio", "N/A");
            string api = livePlaybackStats.GetValueOrDefault("Render API", "D3D11");
            LiveAudioRenderText = $"{audio} • {api}";
        }
    }

    /// <summary>True when live playback telemetry from <see cref="Playback.StatsCollector"/> is available.</summary>
    public bool HasLiveStats { get; }

    /// <summary>Active video decoder and hardware decode mode.</summary>
    public string LiveDecoderText { get; } = string.Empty;

    /// <summary>Active video frame dimensions and pixel format.</summary>
    public string LiveVideoStreamText { get; } = string.Empty;

    /// <summary>Active display/container frame rate and dropped frame count.</summary>
    public string LiveFpsDropsText { get; } = string.Empty;

    /// <summary>Active audio stream parameters and render API.</summary>
    public string LiveAudioRenderText { get; } = string.Empty;

    /// <summary>File name without directory.</summary>
    public string FileName => _item.FileName;

    /// <summary>Full path to the media file.</summary>
    public string FilePath => _item.FilePath;

    /// <summary>Parent folder path.</summary>
    public string FolderPath => _item.FolderPath;

    /// <summary>Detected media category.</summary>
    public string MediaTypeText => _item.Type.ToString();

    /// <summary>Formatted media duration.</summary>
    public string DurationText
    {
        get => _durationText;
        private set => SetField(ref _durationText, value);
    }

    /// <summary>Formatted pixel dimensions.</summary>
    public string ResolutionText
    {
        get => _resolutionText;
        private set => SetField(ref _resolutionText, value);
    }

    /// <summary>Formatted file size.</summary>
    public string FileSizeText
    {
        get => _fileSizeText;
        private set => SetField(ref _fileSizeText, value);
    }

    /// <summary>Formatted modification timestamp.</summary>
    public string ModifiedText
    {
        get => _modifiedText;
        private set => SetField(ref _modifiedText, value);
    }

    /// <summary>True while background media probing is in progress.</summary>
    public bool IsProbing
    {
        get => _isProbing;
        private set => SetField(ref _isProbing, value);
    }

    /// <summary>Probes missing resolution or duration fields lazily on demand.</summary>
    public async Task EnsureProbedAsync(CancellationToken ct = default)
    {
        if (_probeService is null || !File.Exists(_item.FilePath))
        {
            return;
        }

        var needsProbe = (_item.PixelWidth is not > 0 || _item.PixelHeight is not > 0) ||
                         (_item.Type is MediaType.Video or MediaType.Audio && _item.Duration is not > 0);
        if (!needsProbe)
        {
            return;
        }

        IsProbing = true;
        try
        {
            await _probeService.ProbeBatchAsync([_item], ct).ConfigureAwait(true);
            DurationText = DisplayFormatHelper.FormatDuration(_item.Duration);
            ResolutionText = DisplayFormatHelper.FormatResolution(_item.PixelWidth, _item.PixelHeight, "Unknown");
            FileSizeText = FormatSizeOrFallback(_item.FileSize);
            ModifiedText = FormatModifiedTimestamp(_item.FilePath);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsProbing = false;
        }
    }

    private static string FormatSizeOrFallback(long bytes)
    {
        var formatted = FormatHelpers.FormatSize(bytes);
        return string.IsNullOrEmpty(formatted) ? "Unknown" : formatted;
    }

    private static string FormatModifiedTimestamp(string filePath)
    {
        try
        {
            return File.Exists(filePath)
                ? File.GetLastWriteTime(filePath).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : "Unknown";
        }
        catch (Exception)
        {
            return "Unknown";
        }
    }
}
