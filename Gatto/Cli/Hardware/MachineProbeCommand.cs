using System.Runtime.InteropServices;
using System.Text;

namespace Gatto.Cli.Hardware;

//prints key=value lines for Core to parse. a probe reads nothing under the home and writes nothing, and a section that throws still reports.
internal static class MachineProbeCommand
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    //the memory and the processor, no driver and no spawn
    public static IEnumerable<string> MemoryLines() =>
        OperatingSystem.IsWindows() ? WindowsLines()
        : OperatingSystem.IsLinux() ? LinuxLines(File.ReadAllText)
        : ["error_visible=this OS has no reader"];

    //proc answers both. what the firmware keeps for the graphics is not in MemTotal and no file an ordinary user may read says it, so installed stays unsaid
    internal static List<string> LinuxLines(Func<string, string> read)
    {
        var lines = new List<string>();
        try
        {
            if (Field(read("/proc/meminfo"), "MemTotal") is { } total && ulong.TryParse(total.Split(' ')[0], out var kilobytes))
                lines.Add("visible=" + kilobytes * 1024);
        }
        catch (Exception ex) { lines.Add("error_visible=" + OneLine(ex.Message)); }
        try
        {
            if (Field(read("/proc/cpuinfo"), "model name") is { Length: > 0 } name) lines.Add("cpu=" + OneLine(name));
        }
        catch (Exception ex) { lines.Add("error_cpu=" + OneLine(ex.Message)); }
        return lines;
    }

    private static string? Field(string text, string name) =>
        text.Split('\n').Select(l => l.Split(':', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == name)?[1].Trim();

    //installed is optional, a firmware that hides its modules makes the call return false
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<string> WindowsLines()
    {
        var lines = new List<string>();

        try
        {
            if (GetPhysicallyInstalledSystemMemory(out var kilobytes) && kilobytes > 0)
                lines.Add("installed=" + kilobytes * 1024);
        }
        catch (Exception ex) { lines.Add("error_installed=" + OneLine(ex.Message)); }

        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
                lines.Add("visible=" + status.TotalPhys);
        }
        catch (Exception ex) { lines.Add("error_visible=" + OneLine(ex.Message)); }

        try
        {
            //read the processor name from the registry, a WMI query costs a CIM cold start this child exists to avoid
            var name = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null) as string;
            //the name is passed raw, trimming and case are display decisions made where they are tested
            if (!string.IsNullOrEmpty(name)) lines.Add("cpu=" + OneLine(name));
        }
        catch (Exception ex) { lines.Add("error_cpu=" + OneLine(ex.Message)); }

        return lines;
    }

    //the whole report, and it never throws
    public static string Report() => Report(VulkanReader.Dump);

    //the graphics section is a parameter so a test can run this without loading a driver. injecting one proves the assembly, and nothing about VulkanReader itself
    internal static string Report(Func<string> graphics)
    {
        var sb = new StringBuilder();
        foreach (var line in MemoryLines()) sb.AppendLine(line);

        try { sb.Append(graphics()); }
        catch (Exception ex) { sb.AppendLine("error_vulkan=" + OneLine(ex.Message)); }

        return sb.ToString();
    }

    //the protocol is line-based, so a newline in a value would split one fact in two
    private static string OneLine(string s) =>
        s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
}
