using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace STS2Mobile.DevTools;

// Stands in Swappy's own seam to Vulkan: it hands over the VkSwapchainKHR and attributes the frame's
// blocking time.
//
// The pacing fixes (SwappyVk_resetFramePacing and friends) take a VkSwapchainKHR that only the Vulkan
// driver owns, and Godot gives no C# surface for it. Swappy does not link libvulkan itself: it
// resolves every entry point it uses once, at the first swapchain init, through a replaceable
// provider (SwappyVk_setFunctionProvider -> LoadVulkanFunctions), and the device-level
// vkQueuePresentKHR it asks for carries the swapchain in VkPresentInfoKHR::pSwapchains. Taking over
// that seam therefore yields the handle, and at the same time a per-frame view of which Vulkan calls
// Swappy makes and how long it blocks inside them - which is what separates "the pacer is waiting on
// fences" from "the pacer chose to sleep until its own deadline".
//
// Everything here records and forwards. No returned pointer is invented, no call is skipped, and no
// pacing decision is changed. Logging is deferred to Sample() because the provider is queried during
// engine startup, before GodotSharp's print path exists.
public static class SwappySwapchainCapture
{
    // VkPresentInfoKHR on LP64: sType(4) pad(4) pNext(8) waitSemaphoreCount(4) pad(4)
    // pWaitSemaphores(8) swapchainImageCount(4) pad(4) pSwapchains(8) ...
    private const int SwapchainCountOffset = 32;
    private const int SwapchainsPointerOffset = 40;

    private const int RtldNow = 0x2;
    private const int VkNotReady = 2;
    private const int MaxNameLog = 40;
    private const int SampleEveryMs = 5000;
    private const int MaxSampleDumps = 4000;

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_setFunctionProvider")]
    private static extern void SetFunctionProvider(IntPtr provider);

    [DllImport("libc.so", EntryPoint = "dlopen")]
    private static extern IntPtr Dlopen(string filename, int flags);

    [DllImport("libc.so", EntryPoint = "dlsym")]
    private static extern IntPtr Dlsym(IntPtr handle, string symbol);

    // Swappy's targets are CLOCK_MONOTONIC nanoseconds, so block times are measured on that same clock.
    [DllImport("libc.so", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clockId, long[] timespec);

    // Thread identity for the fence accounting. Measured in the disassembly, lastFrameIsCompleted() -
    // what the pacer polls during its own wait - makes no Vulkan call, so any vkWaitForFences blocking
    // belongs to Swappy's fence thread and must not be billed to the presenting thread.
    [DllImport("libc.so", EntryPoint = "pthread_self")]
    private static extern IntPtr PthreadSelf();

    private const int ClockMonotonic = 1;
    private static readonly long[] ClockBuffer = new long[2];

    private static long MonoNanoseconds()
    {
        return ClockGetTime(ClockMonotonic, ClockBuffer) == 0
            ? ClockBuffer[0] * 1000000000L + ClockBuffer[1]
            : 0L;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeProvider
    {
        public IntPtr Init;
        public IntPtr GetProcAddr;
        public IntPtr Close;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool InitCallback();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetProcAddrCallback(IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseCallback();

    // PFN_vkGetDeviceProcAddr plus the commands Swappy uses per frame, as Swappy will call them.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr DeviceProcAddrCallback(IntPtr device, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int QueuePresentCallback(IntPtr queue, IntPtr presentInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WaitForFencesCallback(IntPtr device, uint fenceCount, IntPtr fences,
        uint waitAll, ulong timeout);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FenceStatusCallback(IntPtr device, IntPtr fence);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResetFencesCallback(IntPtr device, uint fenceCount, IntPtr fences);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int QueueSubmitCallback(IntPtr queue, uint submitCount, IntPtr submits, IntPtr fence);

    // Swappy keeps these raw pointers for the life of the process, so the delegates behind them must
    // never be collected.
    private static readonly InitCallback InitHandler = OnInit;
    private static readonly GetProcAddrCallback GetProcAddrHandler = OnGetProcAddr;
    private static readonly CloseCallback CloseHandler = OnClose;
    private static readonly DeviceProcAddrCallback DeviceProcAddrHandler = OnGetDeviceProcAddr;
    private static readonly QueuePresentCallback QueuePresentHandler = OnQueuePresent;
    private static readonly WaitForFencesCallback WaitForFencesHandler = OnWaitForFences;
    private static readonly FenceStatusCallback FenceStatusHandler = OnGetFenceStatus;
    private static readonly ResetFencesCallback ResetFencesHandler = OnResetFences;
    private static readonly QueueSubmitCallback QueueSubmitHandler = OnQueueSubmit;

    private static readonly List<string> LoggedNames = new List<string>(MaxNameLog);
    private static readonly List<string> _unresolved = new List<string>(8);

    private static NativeProvider _provider;
    private static IntPtr _providerBlock = IntPtr.Zero;

    private static IntPtr _libVulkan = IntPtr.Zero;
    private static IntPtr _realGetDeviceProcAddr = IntPtr.Zero;
    private static IntPtr _realGetInstanceProcAddr = IntPtr.Zero;
    private static DeviceProcAddrCallback _deviceProcAddrForward;
    private static QueuePresentCallback _presentForward;
    private static WaitForFencesCallback _waitForFencesForward;
    private static FenceStatusCallback _fenceStatusForward;
    private static ResetFencesCallback _resetFencesForward;
    private static QueueSubmitCallback _queueSubmitForward;

    private static bool _installed;
    private static bool _broken;
    private static bool _consulted;
    private static string _installStage = "";
    private static string _installError = "";

    private static int _lookups;

    // Whether Swappy could resolve the VK_GOOGLE_display_timing entry points, per lookup level. NULL here
    // is the observable consequence of Godot's device-extension negotiation: rendering_device_driver_
    // vulkan.cpp:595-600 only enables a Swappy-required extension if that name is already in Godot's own
    // requested list, and VK_GOOGLE_display_timing never is (TASK-051 F136). Without it Swappy must use
    // the injected-fence Fallback, whose self-measured latency is what locks the plateau.
    private static string _gdtGlobal = "unrequested";
    private static string _gdtDevice = "unrequested";
    private static int _deviceRequests;
    private static int _presents;
    private static int _captures;
    private static int _forwardFailures;
    private static int _closeCalls;
    private static int _callbackErrors;
    private static ulong _swapchain;
    private static IntPtr _deviceOfPresent = IntPtr.Zero;
    private static IntPtr _presentThread = IntPtr.Zero;
    private static ulong _lastSampleMs;
    private static int _sampleDumps;

    // Vulkan block time, accumulated between two Sample() dumps so it can be compared per frame
    // against the wait the tracer reports for the same period.
    private static int _fenceCalls;
    private static long _fenceNs;
    private static long _fenceNsLongest;
    private static int _fenceCallsMain;
    private static long _fenceNsMain;
    private static long _fenceNsLongestMain;
    // A window can mix call sites, so reporting only the smallest timeout seen would hide a partial
    // change: after one set, the log showed a single window at 100ms and every later window at 50ms,
    // which a minimum cannot distinguish from "some waits at 100, others at 50".
    private static readonly Dictionary<ulong, int> _timeoutCounts = new Dictionary<ulong, int>(4);
    private static int _fenceMulti;
    private static int _statusCalls;
    private static int _statusNotReady;
    private static int _submits;
    private static int _submitsWithFence;
    private static int _resetCalls;
    private static int _presentsSinceDump;

    public static void Install(string stage)
    {
        if (_installed || _broken)
            return;

        _installed = true;
        _installStage = stage;

        // No logging here: this runs from the assembly's module initializer, before GodotSharp's
        // native callbacks exist. Everything is reported later, by Sample().
        try
        {
            _libVulkan = Dlopen("libvulkan.so", RtldNow);
            if (_libVulkan == IntPtr.Zero)
            {
                _broken = true;
                _installError = "dlopen(libvulkan.so) returned null";
                return;
            }

            _realGetDeviceProcAddr = Resolve("vkGetDeviceProcAddr");
            _realGetInstanceProcAddr = Resolve("vkGetInstanceProcAddr");

            _presentForward = (QueuePresentCallback)Bind("vkQueuePresentKHR", typeof(QueuePresentCallback));
            _waitForFencesForward = (WaitForFencesCallback)Bind("vkWaitForFences", typeof(WaitForFencesCallback));
            _fenceStatusForward = (FenceStatusCallback)Bind("vkGetFenceStatus", typeof(FenceStatusCallback));
            _resetFencesForward = (ResetFencesCallback)Bind("vkResetFences", typeof(ResetFencesCallback));
            _queueSubmitForward = (QueueSubmitCallback)Bind("vkQueueSubmit", typeof(QueueSubmitCallback));
            _deviceProcAddrForward = _realGetDeviceProcAddr != IntPtr.Zero
                ? (DeviceProcAddrCallback)Marshal.GetDelegateForFunctionPointer(
                    _realGetDeviceProcAddr, typeof(DeviceProcAddrCallback))
                : null;

            if (_presentForward == null)
            {
                _broken = true;
                _installError = "vkQueuePresentKHR could not be resolved";
                return;
            }

            _provider = new NativeProvider
            {
                Init = Marshal.GetFunctionPointerForDelegate(InitHandler),
                GetProcAddr = Marshal.GetFunctionPointerForDelegate(GetProcAddrHandler),
                Close = Marshal.GetFunctionPointerForDelegate(CloseHandler),
            };
            _providerBlock = Marshal.AllocHGlobal(Marshal.SizeOf<NativeProvider>());
            Marshal.StructureToPtr(_provider, _providerBlock, false);

            SetFunctionProvider(_providerBlock);
        }
        catch (Exception exception)
        {
            _broken = true;
            _installError = $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    public static void Sample()
    {
        if (!_installed || _broken)
            return;

        ulong now = Time.GetTicksMsec();
        if (_sampleDumps >= MaxSampleDumps || (_lastSampleMs != 0UL && now - _lastSampleMs < SampleEveryMs))
            return;
        _lastSampleMs = now;
        _sampleDumps++;

        if (_installError.Length > 0)
        {
            PatchHelper.Log($"[SwappyProv] install failed at stage={_installStage}: {_installError}");
            return;
        }

        if (_sampleDumps == 1)
        {
            PatchHelper.Log($"[SwappyProv] requests stage={_installStage} n={LoggedNames.Count}: "
                + string.Join(" | ", LoggedNames));
            if (_unresolved.Count > 0)
                PatchHelper.Log($"[SwappyProv] unresolved: {string.Join(" | ", _unresolved)}");
        }

        PatchHelper.Log($"[SwappyProv] presents={_presents} captures={_captures}"
            + $" swapchain={Address(unchecked((IntPtr)(long)_swapchain))} consulted={(_consulted ? "yes" : "NO")}"
            + $" lookups={_lookups} device_requests={_deviceRequests} fails={_forwardFailures}"
            + $" closes={_closeCalls} errors={_callbackErrors}"
            + $" gdt_global={_gdtGlobal} gdt_device={_gdtDevice}");

        int frames = _presentsSinceDump > 0 ? _presentsSinceDump : 1;
        PatchHelper.Log($"[SwappyFence] frames={_presentsSinceDump} submit={_submits / (double)frames:F2}/frame"
            + $" submit_with_fence={_submitsWithFence} reset_calls={_resetCalls}"
            + $" wait_calls={_fenceCalls} fence_ms_total={_fenceNs / 1000000.0:F1}"
            + $" longest={_fenceNsLongest / 1000000.0:F2}"
            + $" on_present_thread={_fenceCallsMain}/{_fenceNsMain / 1000000.0:F1}ms"
            + $" longest_main={_fenceNsLongestMain / 1000000.0:F2}"
            + $" multi_fence={_fenceMulti}"
            + $" timeouts={FormatTimeouts()}"
            + $" status_calls={_statusCalls} not_ready={_statusNotReady}");

        _fenceCalls = 0;
        _fenceNs = 0L;
        _fenceNsLongest = 0L;
        _fenceCallsMain = 0;
        _fenceNsMain = 0L;
        _fenceNsLongestMain = 0L;
        _timeoutCounts.Clear();
        _statusCalls = 0;
        _statusNotReady = 0;
        _submits = 0;
        _submitsWithFence = 0;
        _resetCalls = 0;
        _presentsSinceDump = 0;
    }

    // The handle Swappy presents to, 0 until the first present has been seen. Captures counts how many
    // times it changed, which is how a consumer notices a swapchain recreation even if the allocator
    // handed back the same address.
    public static bool HasSwapchain => _swapchain != 0UL;
    public static ulong Swapchain => _swapchain;
    public static int Captures => _captures;

    private static bool OnInit()
    {
        _consulted = true;
        // Returning false would abort Swappy's own function loading, so never do it.
        return true;
    }

    private static void OnClose()
    {
        // Swappy calls close() on the provider it is replacing, so a non-zero count means we installed
        // after the default provider had already been in charge.
        _closeCalls++;
    }

    private static IntPtr OnGetProcAddr(IntPtr namePointer)
    {
        _consulted = true;
        string name = "";
        try
        {
            _lookups++;
            name = Marshal.PtrToStringUTF8(namePointer) ?? "";
            NoteName("global:" + name);

            if (name == "vkGetDeviceProcAddr" && _deviceProcAddrForward != null)
                return Marshal.GetFunctionPointerForDelegate(DeviceProcAddrHandler);

            IntPtr wrapped = MaybeWrapped(name);
            if (wrapped != IntPtr.Zero)
                return wrapped;

            IntPtr resolved = Resolve(name);
            NoteDisplayTimingLookup(ref _gdtGlobal, name, resolved);
            return resolved;
        }
        catch (Exception)
        {
            _callbackErrors++;
            // Swappy is about to call whatever we hand back; a null it does not expect would be a
            // crash, so on any failure forward the real address instead of our seam.
            return name.Length > 0 ? Resolve(name) : IntPtr.Zero;
        }
    }

    private static IntPtr OnGetDeviceProcAddr(IntPtr device, IntPtr namePointer)
    {
        string name = "";
        try
        {
            _deviceRequests++;
            name = Marshal.PtrToStringUTF8(namePointer) ?? "";
            NoteName("device:" + name);

            if (name == "vkQueuePresentKHR")
                _deviceOfPresent = device;

            IntPtr wrapped = MaybeWrapped(name);
            if (wrapped != IntPtr.Zero)
                return wrapped;
        }
        catch (Exception)
        {
            _callbackErrors++;
        }

        IntPtr deviceResolved = _deviceProcAddrForward != null
            ? _deviceProcAddrForward(device, namePointer)
            : Resolve(name);
        NoteDisplayTimingLookup(ref _gdtDevice, name, deviceResolved);
        return deviceResolved;
    }

    // Records whether a VK_GOOGLE_display_timing entry point resolved, keeping the worse answer if the
    // two names disagree. Called from the provider seam, so it must not throw and must not allocate more
    // than it already does for every other lookup.
    private static void NoteDisplayTimingLookup(ref string slot, string name, IntPtr resolved)
    {
        if (name.Length == 0 || !name.EndsWith("GOOGLE", StringComparison.Ordinal))
            return;
        string state = resolved == IntPtr.Zero ? "NULL" : "ok";
        if (slot != "NULL")
            slot = state;
    }

    // Runs once per presented frame on the render thread inside Swappy's present. It must never throw
    // and must always forward, because the present it stands in for is the frame's only one.
    private static int OnQueuePresent(IntPtr queue, IntPtr presentInfo)
    {
        try
        {
            _presents++;
            _presentsSinceDump++;
            if (_presentThread == IntPtr.Zero)
                _presentThread = PthreadSelf();

            if (presentInfo != IntPtr.Zero)
            {
                uint count = unchecked((uint)Marshal.ReadInt32(presentInfo, SwapchainCountOffset));
                if (count > 0U)
                {
                    IntPtr array = Marshal.ReadIntPtr(presentInfo, SwapchainsPointerOffset);
                    if (array != IntPtr.Zero)
                    {
                        ulong handle = unchecked((ulong)Marshal.ReadInt64(array));
                        if (handle != 0UL && handle != _swapchain)
                        {
                            bool first = _swapchain == 0UL;
                            _swapchain = handle;
                            _captures++;
                            if (first)
                                NoteName("swapchain " + Address(unchecked((IntPtr)(long)handle)));
                        }
                    }
                }
            }
        }
        catch
        {
            _callbackErrors++;
            // Recording only: swallow anything here rather than lose the present.
        }

        return Forward(_presentForward, queue, presentInfo);
    }

    private static int OnWaitForFences(IntPtr device, uint fenceCount, IntPtr fences, uint waitAll,
        ulong timeout)
    {
        long start = MonoNanoseconds();
        int result = _waitForFencesForward != null
            ? _waitForFencesForward(device, fenceCount, fences, waitAll, timeout)
            : Fail();
        try
        {
            long elapsed = MonoNanoseconds() - start;
            _fenceCalls++;
            _fenceNs += elapsed;
            if (elapsed > _fenceNsLongest)
                _fenceNsLongest = elapsed;
            if (_presentThread != IntPtr.Zero && PthreadSelf() == _presentThread)
            {
                _fenceCallsMain++;
                _fenceNsMain += elapsed;
                if (elapsed > _fenceNsLongestMain)
                    _fenceNsLongestMain = elapsed;
            }
            if (_timeoutCounts.Count < 8 || _timeoutCounts.ContainsKey(timeout))
            {
                int seen;
                _timeoutCounts.TryGetValue(timeout, out seen);
                _timeoutCounts[timeout] = seen + 1;
            }
            if (fenceCount > 1U)
                _fenceMulti++;
        }
        catch
        {
            _callbackErrors++;
        }

        return result;
    }

    private static int OnGetFenceStatus(IntPtr device, IntPtr fence)
    {
        int result = _fenceStatusForward != null ? _fenceStatusForward(device, fence) : Fail();
        try
        {
            _statusCalls++;
            if (result == VkNotReady)
                _statusNotReady++;
        }
        catch
        {
            _callbackErrors++;
        }

        return result;
    }

    private static int OnResetFences(IntPtr device, uint fenceCount, IntPtr fences)
    {
        int result = _resetFencesForward != null ? _resetFencesForward(device, fenceCount, fences) : Fail();
        try
        {
            _resetCalls++;
        }
        catch
        {
            _callbackErrors++;
        }

        return result;
    }

    private static int OnQueueSubmit(IntPtr queue, uint submitCount, IntPtr submits, IntPtr fence)
    {
        try
        {
            _submits++;
            if (fence != IntPtr.Zero)
                _submitsWithFence++;
        }
        catch
        {
            _callbackErrors++;
        }

        return _queueSubmitForward != null ? _queueSubmitForward(queue, submitCount, submits, fence) : Fail();
    }

    private static IntPtr MaybeWrapped(string name)
    {
        switch (name)
        {
            case "vkQueuePresentKHR":
                return Pointer(QueuePresentHandler, _presentForward);
            case "vkWaitForFences":
                return Pointer(WaitForFencesHandler, _waitForFencesForward);
            case "vkGetFenceStatus":
                return Pointer(FenceStatusHandler, _fenceStatusForward);
            case "vkResetFences":
                return Pointer(ResetFencesHandler, _resetFencesForward);
            case "vkQueueSubmit":
                return Pointer(QueueSubmitHandler, _queueSubmitForward);
            default:
                return IntPtr.Zero;
        }
    }

    // Only ever hand out a wrapper if its forward exists: a wrapper that cannot forward would stop the
    // frame instead of measuring it.
    private static IntPtr Pointer(Delegate handler, Delegate forward)
    {
        return forward != null ? Marshal.GetFunctionPointerForDelegate(handler) : IntPtr.Zero;
    }

    private static int Forward(QueuePresentCallback forward, IntPtr queue, IntPtr presentInfo)
    {
        if (forward == null)
            return Fail();
        return forward(queue, presentInfo);
    }

    private static int Fail()
    {
        _forwardFailures++;
        return -3; // VK_ERROR_INITIALIZATION_FAILED
    }

    // Every distinct timeout value seen among this window's vkWaitForFences calls, with its count.
    private static string FormatTimeouts()
    {
        if (_timeoutCounts.Count == 0)
            return "none";

        List<string> parts = new List<string>(_timeoutCounts.Count);
        foreach (KeyValuePair<ulong, int> entry in _timeoutCounts)
        {
            parts.Add(entry.Key > 1000000000000UL
                ? $"infinite x{entry.Value}"
                : $"{entry.Key / 1000000.0:F1}ms x{entry.Value}");
        }

        return string.Join("|", parts);
    }

    private static Delegate Bind(string name, Type delegateType)
    {
        IntPtr address = Resolve(name);
        return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(address, delegateType);
    }

    private static IntPtr Resolve(string name)
    {
        if (name.Length == 0)
            return IntPtr.Zero;

        IntPtr address = _libVulkan != IntPtr.Zero ? Dlsym(_libVulkan, name) : IntPtr.Zero;
        if (address == IntPtr.Zero && _realGetInstanceProcAddr != IntPtr.Zero)
        {
            var instanceProcAddr = (GetInstanceProcAddrShim)Marshal.GetDelegateForFunctionPointer(
                _realGetInstanceProcAddr, typeof(GetInstanceProcAddrShim));
            address = instanceProcAddr(IntPtr.Zero, name);
        }

        if (address == IntPtr.Zero && !_unresolved.Contains(name))
            _unresolved.Add(name);

        return address;
    }

    private static void NoteName(string name)
    {
        if (LoggedNames.Count >= MaxNameLog || LoggedNames.Contains(name))
            return;
        LoggedNames.Add(name);
    }

    private static string Address(IntPtr pointer)
    {
        return $"0x{pointer.ToInt64():x}";
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetInstanceProcAddrShim(
        IntPtr instance, [MarshalAs(UnmanagedType.LPStr)] string name);
}
