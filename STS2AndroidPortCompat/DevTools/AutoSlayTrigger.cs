using System;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using STS2Mobile.Android;
using STS2Mobile.Patches;

namespace STS2Mobile.DevTools;

/// <summary>
/// Starts the game's own AutoSlayer from a settings key so that repeated room transitions can be
/// measured unattended. The shipped build gates the built-in --autoslay path behind
/// NGame.IsReleaseGame() (hard-coded true), so this unit calls the same public entry point directly.
/// Diagnostics-only and opt-in (`perf_audit_autoslay`); it never runs in a normal build.
/// Note: AutoSlayer sets FastMode=Fast and NonInteractiveMode, so frames measured under it describe
/// load/reload cost, not the pacing of a human-played fight.
/// </summary>
public static class AutoSlayTrigger
{
    // The shipped bot waits 10 s for the first room assignment (AutoSlayConfig.nodeWaitTimeout) and
    // 30 s for screens. On this device a cold run+act asset load sits behind that first assignment and
    // exceeds 10 s, so the bot aborts and quits the game before it ever enters a room. Only the bot's
    // own waits are stretched; nothing else in the game is touched.
    private static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(180);

    // A run that starts while the deferred startup preload is still loading competes with it for the main
    // thread and produces multi-second frames that have nothing to do with the room itself, so the bot waits
    // for the preload to report completion (capped, so a skipped preload cannot stall the soak forever).
    private const int PreloadWaitPollSeconds = 2;
    private const int PreloadWaitMaxSeconds = 120;

    private static bool _started;
    private static bool _autoslayStarted;
    private static bool _watchdogNoteLogged;
    private static bool _preloadWaitLogged;
    private static int _preloadWaitedSeconds;
    private static SceneTree _tree;

    public static void Apply(Harmony harmony)
    {
        PatchHelper.Patch(harmony, typeof(NGame), "_Ready",
            postfix: PatchHelper.Method(typeof(AutoSlayTrigger), nameof(GameReadyPostfix)));

        // WaitHelper.Until is overloaded; patch only the async one that owns the timeout logic.
        try
        {
            MethodInfo until = typeof(WaitHelper)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "Until"
                            && m.GetParameters().Length == 4
                            && m.GetParameters()[3].ParameterType == typeof(Func<string>));
            harmony.Patch(until, prefix: new HarmonyMethod(PatchHelper.Method(typeof(AutoSlayTrigger), nameof(ExtendWait))));
            PatchHelper.Log("Patched WaitHelper.Until (async) to stretch short bot waits.");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[PerfAudit] bot wait patch failed: {exception.Message}");
        }

        // The bot's watchdog kills the run after 30 s without a logged step. On this device a cold
        // run+act asset load alone measured 21.9 s, so the watchdog fires while the game is still
        // loading. Skip its Check for the soak; the 25 min run timeout and the stretched waits still
        // bound the run.
        try
        {
            MethodInfo check = typeof(Watchdog).GetMethod("Check", BindingFlags.Public | BindingFlags.Instance);
            harmony.Patch(check, prefix: new HarmonyMethod(PatchHelper.Method(typeof(AutoSlayTrigger), nameof(SkipWatchdogCheck))));
            PatchHelper.Log("Patched Watchdog.Check (skipped for the perf audit soak).");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[PerfAudit] watchdog patch failed: {exception.Message}");
        }

        // Human pacing: the bot sets FastMode=Fast and NonInteractiveMode.IsActive=true, which skips
        // animation waits and SFX, so a fight looks and measures like fast-forward (a weak encounter
        // ends in ~6 s). For rounds that must represent real play, `perf_audit_human_pacing` restores
        // normal pacing while the bot keeps driving the input.
        if (AndroidSettingsBridge.GetBool("perf_audit_human_pacing", false))
        {
            try
            {
                MethodInfo isActive = typeof(NonInteractiveMode)
                    .GetProperty("IsActive", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
                if (isActive != null)
                    harmony.Patch(isActive, prefix: new HarmonyMethod(PatchHelper.Method(typeof(AutoSlayTrigger), nameof(ForceInteractive))));
                MethodInfo setFastMode = typeof(PrefsSave)
                    .GetProperty("FastMode", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod();
                if (setFastMode != null)
                    harmony.Patch(setFastMode, prefix: new HarmonyMethod(PatchHelper.Method(typeof(AutoSlayTrigger), nameof(ClampFastMode))));
                PatchHelper.Log("[PerfAudit] human pacing forced: NonInteractiveMode off, FastMode clamped to Normal.");
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"[PerfAudit] human pacing patch failed: {exception.Message}");
            }
        }
    }

    private static bool ForceInteractive(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static void ClampFastMode(ref FastModeType value)
    {
        if (value == FastModeType.Fast || value == FastModeType.Instant)
            value = FastModeType.Normal;
    }

    private static bool SkipWatchdogCheck()
    {
        if (!_watchdogNoteLogged)
        {
            _watchdogNoteLogged = true;
            PatchHelper.Log("[PerfAudit] watchdog checks skipped: device load times exceed the shipped 30 s budget.");
        }
        return false;
    }

    private static void ExtendWait(ref TimeSpan? timeout)
    {
        if (timeout.HasValue && timeout.Value < MinimumWait)
            timeout = MinimumWait;
    }

    private static void GameReadyPostfix(NGame __instance)
    {
        if (_started)
            return;
        if (!AndroidSettingsBridge.GetBool("perf_audit_autoslay", false))
            return;
        _started = true;
        try
        {
            SceneTree tree = __instance.GetTree();
            if (tree == null)
                return;
            _tree = tree;
            ScheduleStartCheck();
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[PerfAudit] autoslay schedule failed: {exception.Message}");
        }
    }

    private static void ScheduleStartCheck()
    {
        SceneTreeTimer timer = _tree.CreateTimer(PreloadWaitPollSeconds);
        timer.Connect(SceneTreeTimer.SignalName.Timeout, Callable.From(CheckAndStart));
    }

    private static void CheckAndStart()
    {
        if (_autoslayStarted)
            return;
        _preloadWaitedSeconds += PreloadWaitPollSeconds;
        if (!LifecycleAndPerformancePatches.IsStartupPreloadCompleted && _preloadWaitedSeconds < PreloadWaitMaxSeconds)
        {
            if (!_preloadWaitLogged)
            {
                _preloadWaitLogged = true;
                PatchHelper.Log("[PerfAudit] autoslay waiting for the startup preload to finish (measurement validity).");
            }
            ScheduleStartCheck();
            return;
        }
        if (!LifecycleAndPerformancePatches.IsStartupPreloadCompleted)
            PatchHelper.Log($"[PerfAudit] startup preload still not finished after {_preloadWaitedSeconds}s, starting anyway.");
        StartAutoSlay();
    }

    private static void StartAutoSlay()
    {
        if (_autoslayStarted)
            return;
        _autoslayStarted = true;
        try
        {
            string seed = AndroidSettingsBridge.GetString("perf_audit_autoslay_seed", "perfaudit");
            string log = ProjectSettings.GlobalizePath("user://perf-audit-autoslay.log");
            AutoSlayer slayer = new AutoSlayer();
            slayer.Start(seed, log);
            PatchHelper.Log($"[PerfAudit] autoslay started seed={seed} log={log}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[PerfAudit] autoslay start failed: {exception}");
        }
    }
}



