using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Read-only Vulkan capability dump, to answer "could a different driver put us on Swappy's
// GoogleDisplayTiming path instead of the Fallback we are provably on" with facts instead of driver
// folklore.
//
// Everything here is a query, nothing is created or mutated:
//  - vkEnumerateInstanceVersion gives the API level this process sees, which is what "is this a 1.3
//    driver" actually means from inside the app. It is a core/loader entry point (Vulkan 1.1+), so a
//    missing symbol is itself reported rather than assumed.
//  - vkEnumerateInstanceExtensionProperties(null, …) is the loader's view of this process. Note what
//    it CANNOT answer: VK_GOOGLE_display_timing is a DEVICE extension, so it is not supposed to appear
//    in an instance list at all, and its absence here proves nothing about the driver. The decisive
//    readout is "[SwappyProv] gdt_global=/gdt_device=" — Godot hands Swappy the full
//    vkEnumerateDeviceExtensionProperties result (drivers/vulkan/rendering_device_driver_vulkan.cpp:582),
//    so if the driver offers GDT, Swappy asks for those entry points and we see the resolve. Measured
//    Fallback fingerprint for the no-GDT branch: one injected-fence vkQueueSubmit + vkWaitForFences +
//    vkGetFenceStatus per frame from a non-presenting thread (TASK-051 F130).
//  - /proc/self/maps shows which driver object is really mapped (e.g. a vendor vulkan.adreno.so).
//    A driver swap would have to change that mapping, so it is the cheapest way to see the target.
//
// One-shot on the first sampled frame; results are chunked because logcat truncates long lines.
public static class VulkanCapabilityProbe
{
    private const int ExtensionNameBytes = 256;
    private const int ExtensionPropertiesBytes = 260; // char[256] + uint32, 4-byte alignment
    private const int MaxExtensions = 256;
    private const int NamesPerLine = 8;

    private static bool _armed;
    private static bool _enabled;
    private static bool _done;
    private static bool _broken;

    [DllImport("libvulkan.so", EntryPoint = "vkEnumerateInstanceExtensionProperties")]
    private static extern int EnumerateInstanceExtensionProperties(string layerName, ref uint count, IntPtr properties);

    [DllImport("libvulkan.so", EntryPoint = "vkEnumerateInstanceVersion")]
    private static extern int EnumerateInstanceVersion(ref uint version);

    public static void Sample(int frame, double frameMs)
    {
        if (_broken || _done)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_vulkan_caps", false);
            if (!_enabled)
                return;
        }

        try
        {
            _done = true;
            ReportVersion();
            ReportExtensions();
            ReportMappedDrivers();
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[VkCaps] disabled: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void ReportVersion()
    {
        uint version = 0U;
        try
        {
            int result = EnumerateInstanceVersion(ref version);
            if (result != 0)
            {
                PatchHelper.Log($"[VkCaps] vkEnumerateInstanceVersion failed VkResult={result}");
                return;
            }
        }
        catch (EntryPointNotFoundException)
        {
            PatchHelper.Log("[VkCaps] vkEnumerateInstanceVersion absent (loader predates Vulkan 1.1)");
            return;
        }
        PatchHelper.Log($"[VkCaps] api_version={(version >> 22)}.{(version >> 12) & 0x3FF}.{version & 0xFFF}");
    }

    private static void ReportExtensions()
    {
        uint count = 0U;
        if (EnumerateInstanceExtensionProperties(null, ref count, IntPtr.Zero) != 0)
        {
            PatchHelper.Log("[VkCaps] extension count query failed");
            return;
        }

        uint reportable = Math.Min(count, MaxExtensions);
        IntPtr buffer = Marshal.AllocHGlobal((nint)(ExtensionPropertiesBytes * reportable));
        var names = new List<string>((int)reportable);
        try
        {
            uint filled = reportable;
            if (EnumerateInstanceExtensionProperties(null, ref filled, buffer) != 0)
            {
                PatchHelper.Log($"[VkCaps] extension list query failed count={count}");
                return;
            }
            for (uint i = 0U; i < filled; i++)
            {
                IntPtr entry = IntPtr.Add(buffer, (int)(i * ExtensionPropertiesBytes));
                string name = Marshal.PtrToStringAnsi(entry, ExtensionNameBytes)?.TrimEnd('\0');
                if (!string.IsNullOrEmpty(name))
                    names.Add(name);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        bool displayTiming = names.Contains("VK_GOOGLE_display_timing");
        PatchHelper.Log($"[VkCaps] instance_extensions total={count} reported={names.Count}"
            + $" gdt_in_instance_list={(displayTiming ? "yes" : "no")} (device extension, \"no\" is expected)"
            + $" google_count={names.FindAll(n => n.StartsWith("VK_GOOGLE", StringComparison.Ordinal)).Count}");

        var line = new StringBuilder("[VkCaps] ext");
        for (int i = 0; i < names.Count; i++)
        {
            line.Append(' ').Append(names[i]);
            if ((i + 1) % NamesPerLine == 0 || i + 1 == names.Count)
            {
                PatchHelper.Log(line.ToString());
                line.Clear().Append("[VkCaps] ext");
            }
        }
    }

    private static void ReportMappedDrivers()
    {
        try
        {
            var found = new List<string>();
            foreach (string raw in System.IO.File.ReadAllLines("/proc/self/maps"))
            {
                int path = raw.LastIndexOf('/');
                if (path < 0)
                    continue;
                string file = raw.Substring(path);
                if (!file.Contains("vulkan", StringComparison.OrdinalIgnoreCase)
                    && !file.Contains("adreno", StringComparison.OrdinalIgnoreCase)
                    && !file.Contains("turnip", StringComparison.OrdinalIgnoreCase)
                    && !file.Contains("freedreno", StringComparison.OrdinalIgnoreCase))
                    continue;
                string trimmed = file.TrimStart('/');
                if (!found.Contains(trimmed))
                    found.Add(trimmed);
            }
            PatchHelper.Log($"[VkCaps] mapped_driver_objects={found.Count} list={string.Join(",", found)}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VkCaps] maps unreadable: {exception.Message}");
        }
    }
}
