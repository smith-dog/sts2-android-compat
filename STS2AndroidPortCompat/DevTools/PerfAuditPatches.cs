using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace STS2Mobile.DevTools;

/// <summary>
/// Timing seams for PerfAuditRecorder. Every patch is measurement only: a prefix stamps engine ticks,
/// a postfix reports the elapsed time. Nothing is skipped, reordered or retried.
/// The seams are the ones the reload path actually runs through: the room swap, the combat room's
/// synchronous build (encounter scene + one node per creature), the synchronous asset loads that
/// bypass the preload cache, the cache unloads, and the per-frame asset-session pump that finalises
/// (uploads) threaded loads on the main thread.
/// </summary>
public static class PerfAuditPatches
{
    [ThreadStatic] private static ulong[] _stack;
    [ThreadStatic] private static int _depth;

    private static void Push()
    {
        _stack ??= new ulong[16];
        if (_depth < _stack.Length)
            _stack[_depth] = Time.GetTicksUsec();
        _depth++;
    }

    private static double Pop()
    {
        if (_depth <= 0)
            return 0.0;
        _depth--;
        if (_stack == null || _depth >= _stack.Length)
            return 0.0;
        return (Time.GetTicksUsec() - _stack[_depth]) / 1000.0;
    }

    [ThreadStatic] private static bool _inSwap;
    [ThreadStatic] private static ulong[] _swapStack;
    [ThreadStatic] private static int _swapDepth;

    public static void Apply(Harmony harmony)
    {
        PerfAuditRecorder.Start();
        // The room swap is one synchronous block; splitting it into "remove the old children", "queue them
        // for deletion" and "add the new room" says whether the cost is the new subtree's _Ready cascade or
        // the teardown of the old one, which is what decides between pre-instantiation and a spread free.
        PatchHelper.Patch(harmony, typeof(GodotTreeExtensions), "AddChildSafely",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapPrefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapAddPostfix)));
        PatchHelper.Patch(harmony, typeof(GodotTreeExtensions), "RemoveChildSafely",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapPrefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapRemovePostfix)));
        PatchHelper.Patch(harmony, typeof(GodotTreeExtensions), "QueueFreeSafely",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapPrefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SwapFreePostfix)));
        // Every synchronous ResourceLoader.Load the game performs, wherever it happens: the spikes that no
        // other seam explains are the ones this one is meant to catch. The managed wrapper is patched, so a
        // runtime that exposes it as an internal call simply logs a skip.
        foreach (MethodInfo load in typeof(ResourceLoader).GetMethods(BindingFlags.Public | BindingFlags.Static)
                     .Where(m => m.Name == "Load" && m.ReturnType == typeof(Resource)))
        {
            try
            {
                harmony.Patch(load,
                    prefix: new HarmonyMethod(PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix))),
                    postfix: new HarmonyMethod(PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixResourceLoad))));
                PatchHelper.Log($"Patched ResourceLoader.{load.Name}({load.GetParameters().Length} args)");
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"SKIPPED ResourceLoader.Load: {exception.GetType().Name}");
            }
        }

        PatchHelper.Patch(harmony, typeof(NSceneContainer), "SetCurrentScene",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(SceneSwapPrefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixSceneSwap)));
        PatchHelper.Patch(harmony, typeof(NCombatRoom), "Create",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixCombatRoomCreate)));
        PatchHelper.Patch(harmony, typeof(NCombatRoom), "_Ready",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixCombatRoomReady)));
        PatchHelper.Patch(harmony, typeof(NCombatRoom), "AddCreature",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixAddCreature)));
        PatchHelper.Patch(harmony, typeof(EncounterModel), "CreateScene",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixEncounterScene)));
        PatchHelper.Patch(harmony, typeof(AssetCache), "LoadAsset",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixSyncAssetLoad)));
        PatchHelper.Patch(harmony, typeof(AssetCache), "UnloadAssets",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixUnloadAssets)));
        PatchHelper.Patch(harmony, typeof(AssetCache), "UnloadMissedCacheAssets",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixUnloadMissed)));
        PatchHelper.Patch(harmony, typeof(AssetLoadingSession), "Process",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixSessionProcess)));
        PatchHelper.Patch(harmony, typeof(SceneHelper), "Load",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(Prefix)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixSceneHelperLoad)));
        PatchHelper.Patch(harmony, typeof(NAssetLoader), "LoadInTheBackground",
            prefix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PrefixSession)),
            postfix: PatchHelper.Method(typeof(PerfAuditPatches), nameof(PostfixSession)));
    }

    private static void Prefix() => Push();

    private static void SceneSwapPrefix()
    {
        _inSwap = true;
        _swapDepth = 0;
        Push();
    }

    private static void SwapPrefix()
    {
        if (!_inSwap)
            return;
        _swapStack ??= new ulong[16];
        if (_swapDepth < _swapStack.Length)
            _swapStack[_swapDepth] = Time.GetTicksUsec();
        _swapDepth++;
    }

    private static void SwapAddPostfix() => RecordSwap(PerfAuditRecorder.KindSwapAdd);

    private static void PostfixResourceLoad()
    {
        double ms = Pop();
        PerfAuditRecorder.Record(PerfAuditRecorder.KindResourceLoad, ms);
    }

    private static void SwapRemovePostfix() => RecordSwap(PerfAuditRecorder.KindSwapRemove);

    private static void SwapFreePostfix() => RecordSwap(PerfAuditRecorder.KindSwapFree);

    private static void RecordSwap(int kind)
    {
        if (!_inSwap || _swapDepth <= 0)
            return;
        _swapDepth--;
        // Only the outermost call is timed; a nested add inside a _Ready cascade belongs to the outer one.
        if (_swapDepth > 0 || _swapStack == null)
            return;
        double ms = (Time.GetTicksUsec() - _swapStack[0]) / 1000.0;
        PerfAuditRecorder.Record(kind, ms);
    }

    private static void PostfixSceneSwap()
    {
        _inSwap = false;
        _swapDepth = 0;
        double ms = Pop();
        PerfAuditRecorder.Record(PerfAuditRecorder.KindSceneSwap, ms);
        PerfAuditRecorder.Mark(PerfAuditRecorder.KindSceneSwap, ms);
    }

    private static void PostfixCombatRoomCreate()
    {
        double ms = Pop();
        PerfAuditRecorder.Record(PerfAuditRecorder.KindCombatRoomCreate, ms);
        PerfAuditRecorder.Mark(PerfAuditRecorder.KindCombatRoomCreate, ms);
    }

    private static void PostfixCombatRoomReady()
    {
        double ms = Pop();
        PerfAuditRecorder.Record(PerfAuditRecorder.KindCombatRoomReady, ms);
        PerfAuditRecorder.Mark(PerfAuditRecorder.KindCombatRoomReady, ms);
    }

    private static void PostfixAddCreature() => PerfAuditRecorder.Record(PerfAuditRecorder.KindAddCreature, Pop());

    private static void PostfixEncounterScene() => PerfAuditRecorder.Record(PerfAuditRecorder.KindEncounterScene, Pop());

    private static void PostfixSyncAssetLoad() => PerfAuditRecorder.Record(PerfAuditRecorder.KindSyncAssetLoad, Pop());

    private static void PostfixUnloadAssets() => PerfAuditRecorder.Record(PerfAuditRecorder.KindUnloadAssets, Pop());

    private static void PostfixUnloadMissed() => PerfAuditRecorder.Record(PerfAuditRecorder.KindUnloadMissed, Pop());

    private static void PostfixSessionProcess() => PerfAuditRecorder.Record(PerfAuditRecorder.KindSessionProcess, Pop());

    private static void PostfixSceneHelperLoad() => PerfAuditRecorder.Record(PerfAuditRecorder.KindSceneHelperLoad, Pop());

    private static void PrefixSession(ref ulong __state) => __state = Time.GetTicksUsec();

    private static void PostfixSession(Task<bool> __result, ulong __state)
    {
        PerfAuditRecorder.Record(PerfAuditRecorder.KindSessionStart, 0.0);
        if (__result == null)
            return;
        ulong start = __state;
        __result.ContinueWith(_ =>
        {
            double ms = (Time.GetTicksUsec() - start) / 1000.0;
            PerfAuditRecorder.Record(PerfAuditRecorder.KindSessionEnd, ms);
            PerfAuditRecorder.Mark(PerfAuditRecorder.KindSessionEnd, ms);
        }, TaskContinuationOptions.ExecuteSynchronously);
    }
}
