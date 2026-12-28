using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed class SpeakerGenderEstimator(IAudioExtractor? extractor = null)
{
    private readonly IAudioExtractor _extractor = extractor ?? new FfmpegAudioExtractor();

    public static string? EstimateGenderFromSamples(ReadOnlySpan<float> samples, int sampleRateHz = 16000)
    {
        if (sampleRateHz < 640) return null;
        int window = (int)(sampleRateHz * 0.030), hop = (int)(sampleRateHz * 0.015);
        int minLag = (int)Math.Ceiling(sampleRateHz / 320.0), maxLag = sampleRateHz / 75;
        var pitches = new List<double>();
        for (int offset = 0; offset <= samples.Length - window; offset += hop)
        {
            var frame = samples.Slice(offset, window);
            double energy = 0, sum = 0;
            foreach (float sample in frame)
            {
                energy += sample * sample;
                sum += sample;
            }
            if (energy <= window * 0.015 * 0.015) continue;
            double mean = sum / window;

            double peak = 0;
            int bestLag = 0;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double cross = 0, left = 0, right = 0;
                for (int i = lag; i < window; i++)
                {
                    double a = frame[i - lag] - mean, b = frame[i] - mean;
                    cross += a * b;
                    left += a * a;
                    right += b * b;
                }
                if (left == 0 || right == 0) continue;
                double correlation = cross / Math.Sqrt(left * right);
                // Prefer the first period when a multiple fits the integer sample grid slightly better.
                if (correlation >= 0.55 && correlation > peak + 0.001)
                {
                    peak = correlation;
                    bestLag = lag;
                }
            }
            if (bestLag > 0) pitches.Add(sampleRateHz / (double)bestLag);
        }
        if (pitches.Count < 10) return null;
        pitches.Sort();
        double median = (pitches[(pitches.Count - 1) / 2] + pitches[pitches.Count / 2]) / 2;
        return median < 165 ? "M" : median >= 180 ? "F" : null;
    }

    public async Task<IReadOnlyDictionary<string, string>> EstimateGendersAsync(string audioPath,
        IReadOnlyList<TranslatedCue> cues, IReadOnlyList<AssignedSpeakerCue> assignments, CancellationToken ct = default)
    {
        const int rate = FfmpegAudioExtractor.TargetSampleRateHz;
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        var groups = cues.Zip(assignments).Where(x => !string.IsNullOrWhiteSpace(x.Second.SpeakerId))
            .GroupBy(x => x.Second.SpeakerId!, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bool hasClean = group.Any(x => x.Second.IsCleanReference);
                var pcm = new float[12 * rate];
                int count = 0;
                TimeSpan end = TimeSpan.Zero;
                foreach (var (cue, assignment) in group.OrderBy(x => x.First.Start))
                {
                    if (hasClean && !assignment.IsCleanReference) continue;
                    TimeSpan start = cue.Start > end ? cue.Start : end;
                    if (cue.End <= start) continue;
                    end = cue.End;
                    var duration = TimeSpan.FromSeconds(Math.Min((end - start).TotalSeconds, (pcm.Length - count) / (double)rate));
                    var slice = await _extractor.ExtractPcm16kMonoAsync(audioPath, start, duration, ct).ConfigureAwait(false);
                    int length = Math.Min(slice.Length, pcm.Length - count);
                    Array.Copy(slice, 0, pcm, count, length);
                    count += length;
                    if (count == pcm.Length) break;
                }
                ct.ThrowIfCancellationRequested();
                if (EstimateGenderFromSamples(pcm.AsSpan(0, count)) is { } hint) hints[group.Key] = hint;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* Optional hint. Keep the inline fallback for this speaker. */ }
        }
        return hints;
    }
}
