using System.Runtime.InteropServices;
using System.Text;

namespace Gatto.Cli.Hardware;

//the device type, the memory heaps and which card a device is, and no logical device. the suite never runs Dump, the live check is what proves this port. the loader has another file name on Linux and the same calls
internal static class VulkanReader
{
    private const string Loader = "vulkan-1.dll";

    static VulkanReader() => NativeLibrary.SetDllImportResolver(typeof(VulkanReader).Assembly, (name, assembly, path) =>
        name == Loader && OperatingSystem.IsLinux() ? NativeLibrary.Load("libvulkan.so.1", assembly, path) : IntPtr.Zero);

    //the ordinal of VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO
    private const uint InstanceCreateInfo = 1;

    //matches the C struct on x64, where the CLR aligns each pointer to 8
    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public uint SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr PApplicationInfo;
        public uint EnabledLayerCount;
        public IntPtr PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public IntPtr PpEnabledExtensionNames;
    }

    [DllImport(Loader)]
    private static extern int vkCreateInstance(ref VkInstanceCreateInfo info, IntPtr alloc, out IntPtr instance);

    [DllImport(Loader)]
    private static extern int vkEnumeratePhysicalDevices(IntPtr instance, ref uint count, IntPtr devices);

    [DllImport(Loader)]
    private static extern void vkGetPhysicalDeviceProperties(IntPtr device, IntPtr props);

    [DllImport(Loader)]
    private static extern void vkGetPhysicalDeviceProperties2(IntPtr device, IntPtr props);

    [DllImport(Loader)]
    private static extern void vkGetPhysicalDeviceMemoryProperties(IntPtr device, IntPtr props);

    [DllImport(Loader)]
    private static extern void vkDestroyInstance(IntPtr instance, IntPtr alloc);

    //the device's extension list, no layer and no logical device, which is where a card says whether it has matrix cores the engine can use
    [DllImport(Loader)]
    private static extern int vkEnumerateDeviceExtensionProperties(IntPtr device, IntPtr layerName, ref uint count, IntPtr props);

    //version 1.1, the first that tells which card a device is
    private const uint Api11 = (1u << 22) | (1u << 12);

    //the ordinals of the three structs that carry a card's identity and its driver's number
    private const int Properties2 = 1000059001, IdProperties = 1000071004, DriverProperties = 1000196000;

    //which card a device is and which driver lists it. the ids stay in this process, since one can name a single card in the world
    private sealed record Identity(string Uuid, string? Luid, uint Driver)
    {
        public bool SameCard(Identity other) => Uuid == other.Uuid || (Luid is not null && Luid == other.Luid);
    }

    //null when the loader or the device is older than 1.1 or the driver gives no id, and then the device counts as a card of its own
    private static Identity? IdentityOf(IntPtr device, uint api)
    {
        if (api < Api11) return null;
        const int idAt = 1024, driverAt = 1088, size = 1624;   //the properties need 840 bytes, the id's struct 64 and the driver's 536
        var chain = Marshal.AllocHGlobal(size);
        try
        {
            Zero(chain, size);
            Marshal.WriteInt32(chain, Properties2);
            Marshal.WriteIntPtr(chain, 8, chain + idAt);
            Marshal.WriteInt32(chain, idAt, IdProperties);
            Marshal.WriteIntPtr(chain, idAt + 8, chain + driverAt);
            Marshal.WriteInt32(chain, driverAt, DriverProperties);
            vkGetPhysicalDeviceProperties2(device, chain);

            var id = new byte[64];
            Marshal.Copy(chain + idAt, id, 0, id.Length);
            var uuid = id[16..32];
            if (uuid.All(b => b == 0)) return null;
            var luid = BitConverter.ToUInt32(id, 60) != 0 ? Convert.ToHexString(id, 48, 8) : null;
            return new(Convert.ToHexString(uuid), luid, (uint)Marshal.ReadInt32(chain, driverAt + 16));
        }
        catch (EntryPointNotFoundException) { return null; }
        finally { Marshal.FreeHGlobal(chain); }
    }

    //an instance that asks for 1.1, and a plain one from a loader that refuses it, on which the 1.1 call must not be made
    private static int CreateInstance(out IntPtr instance, out bool knows11)
    {
        var app = Marshal.AllocHGlobal(48);
        try
        {
            Zero(app, 48);
            Marshal.WriteInt32(app, 44, unchecked((int)Api11));
            var info = new VkInstanceCreateInfo { SType = InstanceCreateInfo, PApplicationInfo = app };
            knows11 = vkCreateInstance(ref info, IntPtr.Zero, out instance) == 0;
            if (knows11) return 0;
            info.PApplicationInfo = IntPtr.Zero;
            return vkCreateInstance(ref info, IntPtr.Zero, out instance);
        }
        finally { Marshal.FreeHGlobal(app); }
    }

    //the extension record is a 256-byte name then a 4-byte version
    private const int ExtensionStride = 260;

    //the engine picks its attention path by these two: coopmat2 first, then KHR coopmat, else the scalar shaders
    private const string KhrCoopmat = "VK_KHR_cooperative_matrix";
    private const string NvCoopmat2 = "VK_NV_cooperative_matrix2";

    //the extension names a device offers, empty when the enumeration fails, so a missing reading prints as none rather than a crash
    private static HashSet<string> Extensions(IntPtr device)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        if (vkEnumerateDeviceExtensionProperties(device, IntPtr.Zero, ref count, IntPtr.Zero) != 0 || count == 0 || count > 4096) return names;
        var buffer = Marshal.AllocHGlobal((int)count * ExtensionStride);
        try
        {
            Zero(buffer, (int)count * ExtensionStride);
            if (vkEnumerateDeviceExtensionProperties(device, IntPtr.Zero, ref count, buffer) != 0) return names;
            for (var i = 0; i < count; i++)
                if (Marshal.PtrToStringUTF8(buffer + i * ExtensionStride) is { Length: > 0 } name) names.Add(name);
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return names;
    }

    //the VkPhysicalDeviceType ordinal as the word the report prints. an unknown code keeps its number so a new kind arrives visibly
    private static string Kind(uint t) => t switch
    {
        0 => "OTHER",
        1 => "INTEGRATED_GPU",
        2 => "DISCRETE_GPU",
        3 => "VIRTUAL_GPU",
        4 => "CPU",
        _ => "UNKNOWN_" + t,
    };

    //the report's [4] section, and it never throws, every failure comes back as a failure line
    public static string Dump()
    {
        var sb = new StringBuilder();
        var instance = IntPtr.Zero;
        try
        {
            var hr = CreateInstance(out instance, out var knows11);
            if (hr != 0)
            {
                sb.AppendLine("vulkan=create_instance_failed result=" + hr);
                return sb.ToString();
            }

            uint count = 0;
            vkEnumeratePhysicalDevices(instance, ref count, IntPtr.Zero);
            sb.AppendLine("vulkan=ok physical_devices=" + count);
            if (count == 0) return sb.ToString();

            var list = Marshal.AllocHGlobal((int)count * IntPtr.Size);
            var props = Marshal.AllocHGlobal(2048);   //the props buffer holds VkPhysicalDeviceProperties, about 824 bytes
            var mem = Marshal.AllocHGlobal(1024);     //the memory buffer holds VkPhysicalDeviceMemoryProperties, 520 bytes
            try
            {
                vkEnumeratePhysicalDevices(instance, ref count, list);
                var seen = new List<(Identity? Id, int Card)>();
                for (uint i = 0; i < count; i++)
                {
                    var device = Marshal.ReadIntPtr(list, (int)i * IntPtr.Size);

                    //the properties are read by offset, five ints then deviceName, so the limits struct behind them needs no description
                    Zero(props, 2048);
                    vkGetPhysicalDeviceProperties(device, props);
                    var api = (uint)Marshal.ReadInt32(props, 0);
                    var driver = (uint)Marshal.ReadInt32(props, 4);
                    var vendor = (uint)Marshal.ReadInt32(props, 8);
                    var deviceId = (uint)Marshal.ReadInt32(props, 12);
                    var type = (uint)Marshal.ReadInt32(props, 16);
                    //read the name as UTF-8, the spec says so and PtrToStringAnsi would decode through the ANSI codepage
                    var name = Marshal.PtrToStringUTF8(props + 20);

                    sb.AppendLine($"device_{i}_name={name}");
                    sb.AppendLine($"device_{i}_type={Kind(type)} ({type})");
                    sb.AppendLine($"device_{i}_vendor=0x{vendor:X4} device_id=0x{deviceId:X4}");
                    sb.AppendLine($"device_{i}_api={(api >> 22) & 0x7F}.{(api >> 12) & 0x3FF}.{api & 0xFFF}"
                        + $" driver_raw={driver}");

                    //a card that two drivers list appears twice, so a later listing says which one it repeats
                    var identity = knows11 ? IdentityOf(device, api) : null;
                    var first = identity is null ? -1 : seen.FindIndex(s => s.Id is not null && s.Id.SameCard(identity));
                    if (first >= 0) first = seen[first].Card;   //a third listing names the first one too
                    seen.Add((identity, first >= 0 ? first : (int)i));
                    if (identity is not null) sb.AppendLine($"device_{i}_driver={identity.Driver}");
                    if (first >= 0) sb.AppendLine($"device_{i}_same_as={first}");

                    //what the engine's flash attention can use on this device, read from the extension list rather than guessed from the name
                    var ext = Extensions(device);
                    sb.AppendLine($"device_{i}_coopmat=" + (ext.Contains(NvCoopmat2) ? "nv2" : ext.Contains(KhrCoopmat) ? "khr" : "none")
                        + $" extensions={ext.Count}");

                    //the memory properties by offset, and the heap array starts at 264 because VkMemoryHeap needs 8-byte alignment
                    Zero(mem, 1024);
                    vkGetPhysicalDeviceMemoryProperties(device, mem);
                    var typeCount = (uint)Marshal.ReadInt32(mem, 0);
                    var heapCount = (uint)Marshal.ReadInt32(mem, 260);
                    sb.AppendLine($"device_{i}_heap_count={heapCount} type_count={typeCount}");

                    for (uint h = 0; h < heapCount && h < 16; h++)
                    {
                        var size = (ulong)Marshal.ReadInt64(mem, 264 + (int)h * 16);
                        var flags = (uint)Marshal.ReadInt32(mem, 264 + (int)h * 16 + 8);
                        //test the flags by bit (bit 0 is device-local), an equality test would find nothing
                        var words = (flags & 1) != 0 ? "DEVICE_LOCAL" : "-";
                        if ((flags & 2) != 0) words += "|MULTI_INSTANCE";
                        sb.AppendLine($"device_{i}_heap_{h}={size} flags=0x{flags:X2} {words}");
                    }

                    for (uint t = 0; t < typeCount && t < 32; t++)
                    {
                        var propertyFlags = (uint)Marshal.ReadInt32(mem, 4 + (int)t * 8);
                        var heapIndex = (uint)Marshal.ReadInt32(mem, 4 + (int)t * 8 + 4);
                        sb.AppendLine($"device_{i}_type_{t}=heap {heapIndex} flags=0x{propertyFlags:X4}");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(props);
                Marshal.FreeHGlobal(mem);
            }
        }
        catch (DllNotFoundException)
        {
            //no loader means no vendor driver on Windows, every vendor installs it with the driver
            sb.AppendLine("vulkan=absent (" + (OperatingSystem.IsLinux() ? "libvulkan.so.1 not found: no Vulkan loader)" : "vulkan-1.dll not found: no vendor GPU driver)"));
        }
        catch (Exception ex)
        {
            //the vulkan=error line can come after a vulkan=ok, so it overwrites the earlier verdict
            sb.AppendLine($"vulkan=error {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (instance != IntPtr.Zero)
            {
                try { vkDestroyInstance(instance, IntPtr.Zero); } catch { }
            }
        }

        return sb.ToString();
    }

    //byte by byte to the length given, since an extension list is not always a multiple of eight long
    internal static void Zero(IntPtr buffer, int bytes) => Marshal.Copy(new byte[bytes], 0, buffer, bytes);
}
