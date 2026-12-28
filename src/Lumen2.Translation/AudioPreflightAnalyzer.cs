using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Lumen2.Translation;

/// <summary>Read-only loudness guidance produced from short FFmpeg samples.</summary>
public sealed record AudioPreflightProfile(
    double MeanVolumeDb,
    double MaxVolumeDb,
    bool IsQuiet,
    bool IsNearClipping,
    double RecommendedDuckFactor,
    double RecommendedSpeechBoostGainDb);

/// <summary>Samples media audio with FFmpeg's volume detector before playback.</summary>
public sealed class AudioPreflightAnalyzer
{
    private static readonly Regex MeanPattern = new(@"mean_volume:\s*(?<value>-?(?:\d+(?:\.\d+)?|inf))\s*dB", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MaxPattern = new(@"max_volume:\s*(?<value>-?(?:\d+(?:\.\d+)?|inf))\s*dB", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Parses FFmpeg volumedetect output, returning <see langword="null"/> when incomplete.</summary>
    public static AudioPreflightProfile? ParseVolumeDetect(string stderr)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        Match mean = MeanPattern.Match(stderr);
        Match max = MaxPattern.Match(stderr);
        if (!mean.Success || !max.Success || !TryParseDb(mean.Groups["value"].Value, out double meanDb) || !TryParseDb(max.Groups["value"].Value, out double maxDb)) return null;
        bool quiet = meanDb <= -26.0;
        bool clipping = maxDb >= -0.5;
        double duck = meanDb >= -14.0 || clipping ? 0.10 : quiet ? 0.22 : 0.15;
        double boost = quiet ? 6.0 : clipping ? -3.0 : 0.0;
        return new AudioPreflightProfile(meanDb, maxDb, quiet, clipping, duck, boost);
    }

    /// <summary>Converts decibels to a linear amplitude gain.</summary>
    public static double DbToLinearGain(double db) => Math.Pow(10.0, db / 20.0);

    /// <summary>Analyzes up to three short windows of a media file without changing its audio.</summary>
    public async Task<AudioPreflightProfile?> AnalyzeAsync(string mediaPath, TimeSpan duration, CancellationToken ct = default)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
            if (duration <= TimeSpan.Zero) return null;
            string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
            if (ffmpeg is null) return null;
            var profiles = new List<AudioPreflightProfile>();
            foreach (double fraction in new[] { 0.20, 0.50, 0.80 })
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan start = TimeSpan.FromSeconds(Math.Max(0, duration.TotalSeconds * fraction - 5));
                AudioPreflightProfile? profile = await AnalyzeWindowAsync(ffmpeg, mediaPath, start, TimeSpan.FromSeconds(Math.Min(10, Math.Max(1, duration.TotalSeconds))), ct).ConfigureAwait(false);
                if (profile is not null) profiles.Add(profile);
            }
            if (profiles.Count == 0) return null;
            double mean = profiles.Average(p => p.MeanVolumeDb);
            double max = profiles.Max(p => p.MaxVolumeDb);
            return ParseVolumeDetect($"mean_volume: {mean.ToString(CultureInfo.InvariantCulture)} dB\nmax_volume: {max.ToString(CultureInfo.InvariantCulture)} dB");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception) { return null; }
    }

    private static bool TryParseDb(string value, out double result)
    {
        if (value.Equals("inf", StringComparison.OrdinalIgnoreCase)) { result = double.NegativeInfinity; return true; }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static async Task<AudioPreflightProfile?> AnalyzeWindowAsync(string ffmpeg, string mediaPath, TimeSpan start, TimeSpan duration, CancellationToken callerToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        linked.CancelAfter(TimeSpan.FromSeconds(10));
        var info = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("-nostdin"); info.ArgumentList.Add("-v"); info.ArgumentList.Add("info"); info.ArgumentList.Add("-ss"); info.ArgumentList.Add(start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        info.ArgumentList.Add("-t"); info.ArgumentList.Add(duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)); info.ArgumentList.Add("-i"); info.ArgumentList.Add(mediaPath); info.ArgumentList.Add("-af"); info.ArgumentList.Add("volumedetect"); info.ArgumentList.Add("-f"); info.ArgumentList.Add("null"); info.ArgumentList.Add("-");
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start()) return null;
        try
        {
            Task<string> stderr = process.StandardError.ReadToEndAsync(linked.Token);
            _ = process.StandardOutput.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? ParseVolumeDetect(await stderr.ConfigureAwait(false)) : null;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }
}
