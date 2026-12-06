using ModularPipelines.Engine.Resources;

namespace ModularPipelines.UnitTests.Engine.Resources;

public class MacMemoryPressureReaderTests
{
    [Test]
    [Arguments(1u, 0, 4, false)]
    [Arguments(2u, 0, 4, true)]
    [Arguments(4u, 0, 4, true)]
    [Arguments(8u, 0, 4, false)]
    [Arguments(2u, -1, 4, false)]
    [Arguments(4u, 0, 2, false)]
    public async Task Read_ReportsPressureOnlyForValidWarningOrCriticalResult(uint level, int status, int length, bool expected)
    {
        string? name = null;
        nuint bufferLength = 0;
        nint writeBuffer = -1;
        nuint writeLength = 1;

        var hasMemoryPressure = MacMemoryPressureReader.Read(FakeSystemControl);

        await Assert.That(name).IsEqualTo("kern.memorystatus_vm_pressure_level");
        await Assert.That(bufferLength).IsEqualTo((nuint) sizeof(uint));
        await Assert.That(writeBuffer).IsEqualTo((nint) 0);
        await Assert.That(writeLength).IsEqualTo((nuint) 0);
        await Assert.That(hasMemoryPressure).IsEqualTo(expected);

        int FakeSystemControl(string controlName, out uint value, ref nuint valueLength, nint newValue, nuint newLength)
        {
            name = controlName;
            bufferLength = valueLength;
            writeBuffer = newValue;
            writeLength = newLength;
            value = level;
            valueLength = (nuint) length;
            return status;
        }
    }
}
