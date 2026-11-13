using System.Runtime.InteropServices;

namespace Lumen2.Core.Models;

/// <summary>
/// Natural sort comparer using Windows StrCmpLogicalW for human-friendly ordering
/// (e.g., "file2" before "file10").
/// </summary>
public sealed class NaturalSortComparer : IComparer<string?>
{
    public static readonly NaturalSortComparer Instance = new();

    // Verified signature from Lumen\src\Lumen\Lumen.Core\Models\NaturalSortComparer.cs:13-14.
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);

    /// <inheritdoc />
    public int Compare(string? x, string? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return StrCmpLogicalW(x, y);
    }
}
