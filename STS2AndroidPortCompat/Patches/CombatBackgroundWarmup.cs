using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Renders every combat background layer once behind the loading screen, so the first room of a session does
/// not pay for their shaders, pipelines and texture uploads.
///
/// TASK-107 measured the first room of a session at 3.4 s in one frame: 1.75 s of it is the scene build on
/// the CPU, and the remaining ~1.7 s is outside the process step entirely - first use of the room's GPU
/// resources. The existing VFX warmup covers 312 effect scenes but not the room backgrounds, and the
/// backgrounds are the largest fill in the frame (the layer probe measured ~9 full-screen layers under
/// BgContainer, worth 7-12 ms per frame once warmed).
///
/// Only the layer scenes (res://scenes/backgrounds/&lt;act&gt;/layers/*.tscn) are warmed: they are plain
/// TextureRect layers, while the per-act background scene itself is a game node whose factory requires an
/// encounter, so instantiating it outside a room is not safe.
///
/// preload_combat_background_warmup_enabled (default true) turns this off.
/// </summary>
public static class CombatBackgroundWarmup
{
    private const string Key = "preload_combat_background_warmup_enabled";
    private const int FramesPerScene = 3;
    private const string RootName = "AndroidBackgroundWarmupRoot";

    public static async Task RunAsync(Node owner)
    {
        if (!AndroidSettingsBridge.GetBool(Key, true))
            return;
        SceneTree tree = owner?.GetTree() ?? Engine.GetMainLoop() as SceneTree;
        if (tree == null)
            return;
        List<string> paths = CollectLayerPaths();
        if (paths.Count == 0)
        {
            PatchHelper.Log("[BgWarmup] no background layer scenes found.");
            return;
        }

        Node parent = owner ?? tree.Root;
        if (parent == null || !GodotObject.IsInstanceValid(parent))
            return;
        var root = new Control
        {
            Name = RootName,
            LayoutMode = 1,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ZIndex = -1000,
            ZAsRelative = false,
            ClipContents = false,
        };
        parent.AddChild(root);
        parent.MoveChild(root, 0);

        int warmed = 0, failed = 0, skipped = 0;
        ulong started = Time.GetTicksMsec();
        foreach (string path in paths)
        {
            if (StartupPreloadRunGate.IsRunActive)
            {
                PatchHelper.Log($"[BgWarmup] stopped early at {warmed + failed + skipped}/{paths.Count}: a run is in progress.");
                break;
            }
            Node node = null;
            try
            {
                PackedScene scene = ResourceLoader.Load<PackedScene>(path, null, ResourceLoader.CacheMode.Reuse);
                if (scene == null)
                {
                    skipped++;
                }
                else
                {
                    node = scene.Instantiate<Node>(PackedScene.GenEditState.Disabled);
                    if (node is CanvasItem item)
                    {
                        item.Visible = true;
                        item.ZIndex = -1000;
                        item.ZAsRelative = false;
                    }
                    root.AddChild(node);
                    for (int i = 0; i < FramesPerScene; i++)
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    warmed++;
                }
            }
            catch (Exception exception)
            {
                failed++;
                if (failed <= 5)
                    PatchHelper.Log($"[BgWarmup] layer skipped {path}: {exception.GetType().Name} {exception.Message}");
            }
            finally
            {
                if (node != null && GodotObject.IsInstanceValid(node))
                    node.QueueFree();
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        if (GodotObject.IsInstanceValid(root))
            root.QueueFree();
        PatchHelper.Log($"[BgWarmup] layers={paths.Count} warmed={warmed} failed={failed} skipped={skipped} elapsed={Time.GetTicksMsec() - started:N0}ms.");
    }

    private static List<string> CollectLayerPaths()
    {
        var result = new List<string>();
        try
        {
            using DirAccess acts = DirAccess.Open("res://scenes/backgrounds");
            if (acts == null)
                return result;
            foreach (string act in acts.GetDirectories())
            {
                if (string.IsNullOrWhiteSpace(act))
                    continue;
                string layerDirectory = "res://scenes/backgrounds/" + act + "/layers";
                using DirAccess layers = DirAccess.Open(layerDirectory);
                if (layers == null)
                    continue;
                foreach (string file in layers.GetFiles())
                {
                    if (file.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase))
                        result.Add(layerDirectory + "/" + file);
                }
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[BgWarmup] scan failed: {exception.GetType().Name} {exception.Message}");
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }
}
