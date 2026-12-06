using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ModularPipelines.Engine.Resources;

internal static partial class MacMemoryPressureReader
{
    // Pressure levels exported by XNU (NOTE_MEMORYSTATUS_PRESSURE_* in sys/event_private.h).
    private const uint MemoryPressureWarning = 2;
    private const uint MemoryPressureCritical = 4;

    internal delegate int ReadSystemControl(string name, out uint value, ref nuint length, nint newValue, nuint newLength);

    [SupportedOSPlatform("macos")]
    internal static bool Read() => Read(GetSystemControlValue);

    internal static bool Read(ReadSystemControl readSystemControl)
    {
        nuint length = sizeof(uint);
        return readSystemControl("kern.memorystatus_vm_pressure_level", out var level, ref length, 0, 0) == 0
            && length == sizeof(uint)
            && level is MemoryPressureWarning or MemoryPressureCritical;
    }

    [LibraryImport("/usr/lib/libSystem.dylib", EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetSystemControlValue(string name, out uint value, ref nuint length, nint newValue, nuint newLength);
}
