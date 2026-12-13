using System;
using System.Collections.Generic;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Halves the Spine skeleton update rate in the frames that are already over budget.
///
/// TASK-107 split the frame into process / draw / wait: in an ordinary fight the process step costs
/// 4-6 ms, but in an elite room with several multi-part creatures (Phantasmal Gardeners, four skeletons
/// each) it measured 21-26 ms and the frame 28-32 ms. The skeleton update is what scales with the number
/// of creatures, so this unit switches those sprites to a manual update on every other frame - but only
/// while the recent frames are over the budget, so an ordinary fight keeps full-rate animation.
///
/// Every sprite's original update mode is recorded and restored when the throttle releases.
///
/// Measured on device 2026-12-14: the Phantasmal Gardeners elite room went from 28-32 ms frames
/// (process step 21-26 ms) to 22-23 ms (process step 9-14 ms) with the throttle on. The threshold sits
/// above the 16.67 ms vsync period on purpose, so an ordinary fight never engages it.
///
/// combat_spine_throttle_enabled (default true),
/// combat_spine_throttle_frame_ms (frame time that arms the throttle, default 18).
/// </summary>
public static class SpineUpdateThrottle
{
    private const string Key = "combat_spine_throttle_enabled";
    private const string ThresholdKey = "combat_spine_throttle_frame_ms";
    private const int CollectFrames = 120;
    private const int HoldFrames = 120;
    private const int ProcessMode = 0;
    private const int ManualMode = 2;

    private static bool _enabled;
    private static double _thresholdMs = 15.0;
    private static readonly List<Node> Sprites = new List<Node>();
    private static readonly Dictionary<Node, int> OriginalModes = new Dictionary<Node, int>();
    private static ulong _lastUsec;
    private static int _frame;
    private static int _overBudget;
    private static bool _throttling;
    private static int _restored;

    public static void Apply()
    {
        _enabled = AndroidSettingsBridge.GetBool(Key, true);
        if (!_enabled)
            return;
        _thresholdMs = Math.Max(8.0, AndroidSettingsBridge.GetInt(ThresholdKey, 18));
        try
        {
            Callable.From(Install).CallDeferred();
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[SpineThrottle] schedule failed: {exception.Message}");
        }
    }

    private static void Install()
    {
        try
        {
            SceneTree tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null)
                return;
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnFrame));
            PatchHelper.Log($"[SpineThrottle] armed, threshold={_thresholdMs:F1}ms.");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[SpineThrottle] install failed: {exception}");
        }
    }

    private static void OnFrame()
    {
        SceneTree tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null)
            return;
        ulong now = Time.GetTicksUsec();
        double frameMs = _lastUsec == 0UL ? 0.0 : (now - _lastUsec) / 1000.0;
        _lastUsec = now;
        _frame++;

        if (_frame % CollectFrames == 1)
            Collect(tree);

        // One slow frame is usually a spike, not a heavy fight: the throttle holds for two seconds after the
        // last over-budget frame so it stays on through a whole heavy room instead of toggling every spike.
        if (frameMs > _thresholdMs)
            _overBudget = HoldFrames;
        else if (_overBudget > 0)
            _overBudget--;

        bool throttle = _overBudget > 0;
        if (!throttle && !_throttling)
            return;

        bool updateThisFrame = !throttle || (_frame % 2 == 0);
        int applied = 0;
        foreach (Node sprite in Sprites)
        {
            if (!GodotObject.IsInstanceValid(sprite))
                continue;
            try
            {
                if (!OriginalModes.ContainsKey(sprite))
                    OriginalModes[sprite] = (int)sprite.Call("get_update_mode");
                int original = OriginalModes[sprite];
                // A sprite the game already drives manually or on the physics tick is left alone.
                if (original != ProcessMode && original != ManualMode)
                    continue;
                sprite.Call("set_update_mode", updateThisFrame ? original : ManualMode);
                applied++;
            }
            catch
            {
                // A sprite that disappeared between collection and this frame needs nothing.
            }
        }

        if (!throttle && _throttling)
        {
            _restored++;
            if (_restored <= 3)
                PatchHelper.Log($"[SpineThrottle] released, {applied} sprite(s) back to full rate.");
        }
        if (throttle && !_throttling)
            PatchHelper.Log($"[SpineThrottle] engaged at frame {_frame} (frame {frameMs:F1}ms > {_thresholdMs:F1}ms).");
        _throttling = throttle;
    }

    private static void Collect(SceneTree tree)
    {
        Sprites.Clear();
        OriginalModes.Clear();
        CollectNode(tree.Root);
    }

    private static void CollectNode(Node node)
    {
        if (!GodotObject.IsInstanceValid(node))
            return;
        if (node.GetClass().Contains("SpineSprite", StringComparison.OrdinalIgnoreCase))
            Sprites.Add(node);
        foreach (Node child in node.GetChildren())
            CollectNode(child);
    }
}
