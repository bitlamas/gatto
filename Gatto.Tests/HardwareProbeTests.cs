using Gatto.Core.Hardware;

namespace Gatto.Tests;

//the tests target ParseReport, the pure half, since the suite never starts a process. fixture files and one live run witness the child's own output
public class HardwareProbeTests
{
    //this text is a real capture, and the same bytes stand as a fixture file.
    private const string DynamicShare = """
        installed=137438953472
        visible=136524402688
        cpu=AMD CHIPS TEST APU 99 w/ Tester 1234X          
        vulkan=ok physical_devices=1
        device_0_name=AMD Tester(TM) 1234X Graphics
        device_0_type=INTEGRATED_GPU (1)
        device_0_vendor=0x1002 device_id=0x1234
        device_0_heap_count=2 type_count=16
        device_0_heap_0=44321800192 flags=0x00 -
        device_0_heap_1=88643731456 flags=0x03 DEVICE_LOCAL|MULTI_INSTANCE
        device_0_type_0=heap 1 flags=0x0001
        """;

    [Fact]
    public void A_DYNAMIC_SHARE_REPORT_PARSES_TO_AN_INTEGRATED_DEVICE_WITH_ITS_DEVICE_LOCAL_HEAP()
    {
        var r = HardwareProbe.ParseReport(DynamicShare);
        Assert.NotNull(r.Snapshot);
        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(88_643_731_456UL, r.Snapshot.GraphicsMemoryBytes);   //heap 1 wins because bit 0 of its flags is set, which an equality test on 0x01 would miss
        Assert.Equal("1002", r.Snapshot.GraphicsVendorId);
        Assert.Equal("AMD Tester(TM) 1234X Graphics", r.GpuName);
        Assert.Equal(137_438_953_472UL, r.Snapshot.InstalledBytes);
    }

    [Fact]
    public void A_DEVICE_LOCAL_HEAP_IS_ONE_WITH_BIT_0_SET_WHATEVER_ELSE_IS_SET()
    {
        //bit 0 of the flags marks a device-local heap. the larger heap in this synthetic fixture sets only bit 1, so an any-bit reading would pick it
        const string twoBits = """
            visible=34359738368
            vulkan=ok physical_devices=1
            device_0_name=synthetic
            device_0_type=INTEGRATED_GPU (1)
            device_0_vendor=0x1002 device_id=0x0000
            device_0_heap_count=2 type_count=1
            device_0_heap_0=68719476736 flags=0x02 -|MULTI_INSTANCE
            device_0_heap_1=34359738368 flags=0x03 DEVICE_LOCAL|MULTI_INSTANCE
            """;
        var r = HardwareProbe.ParseReport(twoBits);
        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(34_359_738_368UL, r.Snapshot.GraphicsMemoryBytes);
    }

    [Theory]
    [InlineData("vulkan=absent (vulkan-1.dll not found: no vendor GPU driver)")]
    [InlineData("vulkan=create_instance_failed result=-9")]
    [InlineData("error_vulkan=anything")]
    [InlineData("vulkan=ok physical_devices=0")]
    public void NO_USABLE_VULKAN_IS_THE_NONE_KIND_WITH_NO_GRAPHICS_MEMORY(string vulkanLine)
    {
        var r = HardwareProbe.ParseReport("installed=1\nvisible=2147483648\n" + vulkanLine + "\n");
        Assert.Equal(GpuKind.None, r.Snapshot!.GraphicsKind);
        Assert.Null(r.Snapshot.GraphicsMemoryBytes);
        Assert.Null(r.GpuName);
    }

    [Fact]
    public void A_DISCRETE_CARD_BEATS_A_LARGER_INTEGRATED_HEAP()
    {
        const string laptop = """
            visible=34359738368
            vulkan=ok physical_devices=2
            device_0_name=Intel(R) Tsts(R) Xe Graphics
            device_0_type=INTEGRATED_GPU (1)
            device_0_vendor=0x8086 device_id=0x9A49
            device_0_heap_count=1 type_count=1
            device_0_heap_0=16106127360 flags=0x01 DEVICE_LOCAL
            device_1_name=NVIDIA TestGPU TST 1111 Laptop GPU
            device_1_type=DISCRETE_GPU (2)
            device_1_vendor=0x10DE device_id=0x2223
            device_1_heap_count=3 type_count=5
            device_1_heap_0=8589934592 flags=0x01 DEVICE_LOCAL
            device_1_heap_1=17179869184 flags=0x00 -
            device_1_heap_2=268435456 flags=0x01 DEVICE_LOCAL
            """;
        var r = HardwareProbe.ParseReport(laptop);
        Assert.Equal(GpuKind.Discrete, r.Snapshot!.GraphicsKind);
        Assert.Equal(8_589_934_592UL, r.Snapshot.GraphicsMemoryBytes);   //the budget figure is the largest device-local heap rather than the sum of both
        //assert the sum as well, a one-heap fixture can't tell the largest heap from the sum
        Assert.Equal(8_858_370_048UL, r.Snapshot.GraphicsLocalTotalBytes);
        Assert.Equal("10DE", r.Snapshot.GraphicsVendorId);
        Assert.Equal("NVIDIA TestGPU TST 1111 Laptop GPU", r.GpuName);
        Assert.Null(r.ServeOnlyGpu);   //the integrated budget is larger but under the floor, so llama.cpp's own pick stands and nothing is pinned
    }

    //a 32 GB laptop whose integrated chip reports a 128 TiB device-local heap. the installed figure and the two device-local heaps are a user's report, the other lines only its shape
    private const string HeapAboveInstalled = """
        installed=34359738368
        visible=34226159616
        vulkan=ok physical_devices=2
        device_0_name=NVIDIA TestGPU TGX 1113
        device_0_type=DISCRETE_GPU (2)
        device_0_vendor=0x10DE device_id=0x2222
        device_0_heap_count=2 type_count=4
        device_0_heap_0=4294967296 flags=0x01 DEVICE_LOCAL
        device_0_heap_1=17113079808 flags=0x00 -
        device_1_name=Intel(R) TST Graphics 112
        device_1_type=INTEGRATED_GPU (1)
        device_1_vendor=0x8086 device_id=0x2224
        device_1_heap_count=1 type_count=2
        device_1_heap_0=140718414050495 flags=0x01 DEVICE_LOCAL
        """;

    [Fact]
    public void A_HEAP_LARGER_THAN_INSTALLED_MEMORY_IS_DISCARDED_AND_THE_CARD_IS_PICKED()
    {
        var r = HardwareProbe.ParseReport(HeapAboveInstalled);

        Assert.Equal(GpuKind.Discrete, r.Snapshot!.GraphicsKind);
        Assert.Equal(4_294_967_296UL, r.Snapshot.GraphicsMemoryBytes);
        Assert.Equal("NVIDIA TestGPU TGX 1113", r.GpuName);
        Assert.Null(r.ServeOnlyGpu);
        //the chip alone, with its only heap discarded, has no usable heap and drops out
        Assert.Equal(GpuKind.None, HardwareProbe.ParseReport(ChipOnly(HeapAboveInstalled)).Snapshot!.GraphicsKind);
    }

    [Fact]
    public void A_HEAP_AT_OR_BELOW_INSTALLED_MEMORY_PICKS_AS_BEFORE()
    {
        var report = HeapAboveInstalled.Replace("140718414050495", "17179869184", StringComparison.Ordinal);

        var r = HardwareProbe.ParseReport(report);

        Assert.Equal(GpuKind.Discrete, r.Snapshot!.GraphicsKind);
        Assert.Equal("NVIDIA TestGPU TGX 1113", r.GpuName);
        Assert.Null(r.ServeOnlyGpu);   //the chip's 16 GiB stays under the floor, so the card is picked as it always was
        Assert.Equal(17_179_869_184UL, HardwareProbe.ParseReport(ChipOnly(report)).Snapshot!.GraphicsMemoryBytes);
    }

    //with no installed reading nothing is discarded, since a dropped real heap costs a card and a kept false one only a pin the floor still guards
    [Fact]
    public void WITHOUT_AN_INSTALLED_READING_THE_HEAP_IS_KEPT_AND_THE_FLOOR_STILL_PICKS_THE_CARD()
    {
        var report = HeapAboveInstalled.Replace("installed=34359738368\n", "", StringComparison.Ordinal);
        Assert.DoesNotContain("installed=", report, StringComparison.Ordinal);

        var r = HardwareProbe.ParseReport(report);

        Assert.Equal(GpuKind.Discrete, r.Snapshot!.GraphicsKind);
        Assert.Equal("NVIDIA TestGPU TGX 1113", r.GpuName);
        Assert.Null(r.ServeOnlyGpu);
        Assert.Equal(140_718_414_050_495UL, HardwareProbe.ParseReport(ChipOnly(report)).Snapshot!.GraphicsMemoryBytes);
    }

    //the report with the card's lines taken out, so the chip's own reading shows which of its heaps survived
    private static string ChipOnly(string report) =>
        string.Join('\n', report.Split('\n').Where(l => !l.TrimStart().StartsWith("device_0_", StringComparison.Ordinal)));

    //a unified pool past the floor and larger than every discrete card together is the GPU, pinned since llama-server alone takes the card
    [Fact]
    public void A_LARGE_UNIFIED_POOL_BEATS_A_SMALL_DISCRETE_EGPU()
    {
        var r = HardwareProbe.ParseReport(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "hwprobe",
                "unified-128gb-dynamic-plus-card-egpu.txt")));

        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(88_643_731_456UL, r.Snapshot.GraphicsMemoryBytes);
        Assert.Null(r.Snapshot.MoreDiscreteHeaps);
        Assert.Equal("AMD Tester(TM) 1234X Graphics", r.GpuName);
        Assert.Equal("AMD Tester(TM) 1234X Graphics", r.ServeOnlyGpu);

        var c = HardwareClassifier.Classify(r.Snapshot);
        Assert.Equal(MachineShape.UnifiedWithShare, c.Shape);
        Assert.True(c.GpuBudgetBytes > 64UL << 30, $"budget {c.GpuBudgetBytes}");
    }

    //two discrete cards add up, each less its own reserve, since llama-server spreads a model over every discrete device it sees
    [Fact]
    public void TWO_DISCRETE_CARDS_ADD_THEIR_BUDGETS()
    {
        const ulong card = 24UL << 30;
        var two = "visible=68719476736\nvulkan=ok physical_devices=2\n"
            + $"device_0_name=card a\ndevice_0_type=DISCRETE_GPU (2)\ndevice_0_vendor=0x10DE device_id=0x1\ndevice_0_heap_count=1 type_count=1\ndevice_0_heap_0={card} flags=0x01 DEVICE_LOCAL\n"
            + $"device_1_name=card b\ndevice_1_type=DISCRETE_GPU (2)\ndevice_1_vendor=0x10DE device_id=0x1\ndevice_1_heap_count=1 type_count=1\ndevice_1_heap_0={card} flags=0x01 DEVICE_LOCAL\n";
        var r = HardwareProbe.ParseReport(two);

        Assert.Equal(GpuKind.Discrete, r.Snapshot!.GraphicsKind);
        Assert.Equal(new[] { card }, r.Snapshot.MoreDiscreteHeaps);
        Assert.Equal("card a + card b", r.GpuName);
        Assert.Null(r.ServeOnlyGpu);

        var c = HardwareClassifier.Classify(r.Snapshot);
        Assert.Equal(MachineShape.Discrete, c.Shape);
        Assert.Equal(2 * (card - 1_610_612_736UL), c.GpuBudgetBytes);
    }

    //an extension list is not always a multiple of eight long, and a write past its end corrupts the heap
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(64)]
    [InlineData(260)]
    public void CLEARING_A_BUFFER_STOPS_AT_ITS_LAST_BYTE(int length)
    {
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(length + 16);
        try
        {
            var bytes = Enumerable.Repeat((byte)0xAB, length + 16).ToArray();
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, buffer, bytes.Length);
            Gatto.Cli.Hardware.VulkanReader.Zero(buffer, length);
            System.Runtime.InteropServices.Marshal.Copy(buffer, bytes, 0, bytes.Length);
            Assert.All(bytes[..length], b => Assert.Equal(0, b));
            Assert.All(bytes[length..], b => Assert.Equal(0xAB, b));
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
    }

    private static string Card(int i, string name, ulong heap, string more = "", string vendor = "1002") =>
        $"device_{i}_name={name}\ndevice_{i}_type=DISCRETE_GPU (2)\ndevice_{i}_vendor=0x{vendor} device_id=0x1\n{more}device_{i}_heap_count=1 type_count=1\ndevice_{i}_heap_0={heap} flags=0x01 DEVICE_LOCAL\n";

    //two drivers installed for one card list it twice, and its memory is there once
    [Theory]
    [InlineData("1002", 2, 3, "second")]
    [InlineData("1002", 3, 2, "first")]
    [InlineData("1002", 0, 0, "first")]
    [InlineData("10DE", 24, 4, "second")]
    [InlineData("8086", 5, 6, "second")]
    [InlineData("1002", 23, 1, "second")]
    public void ONE_CARD_WITH_TWO_DRIVERS_COUNTS_ONCE_BY_THE_DRIVER_THE_ENGINE_TAKES(string vendor, int first, int second, string kept)
    {
        const ulong card = 6UL << 30;
        var r = HardwareProbe.ParseReport("visible=16535624089\nvulkan=ok physical_devices=2\n"
            + Card(0, "first", card, $"device_0_driver={first}\n", vendor)
            + Card(1, "second", card, $"device_1_driver={second}\ndevice_1_same_as=0\n", vendor));

        Assert.Equal(kept, r.GpuName);
        Assert.Null(r.Snapshot!.MoreDiscreteHeaps);
        Assert.Equal(card - 1_610_612_736UL, HardwareClassifier.Classify(r.Snapshot).GpuBudgetBytes);
    }

    //a second card of the same model is a card of its own, and a double nobody can use hides nothing
    [Fact]
    public void ONLY_THE_DOUBLE_OF_A_CARD_IS_LEFT_OUT()
    {
        const ulong card = 6UL << 30;
        var r = HardwareProbe.ParseReport("visible=16535624089\nvulkan=ok physical_devices=3\n"
            + Card(0, "a", card, "device_0_driver=3\n") + Card(1, "b", card, "device_1_driver=3\n") + Card(2, "a again", card, "device_2_driver=2\ndevice_2_same_as=0\n"));
        Assert.Equal("a + b", r.GpuName);
        Assert.Equal(new[] { card }, r.Snapshot!.MoreDiscreteHeaps);

        var unusable = HardwareProbe.ParseReport("visible=16535624089\nvulkan=ok physical_devices=2\n"
            + "device_0_name=a\ndevice_0_type=OTHER (0)\ndevice_0_driver=3\n" + Card(1, "a again", card, "device_1_driver=2\ndevice_1_same_as=0\n"));
        Assert.Equal("a again", unusable.GpuName);
    }

    //the largest heap is what one allocation can reach, so it feeds the budget. the sum is what the operating system cannot see, so it feeds the carve-out check
    [Fact]
    public void A_CARVE_OUT_MACHINE_SPLITS_ITS_CARVE_OUT_ACROSS_TWO_HEAPS()
    {
        var r = HardwareProbe.ParseReport(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "hwprobe",
                "unified-32gb-1gb-carveout.txt")));

        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(805_306_368UL, r.Snapshot.GraphicsMemoryBytes);        //the larger heap of the split carve-out.
        Assert.Equal(1_073_741_824UL, r.Snapshot.GraphicsLocalTotalBytes);  //the sum of both device-local heaps.
        Assert.Equal("1002", r.Snapshot.GraphicsVendorId);
        Assert.Equal("AMD Tester(TM) Card 8 Graphics", r.GpuName);
    }

    //one device-local heap of exactly half the visible memory, so an integrated driver takes its heap from memory the operating system can see
    [Fact]
    public void AN_INTEL_INTEGRATED_HEAP_IS_HALF_OF_VISIBLE_MEMORY()
    {
        var r = HardwareProbe.ParseReport(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "hwprobe",
                "unified-12gb-intel-dynamic-6gb-heap.txt")));

        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(6_398_564_352UL, r.Snapshot.GraphicsMemoryBytes);
        Assert.Equal(6_398_564_352UL, r.Snapshot.GraphicsLocalTotalBytes);
        Assert.Equal(12_797_128_704UL, r.Snapshot.OsVisibleBytes);
        Assert.Equal("8086", r.Snapshot.GraphicsVendorId);
    }

    //a failed graphics read counts as a missing one, so a fault after ok must drop every device. both spellings, vulkan=error and error_vulkan, close the same gate
    [Theory]
    [InlineData("vulkan=error InvalidOperationException: the driver went away")]
    [InlineData("error_vulkan=the driver went away")]
    public void A_FAILURE_AFTER_OK_DISCARDS_EVERY_DEVICE(string failureLine)
    {
        var partial = "visible=34359738368\n"
            + "vulkan=ok physical_devices=2\n"
            + "device_0_name=NVIDIA TestGPU TST 1111 Laptop GPU\n"
            + "device_0_type=DISCRETE_GPU (2)\n"
            + "device_0_vendor=0x10DE device_id=0x2223\n"
            + "device_0_heap_count=1 type_count=1\n"
            + "device_0_heap_0=8589934592 flags=0x01 DEVICE_LOCAL\n"
            + failureLine + "\n";

        var r = HardwareProbe.ParseReport(partial);

        Assert.Equal(GpuKind.None, r.Snapshot!.GraphicsKind);
        Assert.Null(r.Snapshot.GraphicsMemoryBytes);
        Assert.Null(r.Snapshot.GraphicsLocalTotalBytes);
        Assert.Null(r.Snapshot.GraphicsVendorId);
        Assert.Null(r.GpuName);
    }

    //the lowercase row is the point, since real machines and every other fixture print uppercase. a case rule needs the other case, or it silently stops working
    [Theory]
    [InlineData("0x10DE", "10DE")]
    [InlineData("0x10de", "10DE")]
    [InlineData("0x8086", "8086")]
    public void A_VENDOR_ID_IS_NORMALISED_UPWARD(string printed, string expected)
    {
        var report = "visible=34359738368\n"
            + "vulkan=ok physical_devices=1\n"
            + "device_0_name=a card\n"
            + "device_0_type=DISCRETE_GPU (2)\n"
            + "device_0_vendor=" + printed + " device_id=0x2223\n"
            + "device_0_heap_count=1 type_count=1\n"
            + "device_0_heap_0=8589934592 flags=0x01 DEVICE_LOCAL\n";

        Assert.Equal(expected, HardwareProbe.ParseReport(report).Snapshot!.GraphicsVendorId);
    }

    //an overlay layer in a windowless child hangs until the deadline, so implicit layers must be off. read the start info the product builds
    [Fact]
    public void THE_CHILD_STARTS_WITH_IMPLICIT_LAYERS_OFF_AND_NO_WINDOW()
    {
        var psi = HardwareProbe.ChildStartInfo(@"C:\somewhere\gatto.exe");

        Assert.Equal("~all~", psi.Environment["VK_LOADER_LAYERS_DISABLE"]);
        Assert.Equal("", psi.Environment["VK_INSTANCE_LAYERS"]);
        Assert.Equal(new[] { HardwareProbe.ChildWord }, psi.ArgumentList.ToArray());
        Assert.True(psi.RedirectStandardOutput);
        Assert.True(psi.RedirectStandardError);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal(@"C:\somewhere\gatto.exe", psi.FileName);
        //assert the output encoding, since without this line a mutation that deletes it leaves the suite green.
        Assert.Equal(System.Text.Encoding.UTF8, psi.StandardOutputEncoding);
    }

    [Theory]
    [InlineData("CPU (4)")]
    [InlineData("OTHER (0)")]
    [InlineData("VIRTUAL_GPU (3)")]
    public void CPU_OTHER_AND_VIRTUAL_DEVICES_ARE_NOT_GRAPHICS(string kind)
    {
        var r = HardwareProbe.ParseReport("visible=2147483648\nvulkan=ok physical_devices=1\ndevice_0_name=x\ndevice_0_type=" + kind
            + "\ndevice_0_vendor=0x0000 device_id=0x0000\ndevice_0_heap_count=1 type_count=1\ndevice_0_heap_0=68719476736 flags=0x01 DEVICE_LOCAL\n");
        Assert.Equal(GpuKind.None, r.Snapshot!.GraphicsKind);
    }

    [Fact]
    public void TIES_KEEP_THE_FIRST_DEVICE()
    {
        var two = "visible=2147483648\nvulkan=ok physical_devices=2\n"
            + "device_0_name=first\ndevice_0_type=DISCRETE_GPU (2)\ndevice_0_vendor=0x1002 device_id=0x1\ndevice_0_heap_count=1 type_count=1\ndevice_0_heap_0=8589934592 flags=0x01 DEVICE_LOCAL\n"
            + "device_1_name=second\ndevice_1_type=DISCRETE_GPU (2)\ndevice_1_vendor=0x10DE device_id=0x2\ndevice_1_heap_count=1 type_count=1\ndevice_1_heap_0=8589934592 flags=0x01 DEVICE_LOCAL\n";
        var r = HardwareProbe.ParseReport(two);
        Assert.Equal("1002", r.Snapshot!.GraphicsVendorId);   //the first card leads, so its vendor steers the engine
        Assert.Equal("first + second", r.GpuName);
    }

    [Fact]
    public void Missing_installed_is_a_nullable_hole_not_a_failure()   //firmware can hide its modules, so installed can be missing and the snapshot still parses
    {
        var s = HardwareProbe.ParseReport("visible=33982058496\n").Snapshot;
        Assert.NotNull(s);
        Assert.Null(s!.InstalledBytes);
    }

    [Fact]
    public void Missing_visible_fails_the_parse()          //visible memory is the only value the parse requires.
    {
        Assert.Null(HardwareProbe.ParseReport("installed=137438953472\n").Snapshot);
    }

    [Fact]
    public void Garbage_lines_and_error_lines_are_ignored_not_fatal()
    {
        var s = HardwareProbe.ParseReport(
            "error_installed=RPC server unavailable\nvisible=33982058496\nnoise\n"
            + "vulkan=ok physical_devices=1\ndevice_0_name=x\ndevice_0_type=INTEGRATED_GPU (1)\n"
            + "device_0_vendor=0x1002 device_id=0x0\ndevice_0_heap_count=1 type_count=1\n"
            + "device_0_heap_0=notanumber flags=0x01 DEVICE_LOCAL\n").Snapshot;
        Assert.NotNull(s);
        Assert.Null(s!.InstalledBytes);
        Assert.Equal(GpuKind.None, s.GraphicsKind);         //unparseable heap bytes leave no heap rather than a zero heap
        Assert.Null(s.GraphicsMemoryBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n \n")]
    public void Degenerate_input_parses_to_null(string text) =>
        Assert.Null(HardwareProbe.ParseReport(text).Snapshot);                 //degenerate input stands in for an empty stdout read.

    [Fact]
    public void THE_CPU_NAME_COMES_OFF_ITS_OWN_LINE_AND_IS_ABSENT_WHEN_UNREAD()
    {
        //the parser keeps the cpu name's own spacing, since trimming is a display choice with its own tests
        var read = HardwareProbe.ParseReport("visible=1\ncpu=AMD CHIPS TEST APU 99 w/ Tester 1234X\n");
        Assert.Equal("AMD CHIPS TEST APU 99 w/ Tester 1234X", read.CpuName);

        Assert.Null(HardwareProbe.ParseReport("visible=1\nerror_cpu=RPC server unavailable\n").CpuName);
    }

    //the classifier's input must never hold a device or cpu name, so this test reads the record's own string fields. a name field added later fails here
    [Fact]
    public void NO_NAME_REACHES_THE_SNAPSHOT()
    {
        var r = HardwareProbe.ParseReport(
            "visible=1\ncpu=AMD CHIPS TEST APU 99\nvulkan=ok physical_devices=1\n"
            + "device_0_name=AMD Tester(TM) 1234X Graphics\ndevice_0_type=INTEGRATED_GPU (1)\n"
            + "device_0_vendor=0x1002 device_id=0x1234\ndevice_0_heap_count=1 type_count=1\n"
            + "device_0_heap_0=1073741824 flags=0x01 DEVICE_LOCAL\n");

        Assert.NotNull(r.CpuName);                             //the names must be read, so the check below is not vacuous.
        Assert.NotNull(r.GpuName);

        //the only string in the snapshot is the vendor id, four hex digits that cannot be a name
        var strings = typeof(HardwareSnapshot).GetProperties()
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => (string?)p.GetValue(r.Snapshot))
            .ToList();
        Assert.Equal(["1002"], strings);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "hwprobe", name);

    //a named report is read in place of the child, so a walk on any machine shows the report's machine and no process starts
    [Fact]
    public void A_NAMED_REPORT_IS_READ_AND_NO_CHILD_STARTS()
    {
        var children = 0;
        var outcome = HardwareProbe.Run(TimeSpan.FromSeconds(1), Fixture("discrete-32gb-8gb-vram.txt"), _ => { children++; return new(null, "child"); });

        Assert.Equal(0, children);
        var expected = HardwareProbe.ParseReport(File.ReadAllText(Fixture("discrete-32gb-8gb-vram.txt")));
        Assert.Equal("ok", outcome.Detail);
        Assert.Equal(expected.Snapshot, outcome.Snapshot);
        Assert.Equal(expected.GpuName, outcome.GpuName);
        Assert.Equal(GpuKind.Discrete, outcome.Snapshot!.GraphicsKind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WITH_NO_REPORT_NAMED_THE_CHILD_RUNS(string? named)
    {
        var children = 0;
        var outcome = HardwareProbe.Run(TimeSpan.FromSeconds(1), named, _ => { children++; return new(null, "child"); });

        Assert.Equal(1, children);
        Assert.Equal("child", outcome.Detail);
    }

    //a report that is missing or says nothing usable fails the way a child that printed nothing does, never with an exception
    [Fact]
    public void A_MISSING_OR_UNUSABLE_REPORT_IS_THE_GENERIC_PROBE_FAILURE()
    {
        var dir = Directory.CreateTempSubdirectory("gatto-hwreport-").FullName;
        try
        {
            var junk = Path.Combine(dir, "junk.txt");
            File.WriteAllText(junk, "not a report\n");
            foreach (var path in new[] { Path.Combine(dir, "missing.txt"), junk, dir })
            {
                var outcome = HardwareProbe.Run(TimeSpan.FromSeconds(1), path, _ => throw new InvalidOperationException("the child ran"));
                Assert.Null(outcome.Snapshot);
                Assert.Equal("hardware probe produced no usable report", outcome.Detail);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string OneCard(string coopmat, string vendor = "0x1002", string type = "DISCRETE_GPU (2)") => $$"""
        installed=34359738368
        visible=34281705472
        vulkan=ok physical_devices=1
        device_0_name=Tester TX Card
        device_0_type={{type}}
        device_0_vendor={{vendor}} device_id=0x1111
        {{coopmat}}
        device_0_heap_count=1 type_count=1
        device_0_heap_0=8573157376 flags=0x01 DEVICE_LOCAL
        """;

    [Theory]
    [InlineData("device_0_coopmat=nv2 extensions=200", "Nv2")]
    [InlineData("device_0_coopmat=khr extensions=220", "Khr")]
    [InlineData("device_0_coopmat=none extensions=148", "None")]
    [InlineData("device_0_coopmat=sideways extensions=148", "Unknown")]
    [InlineData("", "Unknown")]
    public void THE_COOPMAT_LINE_PARSES_TO_THE_KIND_AND_A_REPORT_WITHOUT_IT_IS_UNKNOWN(string line, string kind)
    {
        Assert.Equal(Enum.Parse<CoopmatKind>(kind), HardwareProbe.ParseReport(OneCard(line)).Snapshot!.GraphicsCoopmat);
    }

    //a list of none at all is a failed enumeration, and a failed reading must not send a card down the slow path
    [Fact]
    public void A_FAILED_ENUMERATION_READS_UNKNOWN_NOT_NONE()
    {
        Assert.Equal(CoopmatKind.Unknown, HardwareProbe.ParseReport(OneCard("device_0_coopmat=none extensions=0")).Snapshot!.GraphicsCoopmat);
    }

    private const string TwoCards = """
        installed=68719476736
        visible=68719476736
        vulkan=ok physical_devices=2
        device_0_name=Tester TX A
        device_0_type=DISCRETE_GPU (2)
        device_0_vendor=0x1002 device_id=0x1111
        device_0_coopmat=khr extensions=200
        device_0_heap_0=17179869184 flags=0x01 DEVICE_LOCAL
        device_1_name=Tester TX B
        device_1_type=DISCRETE_GPU (2)
        device_1_vendor=0x1002 device_id=0x1112
        device_1_coopmat=none extensions=148
        device_1_heap_0=8589934592 flags=0x01 DEVICE_LOCAL
        """;

    [Fact]
    public void TWO_CARDS_WITH_ONE_WITHOUT_MATRIX_CORES_READ_NONE()
    {
        Assert.Equal(CoopmatKind.None, HardwareProbe.ParseReport(TwoCards).Snapshot!.GraphicsCoopmat);
    }

    private const string PoolAndCard = """
        installed=137438953472
        visible=136524402688
        vulkan=ok physical_devices=2
        device_0_name=Tester Pool
        device_0_type=INTEGRATED_GPU (1)
        device_0_vendor=0x1002 device_id=0x1234
        device_0_coopmat=khr extensions=220
        device_0_heap_0=88643731456 flags=0x01 DEVICE_LOCAL
        device_1_name=Tester TX Card
        device_1_type=DISCRETE_GPU (2)
        device_1_vendor=0x1002 device_id=0x1111
        device_1_coopmat=none extensions=148
        device_1_heap_0=8573157376 flags=0x01 DEVICE_LOCAL
        """;

    [Fact]
    public void A_POOL_THE_SERVER_IS_PINNED_TO_CARRIES_ITS_OWN_READING()
    {
        var r = HardwareProbe.ParseReport(PoolAndCard);

        Assert.Equal(GpuKind.Integrated, r.Snapshot!.GraphicsKind);
        Assert.Equal(CoopmatKind.Khr, r.Snapshot.GraphicsCoopmat);
    }
}
