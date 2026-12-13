using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

public static class AndroidSettingsMerge
{
    public static string PendingBeforeSaveJson;

    private static readonly string[] AndroidOnlyKeys =
    {
        "shader_compatibility_mode",
        "preload_enabled",
        "preload_render_warmup_enabled",
        "preload_startup_common_enabled",
        "preload_startup_main_menu_enabled",
        "preload_menu_hotspots_enabled",
        "preload_vfx_mode",
        "preload_combat_code_enabled",
        "preload_shader_mode",
        "preload_runtime_enabled",
        "preload_debug_enabled",
        "preload_vfx_tree_warmup_enabled",
        "preload_vfx_tree_warmup_scope",
        "preload_vfx_tree_warmup_frames",
        "preload_vfx_retain_cache_enabled",
        "preload_combat_animation_warmup_mode",
        "preload_combat_animation_warmup_frames",
        "preload_combat_hit_effect_warmup_enabled",
        "preload_protect_warm_cache_enabled",
        "preload_gameplay_assets_enabled",
        "preload_learned_assets_enabled",
        // Vendor-only keys must be listed here or the game's own SettingsSave write drops them on
        // exit (observed 2026-10-09: preload_diag_snapshots vanished 79->78 keys mid-task).
        "preload_diag_snapshots",
        "preload_diag_gpu_time",
        "preload_diag_proc_stat",
        "preload_diag_vfx_isolate",
        "preload_diag_vfx_scan",
        "preload_diag_combat_ablate",
        "preload_diag_combat_ablate_block_ms",
        "preload_diag_layer_probe",
        "preload_diag_layer_probe_mode",
        "preload_diag_background_dump",
        "preload_diag_layer_probe_block_ms",
        "preload_card_art_warmup_mode",
        "android_render_msaa_2d",
        "android_render_msaa_3d",
        "android_render_texture_filter",
        "android_render_hdr_2d",
        "preload_scope_probe_enabled",
        // TASK-107 perf auditor keys (diagnostics-only consumer, but they must survive the
        // game's own settings write or an enabled round silently falls back to off next start).
        "perf_audit_enabled",
        "perf_audit_window_frames",
        "perf_audit_spike_ms",
        "perf_audit_heavy_nodes",
        "perf_audit_autoslay",
        "perf_audit_autoslay_seed",
        "perf_audit_human_pacing",
        "perf_audit_gpu_time",
        "perf_audit_node_types",
        "preload_scope_mode",
        "preload_act_unpin_previous",
        // Rollback valves must survive the game's settings write: if the key is dropped it silently
        // falls back to the compiled default on the next start, so "turn this off without a rebuild"
        // would only hold until the first exit.
        "vfx_particle_rigid_off",
        "preload_vfx_pool_scope",
        "preload_combat_gc_low_latency",
        "gc_collect_mode",
        "idle_overlay_culling_enabled",
        "combat_background_merge_enabled",
        "combat_fx_bake_enabled",
        "preload_combat_jit_warmup_enabled",
        "preload_combat_jit_warmup_budget_ms",
        "combat_fx_bake_refresh_frames",
        "combat_particle_bake_enabled",
        "combat_particle_bake_refresh_frames",
        "combat_spine_throttle_enabled",
        "combat_spine_throttle_frame_ms",
        "preload_combat_background_warmup_enabled",
        "global_scale",
        "ui_font_size",
        "ui_font_scale_percent",
        "show_more_hand_card_text",
        "show_more_hand_card_text_lift_height_percent",
        "touch_lift_preview",
        "touch_lift_retap_action",
        "mobile_selection_confirmation",
        "mobile_two_finger_inspect",
        "mobile_tooltip_mode",
        "mobile_tooltip_long_press_ms",
        "show_mobile_emoji_button",
        "lan_multiplayer_enabled",
        "max_multiplayer_players",
        "max_multiplayer_enabled",
        "quick_sl_enabled",
        "android_compat_pack_enabled",
        "android_volume_up_soft_keyboard",
        "android_builtin_full_keyboard",
        "android_floating_keyboard_enabled",
        "android_flip_screen_180",
        "android_screen_rotation_mode",
        "fullscreen_render_size",
        "audio_compatibility_mode",
        "android_performance_overlay_enabled", // Keep settings from older launchers.
        "android_performance_overlay_mode",
        "android_display_refresh_rate_mode",
        "lan_player_id",
        "lan_multiplayer_save_player_id",
        "lan_use_custom_player_id",
        "lan_use_custom_platform_player_id",
        "lan_custom_player_id",
        "lan_compatibility_mod_names",
        "lan_join_host",
        "lan_join_port",
        "android_graphics_preset",
        "android_display_preset",
        "android_in_game_overlay_enabled",
        "android_floating_mouse_enabled",
        "android_dev_tools_enabled",
        "android_dev_inspector_writable",
    };

    public static void MergeBackAndroidOnlyFields(string beforeJson)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(beforeJson) || !AndroidSettingsBridge.TryReadRaw(out var afterJson))
                return;
            var before = JsonNode.Parse(beforeJson)?.AsObject();
            var after = JsonNode.Parse(afterJson)?.AsObject();
            if (before == null || after == null)
                return;

            var changed = false;
            foreach (var key in AndroidOnlyKeys)
            {
                if (!before.TryGetPropertyValue(key, out var value))
                    continue;
                after[key] = value?.DeepClone();
                changed = true;
            }

            if (changed)
            {
                AndroidSettingsBridge.TryWriteRaw(after.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                PatchHelper.Log("Merged Android-only settings back after PC SettingsSave serialization.");
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"Android-only settings merge failed: {exception}");
        }
    }
}
