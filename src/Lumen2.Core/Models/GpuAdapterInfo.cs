namespace Lumen2.Core.Models;

/// <summary>
/// Information about a GPU adapter enumerated via DXGI.
/// </summary>
public sealed class GpuAdapterInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public uint VendorId { get; init; }
    public uint DeviceId { get; init; }
    public long DedicatedVideoMemoryMB { get; init; }
    public bool IsSoftwareAdapter { get; init; }

    /// <summary>
    /// LUID for adapter identification across sessions.
    /// </summary>
    public long AdapterLuid { get; init; }

    public override string ToString() =>
        IsSoftwareAdapter
            ? $"{Name} (Software)"
            : $"{Name} ({DedicatedVideoMemoryMB} MB)";
}
