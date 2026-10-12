using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

// TASK-051 (2026-10-12): on TB371FC / Adreno 650 a fixed ~24 ms per frame appears as soon as ONE GPUParticles2D
// that is emitting has process_material.collision_mode = RIGID. Proven by intervention at the main menu, where
// combat intensity is identically zero and the loop sits on the 16.67 ms vsync cap: control 16.71 ms, injected
// scene 40.77 ms, scene with the flag cleared 16.70 ms; clearing only one of the scene's two rigid systems left
// +24.07 ms and +24.08 ms, so a single rigid system already carries the whole cost, and the earlier dose test
// (1 instance = 4 instances) shows the condition saturates at one. Shaded fragments stay at x1.00 while the
// shader-core counter goes x13.1, so this is not extra pixels - it is one extra fixed GPU pass.
//
// Clearing the flag is expected to be visually inert, and that is the reason this is a compat patch rather than
// a tuning knob: across the 11 scenes that carry the flag (17 systems in the shipped pack, 14 of them in
// NVfxParticleSystem scenes) `as_sdf_collision` appears zero times, so no LightOccluder2D is registered as a
// particle collision source and the RIGID response branch can never fire. The pass disappears, the picture does
// not. Escape hatch without a rebuild: settings key `vfx_particle_rigid_off` (default on).
//
// Two registration points cover the whole list. The other two flagged scenes were checked and do not need one:
// `scenes/vfx/events/tablet_of_truth_vfx.tscn` (root PerilousProspectsVfx, 2 rigid systems) is an orphan - a
// whole-pack scan finds its path only in `.godot/uid_cache.bin` and in the pack index, its uid and root name
// appear nowhere else, and sts2.dll contains no reference to it, so nothing instantiates it and those systems
// can never emit.
internal static class AndroidVfxRigidCollisionPatches
{
    private const int RoomDepth = 24;

    internal static void Apply(Harmony harmony)
    {
        var assembly = typeof(NGame).Assembly;
        PatchHelper.Patch(harmony, assembly.GetType("MegaCrit.Sts2.Core.Nodes.Vfx.Utilities.NVfxParticleSystem"),
            "_Ready", postfix: PatchHelper.Method(typeof(AndroidVfxRigidCollisionPatches), nameof(ReadyPostfix)));
        // GoldExplosion lives inside the room scene, not in a Vfx scene with the shared player script.
        PatchHelper.Patch(harmony, assembly.GetType("MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom"),
            "_Ready", postfix: PatchHelper.Method(typeof(AndroidVfxRigidCollisionPatches), nameof(RoomReadyPostfix)));
    }

    // The game's own _Ready switches every particle child on, so this runs on the same instance before the
    // engine gets a single process step. Only direct children exist in these scenes, once per effect, never
    // per frame.
    public static void ReadyPostfix(Node __instance)
    {
        Guarded(__instance, DisableRigid);
    }

    // Once per treasure room, never per frame: the coin burst is a system inside the room scene, so it needs a
    // subtree walk rather than the direct-child scan a Vfx scene gets.
    public static void RoomReadyPostfix(Node __instance)
    {
        Guarded(__instance, node => DisableRigidDeep(node, 0));
    }

    private static void Guarded(Node __instance, Func<Node, int> sweep)
    {
        if (!Enabled())
            return;
        try
        {
            int changed = sweep(__instance);
            if (changed > 0)
                PatchHelper.Log($"Vfx rigid particle collision disabled: systems={changed} on {__instance.Name}.");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"Vfx rigid particle collision patch skipped: {exception.Message}");
        }
    }

    private static bool Enabled() =>
        OS.GetName().Equals("Android", StringComparison.OrdinalIgnoreCase)
        && AndroidSettingsBridge.GetBool("vfx_particle_rigid_off", true);

    private static int DisableRigid(Node node)
    {
        int changed = 0;
        for (int i = 0; i < node.GetChildCount(); i++)
        {
            if (node.GetChild(i) is not GpuParticles2D particles)
                continue;
            if (particles.ProcessMaterial is not ParticleProcessMaterial material)
                continue;
            if (material.CollisionMode == ParticleProcessMaterial.CollisionModeEnum.Disabled)
                continue;
            // This is the instantiated scene's shared sub-resource, so writing it fixes every later instance of
            // the same scene as well - duplicating per instance would re-allocate a material for every hit and
            // the second instance of the scene would pay again.
            material.CollisionMode = ParticleProcessMaterial.CollisionModeEnum.Disabled;
            changed++;
        }
        return changed;
    }

    private static int DisableRigidDeep(Node node, int depth)
    {
        int changed = DisableRigid(node);
        if (depth >= RoomDepth)
            return changed;
        for (int i = 0; i < node.GetChildCount(); i++)
        {
            changed += DisableRigidDeep(node.GetChild(i), depth + 1);
        }
        return changed;
    }
}
