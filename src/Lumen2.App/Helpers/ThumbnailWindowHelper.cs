namespace Lumen2.App.Helpers;

/// <summary>Computes bounded sliding-window ranges and outward load order for virtualized thumbnail lists.</summary>
public static class ThumbnailWindowHelper
{
    /// <summary>Computes an inclusive index range centered on <paramref name="centerIndex"/> within [0, <paramref name="totalCount"/> - 1].</summary>
    public static (int Start, int End) ComputeRange(int centerIndex, int totalCount, int halfWindow)
    {
        if (totalCount <= 0)
        {
            return (0, -1);
        }

        int safeHalf = Math.Max(0, halfWindow);
        int center = Math.Clamp(centerIndex, 0, totalCount - 1);
        return (Math.Max(0, center - safeHalf), Math.Min(totalCount - 1, center + safeHalf));
    }

    /// <summary>Orders indices in [start, end] outward from <paramref name="centerIndex"/> so nearest items load first.</summary>
    public static List<int> BuildOutwardIndices(int centerIndex, int start, int end)
    {
        if (end < start)
        {
            return [];
        }

        int clampedCenter = Math.Clamp(centerIndex, start, end);
        var order = new List<int>(end - start + 1) { clampedCenter };
        int left = clampedCenter - 1;
        int right = clampedCenter + 1;

        while (left >= start || right <= end)
        {
            if (right <= end)
            {
                order.Add(right++);
            }

            if (left >= start)
            {
                order.Add(left--);
            }
        }

        return order;
    }
}
