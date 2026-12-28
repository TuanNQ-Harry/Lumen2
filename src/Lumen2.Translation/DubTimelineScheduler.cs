namespace Lumen2.Translation;

public readonly record struct CueScheduleInput(double StartSeconds, double EndSeconds, double RawDurationSeconds);
public readonly record struct ScheduledClipSlot(int CueIndex, double OnsetSeconds, double SpeedFactor, double ExpectedEndSeconds);

/// <summary>Pure timeline packing for dubbed clips. Slots are always ordered and non-overlapping.</summary>
public static class DubTimelineScheduler
{
    public static IReadOnlyList<ScheduledClipSlot> Schedule(IReadOnlyList<CueScheduleInput> inputs, double horizonSeconds, double minSpeed = 1.0, double preferredSpeed = 1.15, double maxSpeed = 1.35, double defaultSlackSeconds = 0.20)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) return Array.Empty<ScheduledClipSlot>();
        minSpeed = Math.Clamp(double.IsFinite(minSpeed) ? minSpeed : 1, 0.1, 4);
        maxSpeed = Math.Clamp(double.IsFinite(maxSpeed) ? maxSpeed : 1.35, minSpeed, 4);
        preferredSpeed = Math.Clamp(double.IsFinite(preferredSpeed) ? preferredSpeed : minSpeed, minSpeed, maxSpeed);
        var ordered = inputs.Select((x, i) => (Input: x, Index: i)).OrderBy(x => Math.Max(0, x.Input.StartSeconds)).ToArray();
        double shortestSum = ordered.Sum(x => Positive(x.Input.RawDurationSeconds) / maxSpeed);
        double lastStart = Math.Max(0, ordered[^1].Input.StartSeconds);
        double horizon = Math.Max(Math.Max(0, horizonSeconds), lastStart + shortestSum);
        double slack = Math.Max(0, double.IsFinite(defaultSlackSeconds) ? defaultSlackSeconds : 0.2);

        // The backwards reserve pass gives dense bursts the right to borrow unused silence before them.
        double[] latest = new double[ordered.Length];
        double cursor = horizon;
        for (int i = ordered.Length - 1; i >= 0; i--)
        {
            double shortest = Positive(ordered[i].Input.RawDurationSeconds) / maxSpeed;
            double limit = Math.Max(0, ordered[i].Input.EndSeconds) + slack;
            latest[i] = Math.Min(cursor - shortest, Math.Max(0, limit - shortest));
            if (latest[i] < 0) latest[i] = 0;
            cursor = latest[i];
        }

        var result = new List<ScheduledClipSlot>(ordered.Length);
        double previousEnd = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            var input = ordered[i].Input;
            double raw = Positive(input.RawDurationSeconds);
            double onset = Math.Max(previousEnd, Math.Min(Math.Max(0, input.StartSeconds), latest[i]));
            double available = Math.Max(raw / preferredSpeed, Math.Max(0.001, input.EndSeconds + slack - onset));
            double speed = Math.Clamp(raw / available, minSpeed, maxSpeed);
            double duration = raw / speed;
            if (duration <= 0) duration = raw / maxSpeed;
            double end = onset + duration;
            result.Add(new ScheduledClipSlot(ordered[i].Index, onset, speed, end));
            previousEnd = end;
        }
        return result;
    }

    public static int CountOverlaps(IReadOnlyList<ScheduledClipSlot> slots, double toleranceSeconds = 0.002)
    {
        if (slots is null || slots.Count < 2) return 0;
        int overlaps = 0;
        for (int i = 1; i < slots.Count; i++) if (slots[i].OnsetSeconds + Math.Max(0, toleranceSeconds) < slots[i - 1].ExpectedEndSeconds) overlaps++;
        return overlaps;
    }

    private static double Positive(double value) => double.IsFinite(value) && value > 0 ? value : 0.001;
}
