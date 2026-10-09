using System;
using Godot;
using HarmonyLib;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

// Combat frame times are capped by GPU fill rate (TASK-051 F97), but the shipped project settings
// cannot be read offline: the game's PCK is a v3 relocatable pack with a compressed file vector
// (F98).  This unit reports the 2D render budget at boot and lets settings.save override the
// expensive parts without a rebuild.  Every key defaults to -1 = untouched, so a plain build only
// measures.
public static class AndroidRenderBudgetPatches
{
    private const string Tag = "[RenderBudget]";
    private const string Msaa2DProperty = "msaa_2d";
    private const string Msaa3DProperty = "msaa_3d";
    private const string Hdr2DProperty = "use_hdr_2d";
    private const string TextureFilterProperty = "canvas_item_default_texture_filter";

    private static bool _done;

    public static void Apply(Harmony _)
    {
        try
        {
            Callable.From(RunWhenReady).CallDeferred();
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} schedule failed: {exception.Message}");
        }
    }

    private static void RunWhenReady()
    {
        if (_done)
            return;
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            try
            {
                Callable.From(RunWhenReady).CallDeferred();
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"{Tag} retry schedule failed: {exception.Message}");
            }
            return;
        }
        _done = true;
        try
        {
            ReportAndApply(tree.Root);
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void ReportAndApply(Window window)
    {
        string before = Snapshot(window);
        ApplyInt(window, Msaa2DProperty, AndroidSettingsBridge.GetInt("android_render_msaa_2d", -1));
        ApplyInt(window, Msaa3DProperty, AndroidSettingsBridge.GetInt("android_render_msaa_3d", -1));
        ApplyInt(window, TextureFilterProperty, AndroidSettingsBridge.GetInt("android_render_texture_filter", -1));
        ApplyHdr(window, AndroidSettingsBridge.GetInt("android_render_hdr_2d", -1));
        PatchHelper.Log($"{Tag} project: msaa_2d={ProjectInt("rendering/anti_aliasing/quality/msaa_2d")} msaa_3d={ProjectInt("rendering/anti_aliasing/quality/msaa_3d")} texture_filter={ProjectInt("rendering/textures/canvas_textures/default_texture_filter")} scaling_3d_scale={ProjectFloat("rendering/scaling_3d/scale")} snap_pixels={ProjectBool("rendering/2d/snap/snap_2d_transforms_to_pixel")} rendering_method={ProjectString("rendering/renderer/rendering_method")}");
        PatchHelper.Log($"{Tag} viewport before=[{before}] after=[{Snapshot(window)}] size={window.Size} content_scale={window.ContentScaleMode}/{window.ContentScaleFactor} max_fps={Engine.MaxFps} physics_ticks={Engine.PhysicsTicksPerSecond}");
    }

    private static string Snapshot(Window window)
    {
        return $"msaa_2d={ReadInt(window, Msaa2DProperty)} msaa_3d={ReadInt(window, Msaa3DProperty)} hdr_2d={ReadBool(window, Hdr2DProperty)} texture_filter={ReadInt(window, TextureFilterProperty)}";
    }

    private static void ApplyInt(Window window, string property, int value)
    {
        if (value < 0)
            return;
        try
        {
            window.Set(property, value);
            PatchHelper.Log($"{Tag} override {property} -> {value} (effective {ReadInt(window, property)}).");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} override {property} failed: {exception.Message}");
        }
    }

    private static void ApplyHdr(Window window, int value)
    {
        if (value < 0)
            return;
        try
        {
            window.Set(Hdr2DProperty, value != 0);
            PatchHelper.Log($"{Tag} override {Hdr2DProperty} -> {(value != 0)} (effective {ReadBool(window, Hdr2DProperty)}).");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} override {Hdr2DProperty} failed: {exception.Message}");
        }
    }

    private static int ReadInt(Window window, string property)
    {
        try
        {
            Variant value = window.Get(property);
            return value.AsInt32();
        }
        catch
        {
            return -1;
        }
    }

    private static bool ReadBool(Window window, string property)
    {
        try
        {
            return window.Get(property).AsBool();
        }
        catch
        {
            return false;
        }
    }

    private static string ProjectString(string setting)
    {
        try
        {
            return ProjectSettings.GetSetting(setting).AsString();
        }
        catch
        {
            return "<unset>";
        }
    }

    private static int ProjectInt(string setting)
    {
        try
        {
            return ProjectSettings.GetSetting(setting).AsInt32();
        }
        catch
        {
            return -1;
        }
    }

    private static float ProjectFloat(string setting)
    {
        try
        {
            return ProjectSettings.GetSetting(setting).AsSingle();
        }
        catch
        {
            return -1f;
        }
    }

    private static bool ProjectBool(string setting)
    {
        try
        {
            return ProjectSettings.GetSetting(setting).AsBool();
        }
        catch
        {
            return false;
        }
    }
}
