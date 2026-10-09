using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

// TASK-051, Step 0 of the run/act-scoped preload design (user proposal 2026-10-09).
//
// The game already owns the two scopes this design needs: AssetSets.RunSet is rebuilt by
// PreloadManager.GetRunAssetPaths(characters, isMultiplayer) at run start, and AssetSets.Act is
// REPLACED with act.AssetPaths on every act entry (PreloadManager.cs:77), with LoadActAssets called
// again on act advance (RunManager.cs:2654). So "load this act's monsters, drop the previous act's"
// is the game's own behaviour; what defeats it today is our global warm-cache protection.
//
// Step 0 changes no loading, no unloading and no collections. It postfixes the two game entry
// points and reports, on device: which act/character scope we are in, how many paths the game's own
// sets hold, and what a scoped monster/card enumeration would cost compared with today's global
// preload. Everything here is read-only enumeration of path strings.
public static class RunScopedPreloadPatches
{
    private const string Step = "S0";
    private const string Tag = "[RunScope S0]";

    private static readonly string[] CardPathProperties =
    {
        "PortraitPath", "FramePath", "BannerTexturePath", "PortraitBorderPath",
        "EnergyIconPath", "OverlayPath", "AncientBorderPath", "AncientTextBgPath",
    };

    private static ulong _lastReportedMsec;
    private static int _actReports;
    private static int _runReports;

    public static void Apply(Harmony harmony)
    {
        if (!AndroidSettingsBridge.GetBool("preload_scope_probe_enabled", true))
        {
            PatchHelper.Log($"{Tag} disabled by preload_scope_probe_enabled=false (step {Step}).");
            return;
        }

        try
        {
            var loadAct = AccessTools.Method(typeof(PreloadManager), nameof(PreloadManager.LoadActAssets));
            var loadRun = AccessTools.Method(typeof(PreloadManager), nameof(PreloadManager.LoadRunAssets));
            if (loadAct == null || loadRun == null)
            {
                PatchHelper.Log($"{Tag} target lookup failed: LoadActAssets={loadAct != null} LoadRunAssets={loadRun != null}.");
                return;
            }
            harmony.Patch(loadAct, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(LoadActAssetsPostfix)));
            harmony.Patch(loadRun, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(LoadRunAssetsPostfix)));
            PatchHelper.Log($"{Tag} probe installed: step={Step} mode=report-only targets=PreloadManager.LoadActAssets,PreloadManager.LoadRunAssets card_props={CardPathProperties.Length}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} install failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    public static void LoadActAssetsPostfix(ActModel act)
    {
        _actReports++;
        var timer = Stopwatch.StartNew();
        try
        {
            string scope = DescribeScope();
            int gameActPaths = SafeCount(() => AssetSets.Act?.Count ?? -1);
            int monsters = SafeCount(() => act?.AllMonsters?.Count() ?? -1);
            int encounters = SafeCount(() => act?.AllEncounters?.Count() ?? -1);
            var monsterPaths = CountMonsterAssetPaths(act);
            PatchHelper.Log($"{Tag} act-enter #{_actReports}: {scope} game_act_set={gameActPaths:N0} monsters={monsters:N0} encounters={encounters:N0} monster_paths={monsterPaths.Paths:N0} monster_guard_fallback={monsterPaths.GuardBlocked:N0} monster_list_failures={monsterPaths.Failures:N0} elapsed={timer.ElapsedMilliseconds}ms {MemoryLine()}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} act-enter report failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    public static void LoadRunAssetsPostfix(IEnumerable<CharacterModel> characters)
    {
        _runReports++;
        var timer = Stopwatch.StartNew();
        try
        {
            var chosen = (characters ?? Enumerable.Empty<CharacterModel>()).Where(c => c != null).ToArray();
            string chosenIds = string.Join("+", chosen.Select(c => Name(c)));
            int scopedCards = 0;
            int scopedPaths = 0;
            int failures = 0;
            foreach (CharacterModel character in chosen)
            {
                int cards = SafeCount(() => character.CardPool?.AllCards?.Count() ?? -1);
                if (cards > 0)
                    scopedCards += cards;
                scopedPaths += CountCardPaths(character, out int cardFailures);
                failures += cardFailures;
            }
            int sharedCards = SafeCount(() => ModelDb.AllSharedCardPools.Sum(p => p.AllCards.Count()));
            int sharedPaths = ModelDb.AllSharedCardPools.Sum(p => CountCardPaths(p.AllCards, out _));
            int globalCards = SafeCount(() => ModelDb.AllCards.Count());
            PatchHelper.Log($"{Tag} run-enter #{_runReports}: {DescribeScope()} characters={chosenIds} scoped_cards={scopedCards:N0} scoped_card_paths={scopedPaths:N0} shared_cards={sharedCards:N0} shared_paths={sharedPaths:N0} path_failures={failures:N0} global_cards_for_reference={globalCards:N0} game_run_set={SafeCount(() => AssetSets.RunSet?.Count ?? -1)} elapsed={timer.ElapsedMilliseconds}ms {MemoryLine()}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} run-enter report failed: {exception.GetType().Name}: {exception.Message}");
        }
    }


    private static string DescribeScope()
    {
        try
        {
            RunState state = RunManager.Instance?.DebugOnlyGetState();
            if (state == null)
                return "scope=no-run";
            string characters = string.Join("+", SafePlayers(state).Select(p => Name(p?.Character)).Where(n => !string.IsNullOrEmpty(n)));
            return $"scope=act{state.CurrentActIndex}+{Name(state.Act)} floor={state.ActFloor} players={characters}";
        }
        catch (Exception exception)
        {
            return $"scope=unavailable({exception.GetType().Name}:{exception.Message})";
        }
    }

    private static IEnumerable<Player> SafePlayers(RunState state)
    {
        try
        {
            return state.Players ?? Enumerable.Empty<Player>();
        }
        catch
        {
            return Enumerable.Empty<Player>();
        }
    }

    private static string Name(object model)
    {
        try
        {
            if (model == null)
                return "-";
            var id = model.GetType().GetProperty("Id");
            object value = id?.GetValue(model);
            return value == null ? model.GetType().Name : $"{model.GetType().Name}/{value}";
        }
        catch
        {
            return model == null ? "-" : model.GetType().Name;
        }
    }

    private readonly struct PathCount
    {
        public PathCount(int paths, int guardBlocked, int failures)
        {
            Paths = paths;
            GuardBlocked = guardBlocked;
            Failures = failures;
        }

        public int Paths { get; }
        public int GuardBlocked { get; }
        public int Failures { get; }
    }

    private static PathCount CountMonsterAssetPaths(ActModel act)
    {
        int paths = 0;
        int blocked = 0;
        int failures = 0;
        if (act == null)
            return new PathCount(0, 0, 0);
        try
        {
            foreach (MonsterModel monster in act.AllMonsters ?? Enumerable.Empty<MonsterModel>())
            {
                if (monster == null)
                    continue;
                try
                {
                    paths += monster.AssetPaths?.Count() ?? 0;
                }
                catch (Exception exception)
                {
                    if (exception.GetType().Name.Contains("Canonical") || exception.Message.Contains("incorrect place"))
                        blocked++;
                    else
                        failures++;
                }
            }
        }
        catch (Exception exception)
        {
            failures++;
            PatchHelper.Log($"{Tag} act monster list unavailable: {exception.GetType().Name}: {exception.Message}");
        }
        return new PathCount(paths, blocked, failures);
    }

    private static int CountCardPaths(IEnumerable<CardModel> cards, out int failures)
    {
        int count = 0;
        failures = 0;
        foreach (CardModel card in cards ?? Enumerable.Empty<CardModel>())
        {
            if (card == null)
                continue;
            try
            {
                count += ReflectPaths(card).Count;
            }
            catch
            {
                failures++;
            }
        }
        return count;
    }

    private static int CountCardPaths(CharacterModel character, out int failures)
    {
        try
        {
            return CountCardPaths(character?.CardPool?.AllCards, out failures);
        }
        catch
        {
            failures = 0;
            return 0;
        }
    }

    private static List<string> ReflectPaths(object source)
    {
        var result = new List<string>();
        Type type = source.GetType();
        foreach (string property in CardPathProperties)
        {
            try
            {
                var info = type.GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (info == null || info.PropertyType != typeof(string))
                    continue;
                if (info.GetValue(source) is string value && !string.IsNullOrWhiteSpace(value))
                    result.Add(value);
            }
            catch
            {
                // A property that cannot answer simply contributes no path; the card stays unloaded.
            }
        }
        return result;
    }

    private static int SafeCount(Func<int> provider)
    {
        try
        {
            return provider();
        }
        catch
        {
            return -1;
        }
    }

    private static string MemoryLine()
    {
        try
        {
            ulong videoMemory = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed);
            int resources = (int)Performance.GetMonitor(Performance.Monitor.ObjectResourceCount);
            int cached = PreloadManager.Cache.GetCacheKeys().Count();
            ulong since = _lastReportedMsec == 0 ? 0UL : Time.GetTicksMsec() - _lastReportedMsec;
            _lastReportedMsec = Time.GetTicksMsec();
            return $"vram={videoMemory / (1024 * 1024):N0}MB resources={resources:N0} cached_assets={cached:N0} since_previous={since:N0}ms";
        }
        catch (Exception exception)
        {
            return $"vram=unavailable({exception.GetType().Name})";
        }
    }
}
