using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace Lumen2.Translation;

/// <summary>Reads audio duration without retaining file handles or invoking a subprocess when possible.</summary>
public static class AudioDurationProbe
{
    public static TimeSpan MeasureDuration(string audioPath, TimeSpan fallback = default)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return fallback;
        try
        {
            string fullPath = Path.GetFullPath(audioPath);
            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length <= 0) return fallback;
            TimeSpan duration = TryReadWav(fullPath);
            if (duration > TimeSpan.Zero) return duration;
            duration = TryReadMp3(fullPath);
            if (duration > TimeSpan.Zero) return duration;
            duration = TryReadWithFfprobe(fullPath);
            return duration > TimeSpan.Zero ? duration : fallback;
        }
        catch { return fallback; }
    }

    private static TimeSpan TryReadWav(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (stream.Read(header) != header.Length || !header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8)) return TimeSpan.Zero;
        long byteRate = 0, dataSize = 0;
        bool haveData = false;
        Span<byte> chunk = stackalloc byte[8];
        byte[] fmt = new byte[12];
        while (stream.Position + chunk.Length <= stream.Length)
        {
            if (stream.Read(chunk) != chunk.Length) break;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (size > stream.Length - stream.Position) break;
            long start = stream.Position;
            if (chunk[..4].SequenceEqual("fmt "u8) && size >= 12)
            {
                if (stream.Read(fmt) == fmt.Length) byteRate = BinaryPrimitives.ReadUInt32LittleEndian(fmt[8..]);
            }
            else if (chunk[..4].SequenceEqual("data"u8)) { dataSize = size; haveData = true; }
            stream.Position = start + size + (size & 1);
        }
        return byteRate > 0 && haveData && dataSize > 0 ? TimeSpan.FromSeconds(dataSize / (double)byteRate) : TimeSpan.Zero;
    }

    private static TimeSpan TryReadMp3(string path)
    {
        using var stream = File.OpenRead(path);
        long fileLength = stream.Length;
        long start = 0;
        Span<byte> id3 = stackalloc byte[10];
        if (stream.Read(id3) == id3.Length && id3[..3].SequenceEqual("ID3"u8))
        {
            int tagSize = ((id3[6] & 0x7f) << 21) | ((id3[7] & 0x7f) << 14) | ((id3[8] & 0x7f) << 7) | (id3[9] & 0x7f);
            start = 10L + tagSize + ((id3[5] & 0x10) != 0 ? 10 : 0);
        }
        stream.Position = start;
        Span<byte> frame = stackalloc byte[4];
        while (stream.Position + 4 <= fileLength)
        {
            long frameStart = stream.Position;
            if (stream.Read(frame) != 4) break;
            if (frame[0] != 0xff || (frame[1] & 0xe0) != 0xe0) { stream.Position = frameStart + 1; continue; }
            int version = (frame[1] >> 3) & 3, layer = (frame[1] >> 1) & 3, bitrateIndex = (frame[2] >> 4) & 15, rateIndex = (frame[2] >> 2) & 3;
            if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3) { stream.Position = frameStart + 1; continue; }
            int[,] bitrates = { { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 }, { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0 } };
            int bitrateKbps = bitrates[version == 3 ? 0 : 1, bitrateIndex];
            int[] rates = version switch { 3 => new[] { 44100, 48000, 32000 }, 2 => new[] { 22050, 24000, 16000 }, _ => new[] { 11025, 12000, 8000 } };
            int sampleRate = rates[rateIndex];
            if (bitrateKbps <= 0 || sampleRate <= 0) return TimeSpan.Zero;
            int samplesPerFrame = layer == 3 ? 384 : (version == 3 ? 1152 : 576);
            int channelMode = (frame[3] >> 6) & 3;
            int sideInfo = version == 3 ? (channelMode == 3 ? 17 : 32) : (channelMode == 3 ? 9 : 17);
            long infoOffset = frameStart + 4 + sideInfo;
            if (infoOffset + 16 <= fileLength)
            {
                stream.Position = infoOffset;
                byte[] marker = new byte[4]; stream.ReadExactly(marker);
                if (marker.AsSpan().SequenceEqual("Xing"u8) || marker.AsSpan().SequenceEqual("Info"u8))
                {
                    Span<byte> xing = stackalloc byte[12];
                    if (stream.Read(xing) == xing.Length && (BinaryPrimitives.ReadUInt32BigEndian(xing[..4]) & 1) != 0)
                    { long frames = BinaryPrimitives.ReadUInt32BigEndian(xing[4..]); if (frames > 0) return TimeSpan.FromSeconds(frames * (double)samplesPerFrame / sampleRate); }
                }
            }
            long vbriOffset = frameStart + 4 + 32;
            if (vbriOffset + 18 <= fileLength)
            {
                stream.Position = vbriOffset; byte[] marker = new byte[4]; stream.ReadExactly(marker);
                if (marker.AsSpan().SequenceEqual("VBRI"u8))
                { stream.Position += 10; Span<byte> count = stackalloc byte[4]; if (stream.Read(count) == 4) { long frames = BinaryPrimitives.ReadUInt32BigEndian(count); if (frames > 0) return TimeSpan.FromSeconds(frames * (double)samplesPerFrame / sampleRate); } }
            }
            double seconds = Math.Max(0, fileLength - frameStart) * 8.0 / (bitrateKbps * 1000.0);
            return seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
        }
        return TimeSpan.Zero;
    }

    private static TimeSpan TryReadWithFfprobe(string path)
    {
        string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
        string? ffprobe = ffmpeg is null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty, "ffprobe.exe");
        if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe)) return TimeSpan.Zero;
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = ffprobe, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (string arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path }) process.StartInfo.ArgumentList.Add(arg);
        if (!process.Start()) return TimeSpan.Zero;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        _ = stderr.GetAwaiter().GetResult();
        string text = stdout.GetAwaiter().GetResult().Trim();
        return process.ExitCode == 0 && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
    }
}
