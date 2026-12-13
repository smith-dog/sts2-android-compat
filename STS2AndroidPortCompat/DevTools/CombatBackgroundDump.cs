using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// TASK-107, diagnostics-only. Dumps the combat background subtree once per room so the layers can be
// classified as static or animated before any of them are merged. Merging a layer that moves would freeze
// it, so the merge work needs the texture, transform, material and animation facts, not guesses.
//
// Gate: preload_diag_background_dump (bool, default off). Logs one [BgDump] line per node.
public static class CombatBackgroundDump
{
    private const string Key = "preload_diag_background_dump";
    private const int SettleFrames = 60;
    private static bool _running;
    private static int _dumped;

    public static void Apply(Harmony harmony)
    {
        if (!AndroidSettingsBridge.GetBool(Key, false))
            return;
        var roomType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom");
        if (roomType == null)
            return;
        PatchHelper.Patch(harmony, roomType, "_Ready",
            postfix: PatchHelper.Method(typeof(CombatBackgroundDump), nameof(RoomReadyPostfix)));
        PatchHelper.Log($"{nameof(CombatBackgroundDump)}: armed.");
    }

    private static void RoomReadyPostfix(Node __instance)
    {
        if (__instance == null || _running || _dumped >= 3)
            return;
        _ = RunAsync(__instance);
    }

    private static async Task RunAsync(Node room)
    {
        _running = true;
        try
        {
            SceneTree tree = room.GetTree();
            if (tree == null)
                return;
            for (int i = 0; i < SettleFrames; i++)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(room))
                return;
            Node background = FindBackground(room);
            if (background == null)
            {
                PatchHelper.Log("[BgDump] no BgContainer/background node under the room.");
                return;
            }
            _dumped++;
            PatchHelper.Log($"[BgDump] room={room.GetType().Name} background={background.GetPath()} dump={_dumped}");
            Dump(background, 0);
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[BgDump] failed: {exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            _running = false;
        }
    }

    private static Node FindBackground(Node room)
    {
        foreach (Node node in Descendants(room))
        {
            if (node.Name.ToString().Contains("Bg", StringComparison.OrdinalIgnoreCase))
                return node;
        }
        return null;
    }

    private static IEnumerable<Node> Descendants(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            yield return child;
            foreach (Node grandchild in Descendants(child))
                yield return grandchild;
        }
    }

    private static void Dump(Node node, int depth)
    {
        if (depth > 6)
            return;
        string indent = new string(' ', depth * 2);
        string texture = "";
        if (node is TextureRect textureRect && textureRect.Texture != null)
            texture = textureRect.Texture.ResourcePath;
        else if (node is Sprite2D sprite && sprite.Texture != null)
            texture = sprite.Texture.ResourcePath;
        string material = node is CanvasItem item && item.Material != null
            ? item.Material.GetClass() + (item.Material is ShaderMaterial shaderMaterial && shaderMaterial.Shader != null ? ":" + shaderMaterial.Shader.ResourcePath : "")
            : "none";
        string anim = "none";
        foreach (Node child in node.GetChildren())
        {
            string className = child.GetClass();
            if (className.Contains("AnimationPlayer") || className.Contains("AnimationTree"))
                anim = className + ":" + child.Name;
        }
        string script = "none";
        try
        {
            Variant scriptVariant = node.GetScript();
            if (scriptVariant.VariantType == Variant.Type.Object && scriptVariant.AsGodotObject() is Script scriptResource)
                script = scriptResource.ResourcePath;
        }
        catch
        {
            // A node without a script simply reports none.
        }
        PatchHelper.Log($"[BgDump] {indent}{node.Name} class={node.GetClass()} script={script} texture={texture} " +
                        $"material={material} anim={anim} visible={(node is CanvasItem canvas ? canvas.Visible.ToString() : "?")} " +
                        $"modulate={(node is CanvasItem m ? m.Modulate.ToString() : "?")} children={node.GetChildCount()}");
        foreach (Node child in node.GetChildren())
            Dump(child, depth + 1);
    }
}
