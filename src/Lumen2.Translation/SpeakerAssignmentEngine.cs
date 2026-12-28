using Lumen2.Core.Models;

namespace Lumen2.Translation;

public readonly record struct SpeakerTurn(double StartSeconds, double EndSeconds, string SpeakerId);
public readonly record struct AssignedSpeakerCue(string? SpeakerId, double CoverageRatio, bool IsCleanReference);

public static class SpeakerAssignmentEngine
{
    public static IReadOnlyList<SpeakerTurn> NormalizeTurns(IReadOnlyList<SpeakerTurn> turns, double maxMergeGapSeconds = 0.30, double minTurnDurationSeconds = 0.20)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var sorted = turns.Where(t => t.EndSeconds > t.StartSeconds && !string.IsNullOrWhiteSpace(t.SpeakerId))
            .OrderBy(t => t.StartSeconds).ThenBy(t => t.EndSeconds).ToArray();
        var result = new List<SpeakerTurn>(sorted.Length);
        foreach (var turn in sorted)
        {
            if (result.Count > 0)
            {
                var previous = result[^1];
                if (string.Equals(previous.SpeakerId, turn.SpeakerId, StringComparison.Ordinal) && turn.StartSeconds - previous.EndSeconds <= maxMergeGapSeconds)
                {
                    result[^1] = previous with { EndSeconds = Math.Max(previous.EndSeconds, turn.EndSeconds) };
                    continue;
                }
            }
            result.Add(turn);
        }
        return result.Where(t => t.EndSeconds - t.StartSeconds >= minTurnDurationSeconds).ToArray();
    }

    public static IReadOnlyList<AssignedSpeakerCue> AssignSpeakers(IReadOnlyList<TranslatedCue> cues, IReadOnlyList<SpeakerTurn> turns, double cleanCoverageThreshold = 0.85, double smoothingThreshold = 0.50)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var normalized = NormalizeTurns(turns);
        var output = new AssignedSpeakerCue[cues.Count];
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            double start = cue.Start.TotalSeconds, end = cue.End.TotalSeconds, duration = Math.Max(0, end - start);
            var overlaps = new List<SpeakerTurn>();
            int low = LowerBoundByEnd(normalized, start);
            for (int j = low; j < normalized.Count && normalized[j].StartSeconds < end; j++)
                if (normalized[j].EndSeconds > start) overlaps.Add(normalized[j]);
            var coverage = overlaps.GroupBy(t => t.SpeakerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(t => Math.Max(0, Math.Min(end, t.EndSeconds) - Math.Max(start, t.StartSeconds))), StringComparer.Ordinal);
            string? winner = coverage.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).FirstOrDefault();
            double ratio = duration > 0 && winner is not null ? coverage[winner] / duration : 0;
            bool clean = duration > 0 && ratio >= cleanCoverageThreshold && coverage.Count == 1;
            output[i] = new AssignedSpeakerCue(winner, ratio, clean);
        }
        for (int i = 0; i < output.Length; i++)
        {
            if (output[i].CoverageRatio >= smoothingThreshold) continue;
            string? smoothed = FindNeighborSpeaker(output, i, normalized, cues[i].Start.TotalSeconds, cues[i].End.TotalSeconds);
            if (smoothed is not null) output[i] = output[i] with { SpeakerId = smoothed };
        }
        return output;
    }

    public static IReadOnlyList<TranslatedCue> ApplyAssignments(IReadOnlyList<TranslatedCue> cues, IReadOnlyList<AssignedSpeakerCue> assignments)
    {
        ArgumentNullException.ThrowIfNull(cues); ArgumentNullException.ThrowIfNull(assignments);
        if (cues.Count != assignments.Count) throw new ArgumentException("Cue and assignment counts must match.", nameof(assignments));
        return cues.Select((cue, i) => cue with { SpeakerId = assignments[i].SpeakerId }).ToArray();
    }

    private static int LowerBoundByEnd(IReadOnlyList<SpeakerTurn> turns, double value)
    {
        int lo = 0, hi = turns.Count;
        while (lo < hi) { int mid = lo + ((hi - lo) / 2); if (turns[mid].EndSeconds <= value) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private static string? FindNeighborSpeaker(IReadOnlyList<AssignedSpeakerCue> output, int index, IReadOnlyList<SpeakerTurn> turns, double start, double end)
    {
        string? left = index > 0 ? output[index - 1].SpeakerId : null;
        string? right = null;
        for (int i = index + 1; i < output.Count; i++) if (output[i].SpeakerId is not null) { right = output[i].SpeakerId; break; }
        if (left is not null && string.Equals(left, right, StringComparison.Ordinal)) return left;
        var nearest = turns.OrderBy(t => t.EndSeconds < start ? start - t.EndSeconds : t.StartSeconds > end ? t.StartSeconds - end : 0).FirstOrDefault();
        return string.IsNullOrWhiteSpace(nearest.SpeakerId) ? null : nearest.SpeakerId;
    }
}
