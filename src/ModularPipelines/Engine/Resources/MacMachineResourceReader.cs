using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ModularPipelines.Engine.Resources;

[SupportedOSPlatform("macos")]
internal sealed partial class MacMachineResourceReader : IMachineResourceReader, IDisposable
{
    private const string SystemLibrary = "/usr/lib/libSystem.dylib";
    private const int HostCpuLoadInfo = 3;
    private const int HostVmInfo64 = 4;

    // host_cpu_load_info: user, system, idle, nice ticks.
    private const int CpuLoadInfoCount = 4;

    // vm_statistics64 measured in 32-bit words.
    private const int VmInfo64Count = 38;
    private const int WireCountIndex = 3;
    private const int PurgeableCountIndex = 22;
    private const int CompressorPageCountIndex = 32;
    private const int InternalPageCountIndex = 35;

    private readonly HostPortHandle _host = new();
    private readonly long _totalMemoryBytes = ReadTotalMemoryBytes();

    public unsafe bool TryRead(out MachineResourceReading reading)
    {
        reading = default;
        if (_totalMemoryBytes <= 0 || _host.IsInvalid)
        {
            return false;
        }

        var cpu = stackalloc uint[CpuLoadInfoCount];
        var cpuCount = (uint) CpuLoadInfoCount;
        var vm = stackalloc uint[VmInfo64Count];
        var vmCount = (uint) VmInfo64Count;
        // Mach port names are 32-bit. Keep the SafeHandle alive across both native calls.
        var addedReference = false;
        try
        {
            _host.DangerousAddRef(ref addedReference);
            var hostPort = unchecked((uint) _host.DangerousGetHandle());
            if (GetHostStatistics(hostPort, HostCpuLoadInfo, cpu, ref cpuCount) != 0
                || cpuCount < CpuLoadInfoCount
                || GetHostStatistics64(hostPort, HostVmInfo64, vm, ref vmCount) != 0
                || vmCount <= InternalPageCountIndex)
            {
                return false;
            }
        }
        finally
        {
            if (addedReference)
            {
                _host.DangerousRelease();
            }
        }

        long idle = cpu[2];
        var total = cpu[0] + (long) cpu[1] + cpu[2] + cpu[3];

        // Matches Activity Monitor's "Memory Used": app memory, wired memory, and compressed memory.
        // File cache and purgeable pages are reclaimable, so they count as available.
        var usedPages = (long) vm[InternalPageCountIndex] - vm[PurgeableCountIndex]
                        + vm[WireCountIndex] + vm[CompressorPageCountIndex];
        var available = Math.Clamp(_totalMemoryBytes - (usedPages * Environment.SystemPageSize), 0, _totalMemoryBytes);

        reading = new MachineResourceReading(idle, total, _totalMemoryBytes, available, HasMemoryPressure: MacMemoryPressureReader.Read());
        return true;
    }

    public void Dispose() => _host.Dispose();

    private static unsafe long ReadTotalMemoryBytes()
    {
        long bytes = 0;
        var length = (nuint) sizeof(long);
        return GetSystemControlValue("hw.memsize", &bytes, ref length, null, 0) == 0 ? bytes : 0;
    }

    [LibraryImport(SystemLibrary, EntryPoint = "mach_host_self")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial uint GetHostPort();

    [LibraryImport(SystemLibrary, EntryPoint = "host_statistics")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int GetHostStatistics(uint host, int flavor, uint* info, ref uint count);

    [LibraryImport(SystemLibrary, EntryPoint = "host_statistics64")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int GetHostStatistics64(uint host, int flavor, uint* info, ref uint count);

    [LibraryImport(SystemLibrary, EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int GetSystemControlValue(string name, void* oldValue, ref nuint oldLength, void* newValue, nuint newLength);

    [LibraryImport(SystemLibrary, EntryPoint = "mach_port_deallocate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int DeallocatePort(uint task, uint port);

    private sealed class HostPortHandle : SafeHandle
    {
        private static readonly uint TaskPort = ReadTaskPort();
        private readonly uint _taskPort = TaskPort;

        public HostPortHandle()
            : base(0, ownsHandle: true)
        {
            SetHandle(unchecked((nint) GetHostPort()));
        }

        public override bool IsInvalid => unchecked((uint) handle) is 0 or uint.MaxValue;

        protected override bool ReleaseHandle() => DeallocatePort(_taskPort, unchecked((uint) handle)) == 0;

        private static uint ReadTaskPort()
        {
            // mach_task_self() reads a borrowed task port from this libSystem global.
            var library = NativeLibrary.Load(SystemLibrary);
            try
            {
                return unchecked((uint) Marshal.ReadInt32(NativeLibrary.GetExport(library, "mach_task_self_")));
            }
            finally
            {
                NativeLibrary.Free(library);
            }
        }
    }
}
