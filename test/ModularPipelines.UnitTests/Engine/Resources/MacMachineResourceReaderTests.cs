using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.DependencyInjection;
using ModularPipelines.Engine.Resources;
using TUnit.Core.Exceptions;

namespace ModularPipelines.UnitTests.Engine.Resources;

public class MacMachineResourceReaderTests
{
    private const uint MachPortRightSend = 0;

    [Test]
    [TUnit.Core.NotInParallel]
    public async Task DisposingServiceProvider_ReleasesHostPortSendRight()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new SkipTestException("Mach ports are only available on macOS.");
        }

        var library = NativeLibrary.Load("/usr/lib/libSystem.dylib");
        try
        {
            var getHostPort = Marshal.GetDelegateForFunctionPointer<MachHostSelf>(NativeLibrary.GetExport(library, "mach_host_self"));
            var getReferences = Marshal.GetDelegateForFunctionPointer<MachPortGetRefs>(NativeLibrary.GetExport(library, "mach_port_get_refs"));
            var deallocate = Marshal.GetDelegateForFunctionPointer<MachPortDeallocate>(NativeLibrary.GetExport(library, "mach_port_deallocate"));
            var taskPort = unchecked((uint) Marshal.ReadInt32(NativeLibrary.GetExport(library, "mach_task_self_")));

            // Keep one reference so the port name stays valid between providers.
            var hostPort = getHostPort();
            try
            {
                var baseline = await GetReferenceCount();
                var services = new ServiceCollection();
                DependencyInjectionSetup.Initialize(services);

                for (var i = 0; i < 3; i++)
                {
                    using (var provider = services.BuildServiceProvider())
                    {
                        var reader = provider.GetRequiredService<IMachineResourceReader>();
                        await Assert.That(await GetReferenceCount()).IsEqualTo(baseline + 1);
                        await Assert.That(reader.TryRead(out var reading)).IsTrue();
                        await Assert.That(reading.CpuTotal).IsGreaterThan(0);
                        await Assert.That(reading.MemoryTotalBytes).IsGreaterThan(0);
                        await Assert.That(reading.MemoryAvailableBytes).IsBetween(0, reading.MemoryTotalBytes);
                    }

                    await Assert.That(await GetReferenceCount()).IsEqualTo(baseline);
                }
            }
            finally
            {
                await Assert.That(deallocate(taskPort, hostPort)).IsEqualTo(0);
            }

            async Task<uint> GetReferenceCount()
            {
                await Assert.That(getReferences(taskPort, hostPort, MachPortRightSend, out var references)).IsEqualTo(0);
                return references;
            }
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint MachHostSelf();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MachPortGetRefs(uint task, uint port, uint right, out uint references);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MachPortDeallocate(uint task, uint port);
}
