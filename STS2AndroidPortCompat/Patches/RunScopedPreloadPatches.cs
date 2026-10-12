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

// TASK-051: scope the warm-cache to the run's character and the current act, the way the user
// designed it on 2026-10-09 (load this act's monsters, drop the previous act's; preload only the
// chosen character's cards).
//
// Why these two hook points: the game already rebuilds AssetSets.RunSet from
// PreloadManager.GetRunAssetPaths(characters, isMultiplayer) at run start and REPLACES AssetSets.Act
// with act.AssetPaths on every act entry (PreloadManager.cs:77), then loads Common+Run+Act inside
// its own loading session (LoadAssetSets("Act="+act.Id.Entry, ...)). Enriching those two path
// sources therefore puts our extras in the game's own loading screen and under the game's own
// per-act replacement, instead of inventing a parallel loader.
//
// Step S0 (report-only) and step S1 (enrichment) live together because they are the same concern.
// preload_scope_mode=scoped is the in-service default: the startup collector skips the groups this unit
// covers, the chosen character's cards and the current act's creatures are merged into the game's own
// sets, and the previous act's pins are released on act entry (S2) so its sweep can reclaim them.
// preload_scope_mode=global is the rollback valve: it restores the old global warm-up exactly, nothing
// added, nothing skipped, only the S0 report lines.
// The two gates are deliberately independent. preload_scope_probe_enabled switches the S0 report
// postfixes only; the enrichment is switched by the mode. Gating both on the probe would mean that
// turning the probe off while the mode stays scoped skips the startup collection AND never enriches,
// leaving every act's assets to load on demand in the middle of a run.
public static class RunScopedPreloadPatches
{
    internal const string Tag = "[RunScope]";
    private const string ScopeModeKey = "preload_scope_mode";

    private static readonly string[] CardPathProperties =
    {
        "PortraitPath", "FramePath", "BannerTexturePath", "PortraitBorderPath",
        "EnergyIconPath", "OverlayPath", "AncientBorderPath", "AncientTextBgPath",
    };

    private static readonly string[] EncounterPathProperties =
    {
        "ScenePath", "BossNodePath",
    };

    private static ulong _lastReportedMsec;
    private static int _actReports;
    private static int _runReports;
    private static readonly Dictionary<string, string[]> ActExtrasCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
    private static readonly Dictionary<string, string[]> RunExtrasCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
    private static string _previousActKey = "";
    private static string[] _previousActExtras = Array.Empty<string>();

    // The extras released by the most recent act swap. Releasing a pin only drops our claim on the path,
    // so the swap is not proven until the game's own sweep actually lets those paths out of the cache;
    // the unload filter reports against this set.
    private static readonly HashSet<string> ReleasedActPaths = new HashSet<string>(StringComparer.Ordinal);
    private static string _releasedActKey = "";
    private static bool _enrichmentInstalled;

    public static bool IsScopedMode()
    {
        return string.Equals(AndroidSettingsBridge.GetString(ScopeModeKey, "scoped"), "scoped", StringComparison.OrdinalIgnoreCase);
    }

    // The startup collector may only skip the groups this unit covers when the enrichment really is
    // installed; a failed target lookup must not be able to leave the act assets uncollected.
    public static bool ScopedEnrichmentActive()
    {
        return IsScopedMode() && _enrichmentInstalled;
    }

    internal static string ReleasedActKey => _releasedActKey;

    internal static int CountReleasedActPaths(IEnumerable<string> paths)
    {
        if (paths == null || ReleasedActPaths.Count == 0)
            return 0;
        int count = 0;
        foreach (string path in paths)
        {
            if (path != null && ReleasedActPaths.Contains(path))
                count++;
        }
        return count;
    }

    public static void Apply(Harmony harmony)
    {
        bool reportEnabled = AndroidSettingsBridge.GetBool("preload_scope_probe_enabled", true);
        bool scoped = IsScopedMode();
        if (!reportEnabled && !scoped)
        {
            PatchHelper.Log($"{Tag} disabled: preload_scope_probe_enabled=false and mode={ModeName()}.");
            return;
        }

        try
        {
            var loadAct = AccessTools.Method(typeof(PreloadManager), nameof(PreloadManager.LoadActAssets));
            var loadRun = AccessTools.Method(typeof(PreloadManager), nameof(PreloadManager.LoadRunAssets));
            var getRunPaths = AccessTools.Method(typeof(PreloadManager), "GetRunAssetPaths");
            var actAssetPaths = AccessTools.PropertyGetter(typeof(ActModel), nameof(ActModel.AssetPaths));
            if (loadAct == null || loadRun == null || getRunPaths == null || actAssetPaths == null)
            {
                PatchHelper.Log($"{Tag} target lookup failed: LoadActAssets={loadAct != null} LoadRunAssets={loadRun != null} GetRunAssetPaths={getRunPaths != null} ActModel.AssetPaths={actAssetPaths != null}.");
                return;
            }
            if (reportEnabled)
            {
                harmony.Patch(loadAct, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(LoadActAssetsPostfix)));
                harmony.Patch(loadRun, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(LoadRunAssetsPostfix)));
            }
            if (scoped)
            {
                harmony.Patch(getRunPaths, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(GetRunAssetPathsPostfix)));
                harmony.Patch(actAssetPaths, postfix: new HarmonyMethod(typeof(RunScopedPreloadPatches), nameof(ActAssetPathsPostfix)));
                _enrichmentInstalled = true;
            }
            PatchHelper.Log($"{Tag} installed: mode={ModeName()} report={reportEnabled} enrich={scoped} enrich=GetRunAssetPaths(cards)+ActModel.AssetPaths(monsters) card_props={CardPathProperties.Length}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} install failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static string ModeName() => IsScopedMode() ? "scoped" : "global";

    // ---- step S1: enrichment of the game's own scoped sets ----

    public static void GetRunAssetPathsPostfix(IEnumerable<CharacterModel> characters, bool isMultiplayer, ref IEnumerable<string> __result)
    {
        if (!IsScopedMode() || __result == null)
            return;
        var timer = Stopwatch.StartNew();
        try
        {
            var chosen = (characters ?? Enumerable.Empty<CharacterModel>()).Where(c => c != null).ToArray();
            string key = string.Join("+", chosen.Select(Name));
            bool cacheHit = RunExtrasCache.ContainsKey(key);
            string[] extras = cacheHit ? RunExtrasCache[key] : CacheRunExtras(key, chosen);
            var merged = new HashSet<string>(__result, StringComparer.Ordinal);
            int before = merged.Count;
            foreach (string path in extras)
                merged.Add(path);
            PatchHelper.Log($"{Tag} S1 run-enrich: characters={key} game_paths={before:N0} scoped_added={merged.Count - before:N0} scoped_total={merged.Count:N0} cache={(cacheHit ? "hit" : "built")} multiplayer={isMultiplayer} elapsed={timer.ElapsedMilliseconds}ms");
            __result = merged;
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} S1 run-enrich failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    public static void ActAssetPathsPostfix(ActModel __instance, ref IEnumerable<string> __result)
    {
        if (!IsScopedMode() || __instance == null || __result == null)
            return;
        var timer = Stopwatch.StartNew();
        try
        {
            string key = Name(__instance);
            bool newAct = !string.Equals(key, _previousActKey, StringComparison.Ordinal);
            string[] extras;
            bool cacheHit = ActExtrasCache.TryGetValue(key, out extras) && extras != null;
            if (!cacheHit)
                extras = CacheActExtras(key, __instance);

            // The extras live inside AssetSets.Act, which the game counts as "needed", so this unit
            // never pins them; a non-zero release count comes from the learned-warm list having
            // pinned them during play. Releasing a pin only re-admits the asset to the game's own
            // unload sweep - we never call Unload ourselves (PreloadManager.cs:177).
            int released = 0;
            if (newAct && _previousActExtras.Length > 0)
            {
                if (IsUnpinPreviousEnabled())
                {
                    released = LifecycleAndPerformancePatches.ReleaseProtectedPaths(_previousActExtras);
                    ReleasedActPaths.Clear();
                    foreach (string path in _previousActExtras)
                        ReleasedActPaths.Add(path);
                    _releasedActKey = _previousActKey;
                }
                else
                {
                    ReleasedActPaths.Clear();
                    _releasedActKey = "";
                    PatchHelper.Log($"{Tag} S2 act-swap suppressed by preload_act_unpin_previous=false: previous={_previousActKey} candidates={_previousActExtras.Length:N0}");
                }
            }

            var merged = new HashSet<string>(__result, StringComparer.Ordinal);
            int before = merged.Count;
            foreach (string path in extras)
                merged.Add(path);
            if (newAct)
            {
                _previousActKey = key;
                _previousActExtras = extras;
            }
            PatchHelper.Log($"{Tag} S2 act-enrich: act={key} new_act={newAct} game_paths={before:N0} scoped_added={merged.Count - before:N0} scoped_total={merged.Count:N0} cache={(cacheHit ? "hit" : "built")} unpin_previous={IsUnpinPreviousEnabled()} released_pins={released:N0} protected_total={LifecycleAndPerformancePatches.ProtectedWarmAssetPathCount:N0} elapsed={timer.ElapsedMilliseconds}ms {MemoryLine()}");
            __result = merged;
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} S2 act-enrich failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static bool IsUnpinPreviousEnabled()
    {
        return AndroidSettingsBridge.GetBool("preload_act_unpin_previous", true);
    }

    // Every path this unit contributes goes through here. The model properties are name conventions
    // (card overlays, monster spine skel data), and this build's pck does not contain all of them -
    // an unverified path handed to the game's loading session costs a threaded attempt, a sync retry,
    // an error with a full C# backtrace, and because a failed load is never cached it repeats on
    // EVERY later loading session (measured 2026-10-12: 337 missing paths, 6,038 failures, a fixed
    // +4 s on every room entry). Engine.Exists is a pck lookup, so it filters them out for free.
    private static bool AddPath(HashSet<string> target, string path, ref int droppedMissing)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("res://", StringComparison.Ordinal))
            return false;
        if (!ResourceLoader.Exists(path, ""))
        {
            droppedMissing++;
            return false;
        }
        return target.Add(path);
    }

    private static string[] CacheRunExtras(string key, CharacterModel[] characters)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        int cards = 0;
        int failures = 0;
        int droppedMissing = 0;
        foreach (CharacterModel character in characters)
        {
            cards += AddCardPaths(result, SafeCards(character?.CardPool), out int perCharacterFailures, ref droppedMissing);
            failures += perCharacterFailures;
        }
        foreach (CardPoolModel pool in SafeSharedPools())
            cards += AddCardPaths(result, pool == null ? null : pool.AllCards, out _, ref droppedMissing);
        RunExtrasCache[key] = result.ToArray();
        PatchHelper.Log($"{Tag} S1 run extras built: characters={key} cards={cards:N0} paths={result.Count:N0} path_failures={failures:N0} dropped_missing={droppedMissing:N0}");
        return RunExtrasCache[key];
    }

    private static string[] CacheActExtras(string key, ActModel act)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var timer = Stopwatch.StartNew();
        int visited = 0;
        int blocked = 0;
        int encounters = 0;
        int encounterFailures = 0;
        int droppedMissing = 0;

        foreach (EncounterModel encounter in SafeEnumerate(() => act.AllEncounters))
        {
            if (encounter == null)
                continue;
            encounters++;
            try
            {
                foreach (string path in ReflectPaths(encounter, EncounterPathProperties))
                    AddPath(result, path, ref droppedMissing);
                foreach (string path in SafeEnumerableStrings(() => encounter.ExtraAssetPaths))
                    AddPath(result, path, ref droppedMissing);
                foreach (string path in SafeEnumerableStrings(() => encounter.MapNodeAssetPaths))
                    AddPath(result, path, ref droppedMissing);
                foreach (MonsterModel monster in SafeEnumerate(() => encounter.AllPossibleMonsters))
                    AddMonsterPaths(result, monster, ref visited, ref blocked, ref droppedMissing);
            }
            catch (Exception exception)
            {
                encounterFailures++;
                if (encounterFailures <= 3)
                    PatchHelper.Log($"{Tag} S1 encounter skipped ({Name(encounter)}): {exception.GetType().Name}: {exception.Message}");
            }
        }

        foreach (MonsterModel monster in SafeEnumerate(() => act.AllMonsters))
            AddMonsterPaths(result, monster, ref visited, ref blocked, ref droppedMissing);

        ActExtrasCache[key] = result.ToArray();
        PatchHelper.Log($"{Tag} S1 act extras built: act={key} encounters={encounters:N0} monsters_visited={visited:N0} guard_fallback={blocked:N0} encounter_failures={encounterFailures:N0} paths={result.Count:N0} dropped_missing={droppedMissing:N0} elapsed={timer.ElapsedMilliseconds}ms");
        return ActExtrasCache[key];
    }

    private static void AddMonsterPaths(HashSet<string> target, MonsterModel monster, ref int visited, ref int blocked, ref int droppedMissing)
    {
        if (monster == null)
            return;
        visited++;
        try
        {
            foreach (string path in monster.AssetPaths ?? Enumerable.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(path))
                    AddPath(target, path, ref droppedMissing);
            }
        }
        catch (Exception exception)
        {
            bool guard = exception.Message.Contains("incorrect place");
            if (guard)
                blocked++;
            // VisualsPath is a plain path string, so the creature's visuals warm even when its
            // intents need a run-scoped mutable instance (TASK-051 F99).
            foreach (string fallback in ReflectPaths(monster, new[] { "VisualsPath" }))
                AddPath(target, fallback, ref droppedMissing);
        }
    }

    private static int AddCardPaths(HashSet<string> target, IEnumerable<CardModel> cards, out int failures, ref int droppedMissing)
    {
        int count = 0;
        failures = 0;
        foreach (CardModel card in SafeEnumerate(() => cards))
        {
            if (card == null)
                continue;
            count++;
            try
            {
                foreach (string path in ReflectPaths(card, CardPathProperties))
                    AddPath(target, path, ref droppedMissing);
            }
            catch
            {
                failures++;
            }
        }
        return count;
    }

    private static IEnumerable<CardModel> SafeCards(CardPoolModel pool)
    {
        try
        {
            return pool?.AllCards;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<CardPoolModel> SafeSharedPools()
    {
        try
        {
            return ModelDb.AllSharedCardPools ?? Enumerable.Empty<CardPoolModel>();
        }
        catch
        {
            return Enumerable.Empty<CardPoolModel>();
        }
    }

    // ---- step S0: report the scope and what each way costs, change nothing ----

    public static void LoadActAssetsPostfix(ActModel act)
    {
        _actReports++;
        try
        {
            PathCount monsters = CountMonsterAssetPaths(act);
            PatchHelper.Log($"{Tag} S0 act-enter #{_actReports}: {DescribeScope()} mode={(IsScopedMode() ? "scoped" : "global")} game_act_set={SafeCount(() => AssetSets.Act?.Count ?? -1):N0} monsters={monsters.Total:N0} encounters={SafeCount(() => act?.AllEncounters?.Count() ?? -1):N0} monster_paths={monsters.Paths:N0} guard_fallback={monsters.GuardBlocked:N0} list_failures={monsters.Failures:N0} cached_extras={ActExtrasCache.Count} elapsed={monsters.ElapsedMilliseconds}ms {MemoryLine()}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} S0 act-enter report failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    public static void LoadRunAssetsPostfix(IEnumerable<CharacterModel> characters)
    {
        _runReports++;
        var timer = Stopwatch.StartNew();
        try
        {
            var chosen = (characters ?? Enumerable.Empty<CharacterModel>()).Where(c => c != null).ToArray();
            string chosenIds = string.Join("+", chosen.Select(Name));
            var scratch = new HashSet<string>(StringComparer.Ordinal);
            int characterCards = 0;
            int sharedCards = 0;
            int pathFailures = 0;
            int droppedMissing = 0;
            foreach (CharacterModel character in chosen)
            {
                characterCards += AddCardPaths(scratch, SafeCards(character?.CardPool), out int failures, ref droppedMissing);
                pathFailures += failures;
            }
            foreach (CardPoolModel pool in SafeSharedPools())
                sharedCards += AddCardPaths(scratch, pool == null ? null : pool.AllCards, out _, ref droppedMissing);
            PatchHelper.Log($"{Tag} S0 run-enter #{_runReports}: {DescribeScope()} mode={(IsScopedMode() ? "scoped" : "global")} characters={chosenIds} character_cards={characterCards:N0} shared_cards={sharedCards:N0} scoped_card_paths={scratch.Count:N0} path_failures={pathFailures:N0} dropped_missing={droppedMissing:N0} global_cards_for_reference={SafeCount(() => ModelDb.AllCards.Count()):N0} game_run_set={SafeCount(() => AssetSets.RunSet?.Count ?? -1):N0} cached_extras={RunExtrasCache.Count} elapsed={timer.ElapsedMilliseconds}ms {MemoryLine()}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{Tag} S0 run-enter report failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private readonly struct PathCount
    {
        public PathCount(int total, int paths, int guardBlocked, int failures, long elapsedMilliseconds)
        {
            Total = total;
            Paths = paths;
            GuardBlocked = guardBlocked;
            Failures = failures;
            ElapsedMilliseconds = elapsedMilliseconds;
        }

        public int Total { get; }
        public int Paths { get; }
        public int GuardBlocked { get; }
        public int Failures { get; }
        public long ElapsedMilliseconds { get; }
    }

    private static PathCount CountMonsterAssetPaths(ActModel act)
    {
        var timer = Stopwatch.StartNew();
        int paths = 0;
        int blocked = 0;
        int failures = 0;
        int total = 0;
        if (act != null)
        {
            foreach (MonsterModel monster in SafeEnumerate(() => act.AllMonsters))
            {
                if (monster == null)
                    continue;
                total++;
                try
                {
                    paths += monster.AssetPaths?.Count() ?? 0;
                }
                catch (Exception exception)
                {
                    if (exception.Message.Contains("incorrect place"))
                        blocked++;
                    else
                        failures++;
                }
            }
        }
        return new PathCount(total, paths, blocked, failures, timer.ElapsedMilliseconds);
    }

    private static IEnumerable<T> SafeEnumerate<T>(Func<IEnumerable<T>> provider)
    {
        try
        {
            return provider() ?? Enumerable.Empty<T>();
        }
        catch
        {
            return Enumerable.Empty<T>();
        }
    }

    private static IEnumerable<string> SafeEnumerableStrings(Func<IEnumerable<string>> provider)
    {
        return SafeEnumerate(provider);
    }

    private static List<string> ReflectPaths(object source, string[] properties)
    {
        var result = new List<string>();
        Type type = source.GetType();
        foreach (string property in properties)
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
                // A property that cannot answer contributes no path; the asset stays on the old path.
            }
        }
        return result;
    }

    private static string DescribeScope()
    {
        try
        {
            RunState state = RunManager.Instance?.DebugOnlyGetState();
            if (state == null)
                return "scope=no-run";
            string characters = string.Join("+", SafeEnumerate(() => state.Players).Select(p => Name(p?.Character)).Where(n => !string.IsNullOrEmpty(n)));
            return $"scope=act{state.CurrentActIndex}+{Name(state.Act)} floor={state.ActFloor} players={characters}";
        }
        catch (Exception exception)
        {
            return $"scope=unavailable({exception.GetType().Name}:{exception.Message})";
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
