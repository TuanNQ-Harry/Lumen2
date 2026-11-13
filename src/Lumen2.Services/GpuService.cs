using System.Runtime.InteropServices;
using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Enumerates DXGI GPU adapters for hardware decoding and Vulkan device selection.
/// </summary>
public sealed class GpuService : IDisposable
{
    private const int EnumAdapters1VTableIndex = 12;
    private const int GetDesc1VTableIndex = 10;
    private const uint DxgiAdapterFlagSoftware = 2;

    private static readonly Guid IidIdxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>
    /// Enumerates available DXGI GPU adapters on the local system.
    /// </summary>
    public List<GpuAdapterInfo> EnumerateAdapters()
    {
        var adapters = new List<GpuAdapterInfo>();

        int hr = CreateDXGIFactory1(IidIdxgiFactory1, out IntPtr factoryPtr);
        if (hr < 0 || factoryPtr == IntPtr.Zero)
        {
            return adapters;
        }

        try
        {
            IntPtr vtable = Marshal.ReadIntPtr(factoryPtr);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                Marshal.ReadIntPtr(vtable, EnumAdapters1VTableIndex * IntPtr.Size));

            for (uint index = 0; ; index++)
            {
                int result = enumAdapters1(factoryPtr, index, out IntPtr adapterPtr);
                if (result < 0 || adapterPtr == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    if (!TryGetAdapterDesc1(adapterPtr, out var desc))
                    {
                        continue;
                    }

                    adapters.Add(new GpuAdapterInfo
                    {
                        Index = (int)index,
                        Name = (desc.Description ?? string.Empty).TrimEnd('\0'),
                        VendorId = desc.VendorId,
                        DeviceId = desc.DeviceId,
                        DedicatedVideoMemoryMB = (long)(desc.DedicatedVideoMemory / (1024UL * 1024UL)),
                        IsSoftwareAdapter = (desc.Flags & DxgiAdapterFlagSoftware) != 0,
                        AdapterLuid = desc.AdapterLuid
                    });
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }

        return adapters;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Factory and adapter COM pointers are deterministically released per enumeration call.
    }

    private static bool TryGetAdapterDesc1(IntPtr adapterPtr, out DxgiAdapterDesc1 desc)
    {
        IntPtr vtable = Marshal.ReadIntPtr(adapterPtr);
        var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
            Marshal.ReadIntPtr(vtable, GetDesc1VTableIndex * IntPtr.Size));

        return getDesc1(adapterPtr, out desc) >= 0;
    }

    // Verified signature from Lumen\src\Lumen\Lumen.Services\GpuService.cs:12-35, 108-112.
    [DllImport("dxgi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);
}
