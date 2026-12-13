using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// The shipped preload path ends every asset set with a blocking, full System.GC.Collect() on the main
/// thread: PreloadManager.LoadRunAssets, LoadActAssets and LoadRoomAssets (the last one runs once per
/// room). On this device that single call is the longest frame of a room entry - the TASK-107 recorder
/// shows 36 frames carrying a gen2 collection, and they are the long ones (140-990 ms), while the same
/// room entry without a collection stays at 40-220 ms.
///
/// This unit redirects those three call sites to a policy method so the collect can be made non-blocking
/// or skipped without a rebuild. The call sites are async methods, so the redirect is a transpiler on the
/// compiler-generated state machine's MoveNext; nothing else in those methods is touched.
///
/// gc_collect_mode (settings key, default "nonblocking" - measured on device 2026-12-13: the shipped
/// blocking collect cost 250-991 ms per room entry, the non-blocking request 42-117 ms with no memory
/// regression over a 30-window run). "blocking" restores the upstream call and is the rollback valve.
///   blocking     - System.GC.Collect() exactly as shipped
///   gen1         - GC.Collect(1, GCCollectionMode.Optimized, blocking: false): young generation only
///   nonblocking  - GC.Collect(2, GCCollectionMode.Optimized, blocking: false): the collector decides
///                  whether a collection is productive and runs it on its own thread, so the main thread
///                  does not stop the world
///   skip         - no explicit collection; the automatic collector stays in charge
/// </summary>
public static class GcCollectPolicy
{
    private const string Key = "gc_collect_mode";

    private static readonly string[] StateMachinePrefixes =
    {
        "<LoadRunAssets>",
        "<LoadActAssets>",
        "<LoadRoomAssets>",
    };

    private static int _logged;

    public static void Apply(Harmony harmony)
    {
        MethodInfo transpiler = PatchHelper.Method(typeof(GcCollectPolicy), nameof(ReplaceCollectCall));
        foreach (Type nested in typeof(PreloadManager).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (!StateMachinePrefixes.Any(prefix => nested.Name.StartsWith(prefix, StringComparison.Ordinal)))
                continue;
            MethodInfo moveNext = AccessTools.Method(nested, "MoveNext");
            if (moveNext == null)
            {
                PatchHelper.Log($"SKIPPED {nested.Name}: MoveNext not found");
                continue;
            }
            try
            {
                harmony.Patch(moveNext, transpiler: new HarmonyMethod(transpiler));
                PatchHelper.Log($"Patched {nested.Name}.MoveNext (gc collect policy)");
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"FAILED {nested.Name}.MoveNext gc policy: {exception}");
            }
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceCollectCall(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo policy = PatchHelper.Method(typeof(GcCollectPolicy), nameof(Collect));
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Call
                && instruction.operand is MethodInfo target
                && target.DeclaringType == typeof(GC)
                && target.Name == "Collect"
                && target.GetParameters().Length == 0)
            {
                yield return new CodeInstruction(OpCodes.Call, policy);
                continue;
            }
            yield return instruction;
        }
    }

    /// <summary>Replaces the shipped System.GC.Collect() call inside the patched state machines.</summary>
    public static void Collect()
    {
        string mode = AndroidSettingsBridge.GetString(Key, "nonblocking");
        ulong start = Time.GetTicksUsec();
        try
        {
            switch (mode)
            {
                case "nonblocking":
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    break;
                case "gen1":
                    // A young-generation collection: the per-room garbage is mostly short lived, and the
                    // measured cost of the full collect (242 ms median on the frame that carries it) is what
                    // this mode trades against a slower old-gen growth.
                    GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
                    break;
                case "skip":
                    break;
                default:
                    GC.Collect();
                    break;
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[GcPolicy] collect failed ({mode}): {exception.GetType().Name} {exception.Message}");
        }
        double ms = (Time.GetTicksUsec() - start) / 1000.0;
        if (_logged++ < 4)
            PatchHelper.Log($"[GcPolicy] mode={mode} collect_ms={ms:F1}");
#if STS2_DIAG
        STS2Mobile.DevTools.PerfAuditRecorder.Record(STS2Mobile.DevTools.PerfAuditRecorder.KindGcCollect, ms);
#endif
    }
}
