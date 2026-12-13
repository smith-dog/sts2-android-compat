using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Compiles the combat code paths while the loading screen is still up, so the first rooms of a session do
/// not pay for them.
///
/// TASK-107 measured 31 frames in a run whose cost was JIT (median 109 ms, 5.1 s in total, concentrated in
/// the first rooms) - the first combat room alone carried a 1.7 s scene build. The shipped warmup
/// (preload_combat_code_enabled) only prepares a hand-written list of a few dozen methods, which is why the
/// rest still compiles in the middle of a fight.
///
/// This unit prepares every method of the combat-facing namespaces of the game assembly. It is bounded by a
/// wall-clock budget and spread over frames, so a slow device cannot be stuck on it, and it never touches
/// generic-parameter methods (PrepareMethod cannot resolve them).
///
/// preload_combat_jit_warmup_enabled (default false until measured), preload_combat_jit_warmup_budget_ms.
/// </summary>
public static class CombatCodeJitWarmup
{
    private const string Key = "preload_combat_jit_warmup_enabled";
    private const string BudgetKey = "preload_combat_jit_warmup_budget_ms";
    private const int DefaultBudgetMs = 6000;
    private const int PerFrameMs = 12;

    private static readonly string[] NamespaceHints =
    {
        "Nodes.Combat", "Nodes.Rooms", "Nodes.Cards", "Nodes.Vfx", "Commands", "Combat", "Entities", "Rooms", "Runs",
    };

    public static async Task RunAsync(Node owner)
    {
        if (!AndroidSettingsBridge.GetBool(Key, false))
            return;
        SceneTree tree = owner?.GetTree() ?? Engine.GetMainLoop() as SceneTree;
        if (tree == null)
            return;

        int budget = Math.Max(500, AndroidSettingsBridge.GetInt(BudgetKey, DefaultBudgetMs));
        Assembly assembly = typeof(NCombatRoom).Assembly;
        ulong started = Time.GetTicksMsec();
        ulong frameStart = started;
        int prepared = 0, failed = 0, skipped = 0;
        bool budgetHit = false;

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types;
        }

        foreach (Type type in types)
        {
            if (type == null || !IsCombatFacing(type))
                continue;
            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            }
            catch
            {
                continue;
            }
            foreach (MethodInfo method in methods)
            {
                if (method.IsAbstract || method.ContainsGenericParameters || method.IsConstructor)
                {
                    skipped++;
                    continue;
                }
                try
                {
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    prepared++;
                }
                catch
                {
                    failed++;
                }
                ulong now = Time.GetTicksMsec();
                if (now - started >= (ulong)budget)
                {
                    budgetHit = true;
                    break;
                }
                if (now - frameStart >= PerFrameMs)
                {
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    frameStart = Time.GetTicksMsec();
                }
            }
            if (budgetHit)
                break;
        }

        PatchHelper.Log($"[JitWarmup] prepared={prepared} failed={failed} skipped={skipped} " +
                        $"budget_ms={budget} budget_hit={budgetHit} elapsed={Time.GetTicksMsec() - started:N0}ms.");
    }

    private static bool IsCombatFacing(Type type)
    {
        string name = type.FullName ?? string.Empty;
        foreach (string hint in NamespaceHints)
        {
            if (name.Contains(hint, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
