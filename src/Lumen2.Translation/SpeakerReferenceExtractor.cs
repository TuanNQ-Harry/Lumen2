using System.Diagnostics;
using System.Globalization;
using System.Text;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed record SpeakerReferenceClip(string SpeakerId, string WavPath, string TranscriptPath, double DurationSeconds);

public sealed class SpeakerReferenceExtractor
{
    public static IReadOnlyList<TranslatedCue> SelectBestReferenceCues(IReadOnlyList<TranslatedCue> cues, IReadOnlyList<AssignedSpeakerCue> assignments, string speakerId, double minTotalSeconds = 5.0, double maxTotalSeconds = 10.0)
    {
        ArgumentNullException.ThrowIfNull(cues); ArgumentNullException.ThrowIfNull(assignments);
        if (cues.Count != assignments.Count || string.IsNullOrWhiteSpace(speakerId)) return Array.Empty<TranslatedCue>();
        var candidates = cues.Select((cue, i) => (cue, assignment: assignments[i]))
            .Where(x => x.assignment.IsCleanReference && string.Equals(x.assignment.SpeakerId, speakerId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(x.cue.SourceText) && !string.IsNullOrWhiteSpace(x.cue.EnglishText) &&
                        x.cue.Duration.TotalSeconds is >= 0.8 and <= 10.0)
            .OrderBy(x => Math.Abs(x.cue.Duration.TotalSeconds - 7.0)).ThenByDescending(x => x.cue.Duration).ThenBy(x => x.cue.Start).ToArray();
        if (candidates.Length == 0) return Array.Empty<TranslatedCue>();
        var selected = new List<TranslatedCue>(); double total = 0;
        foreach (var item in candidates)
        {
            if (total + item.cue.Duration.TotalSeconds > maxTotalSeconds) continue;
            selected.Add(item.cue); total += item.cue.Duration.TotalSeconds;
            if (total >= minTotalSeconds) break;
        }
        return total >= minTotalSeconds ? selected.OrderBy(c => c.Start).ToArray() : Array.Empty<TranslatedCue>();
    }

    public async Task<IReadOnlyDictionary<string, SpeakerReferenceClip>> ExtractReferencesAsync(string sourceAudioPath, string refsDirectory, IReadOnlyList<TranslatedCue> cues, IReadOnlyList<AssignedSpeakerCue> assignments, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAudioPath); ArgumentException.ThrowIfNullOrWhiteSpace(refsDirectory);
        Directory.CreateDirectory(refsDirectory);
        var output = new Dictionary<string, SpeakerReferenceClip>(StringComparer.Ordinal);
        var speakers = cues.Select((cue, i) => i < assignments.Count ? assignments[i].SpeakerId : cue.SpeakerId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (string? speakerValue in speakers)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(speakerValue)) continue;
            string speaker = speakerValue;
            var selected = SelectBestReferenceCues(cues, assignments, speaker);
            if (selected.Count == 0) continue;
            string safe = SanitizeSpeakerId(speaker);
            string wav = Path.Combine(refsDirectory, safe + ".wav"), txt = Path.Combine(refsDirectory, safe + ".txt");
            string tempWav = wav + ".tmp", tempTxt = txt + ".tmp";
            try
            {
                string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
                if (ffmpeg is null) continue;
                var args = new List<string> { "-y", "-v", "error" };
                foreach (var cue in selected) { args.Add("-ss"); args.Add(cue.Start.TotalSeconds.ToString(CultureInfo.InvariantCulture)); args.Add("-to"); args.Add(cue.End.TotalSeconds.ToString(CultureInfo.InvariantCulture)); args.Add("-i"); args.Add(sourceAudioPath); }
                string filter = string.Concat(Enumerable.Range(0, selected.Count).Select(i => $"[{i}:a]")) + $"concat=n={selected.Count}:v=0:a=1[a]";
                args.AddRange(new[] { "-filter_complex", filter, "-map", "[a]", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", tempWav });
                using var process = new Process { StartInfo = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true } };
                foreach (string arg in args) process.StartInfo.ArgumentList.Add(arg);
                if (!process.Start()) continue;
                Task<string> error = process.StandardError.ReadToEndAsync(ct); _ = process.StandardOutput.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct).ConfigureAwait(false); string errorText = await error.ConfigureAwait(false);
                if (process.ExitCode != 0 || !File.Exists(tempWav) || new FileInfo(tempWav).Length == 0) continue;
                File.WriteAllText(tempTxt, string.Join(Environment.NewLine, selected.Select(c => c.SourceText!.Trim())), new UTF8Encoding(false));
                File.Move(tempWav, wav, true); File.Move(tempTxt, txt, true);
                double duration = AudioDurationProbe.MeasureDuration(wav).TotalSeconds;
                output[speaker] = new SpeakerReferenceClip(speaker, wav, txt, duration);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally { TryDelete(tempWav); TryDelete(tempTxt); }
        }
        return output;
    }

    private static string SanitizeSpeakerId(string value)
    {
        var chars = value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return new string(chars).Trim('_') is { Length: > 0 } clean ? clean : "speaker";
    }
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
}
