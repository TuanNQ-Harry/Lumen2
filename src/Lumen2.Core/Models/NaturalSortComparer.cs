namespace Lumen2.Core.Models;

/// <summary>
/// Pure-managed natural comparer for human-friendly file ordering.
/// </summary>
public sealed class NaturalSortComparer : IComparer<string?>
{
    public static readonly NaturalSortComparer Instance = new();

    /// <inheritdoc />
    public int Compare(string? x, string? y)
    {
        if (x is null) return y is null ? 0 : -1;
        if (y is null) return 1;
        var left = x.AsSpan();
        var right = y.AsSpan();
        int li = 0, ri = 0;
        while (li < left.Length && ri < right.Length)
        {
            if (char.IsDigit(left[li]) && char.IsDigit(right[ri]))
            {
                int leftStart = li, rightStart = ri;
                while (li < left.Length && char.IsDigit(left[li])) li++;
                while (ri < right.Length && char.IsDigit(right[ri])) ri++;
                var leftDigits = left[leftStart..li];
                var rightDigits = right[rightStart..ri];
                int leftTrimmed = 0, rightTrimmed = 0;
                while (leftTrimmed < leftDigits.Length - 1 && leftDigits[leftTrimmed] == '0') leftTrimmed++;
                while (rightTrimmed < rightDigits.Length - 1 && rightDigits[rightTrimmed] == '0') rightTrimmed++;
                var leftSignificant = leftDigits[leftTrimmed..];
                var rightSignificant = rightDigits[rightTrimmed..];
                int result = leftSignificant.Length.CompareTo(rightSignificant.Length);
                if (result == 0) result = leftSignificant.CompareTo(rightSignificant, StringComparison.OrdinalIgnoreCase);
                if (result != 0) return result;
                result = leftDigits.Length.CompareTo(rightDigits.Length);
                if (result != 0) return result;
                continue;
            }

            int charResult = char.ToUpperInvariant(left[li]).CompareTo(char.ToUpperInvariant(right[ri]));
            if (charResult != 0) return charResult;
            li++;
            ri++;
        }

        return (left.Length - li).CompareTo(right.Length - ri);
    }
}
