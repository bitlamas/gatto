using Gatto.Cli.Hardware;

namespace Gatto.Tests.Hardware;

public class LinuxProbeTests
{
    [Fact]
    public void PROC_GIVES_THE_MEMORY_IN_BYTES_AND_THE_FIRST_PROCESSOR_NAME()
    {
        var lines = MachineProbeCommand.LinuxLines(path => path == "/proc/meminfo"
            ? "MemTotal:       16000000 kB\nMemFree:         1 kB\n"
            : "processor\t: 0\nmodel name\t: Example CPU: 9000\nprocessor\t: 1\nmodel name\t: other\n");
        Assert.Equal(["visible=16384000000", "cpu=Example CPU: 9000"], lines);
    }

    [Fact]
    public void A_PROC_THAT_CANNOT_BE_READ_IS_AN_ERROR_LINE_AND_NO_THROW() =>
        Assert.All(MachineProbeCommand.LinuxLines(_ => throw new IOException("gone")), l => Assert.StartsWith("error_", l));
}
