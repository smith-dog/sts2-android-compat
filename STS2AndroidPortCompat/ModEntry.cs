using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Godot;
using Godot.Bridge;
using Godot.NativeInterop;
using HarmonyLib;
using STS2Mobile.Patches;

namespace STS2Mobile;

// Entry point for the Android compatibility patcher.  The patch order mirrors
// ../s2/.cache/StS2-Launcher_Mod_Manager as closely as this Java-shell based
// port allows: early diagnostics first, BaseLib listener before ModManager can
// load user DLLs, then the same startup/platform/release/settings/layout/input/
// mod-loader groups.  Project-specific Android settings/shader/quick-restart
// patches are layered after the reference groups.
public static class ModEntry
{
    private static bool _applied;
    private static Harmony _harmony;

    // Swappy asks a replaceable provider for every Vulkan entry point it uses, once, when the first
    // swapchain is created.  Reaching that seam means running before Godot's renderer does, which in
    // this assembly is the module initializer: on device, InitializeGodotSharp below is never called
    // for the full compat pack, and Apply() already runs after the swapchain exists.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void InitializeModule()
    {
#if STS2_DIAG
        STS2Mobile.DevTools.SwappySwapchainCapture.Install("module_initializer");
#endif
    }

    // Godot's StringName debug check aborts the process with "BUG: Unreferenced
    // static string to 0" when a C#-created StringName wrapper is collected
    // while the native side still uses the name (observed 2026-10-03 for
    // "_recognize_path" and earlier for "_shaped_text_closest_character_pos",
    // both causing JNI aborts). Holding managed wrappers forever keeps each
    // native refcount above zero for the whole session.
    private static readonly StringName[] PinnedStaticStringNames =
    {
        new("_recognize_path"),
        new("_shaped_text_closest_character_pos"),
    };

    private static void PinStaticStringNames()
    {
        // Touch the wrappers so the type initializer has definitely run before
        // the engine or any patch starts resolving these names.
        _ = PinnedStaticStringNames.Length;
    }

    [UnmanagedCallersOnly]
    public static int InitializeGodotSharp(IntPtr godotDllHandle, IntPtr outManagedCallbacks, IntPtr unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        try
        {
            Console.Error.WriteLine($"[STS2Mobile] DIAG InitializeGodotSharp begin godotDllHandle=0x{godotDllHandle.ToInt64():x} outManagedCallbacks=0x{outManagedCallbacks.ToInt64():x} unmanagedCallbacks=0x{unmanagedCallbacks.ToInt64():x} unmanagedCallbacksSize={unmanagedCallbacksSize} assembly={SafeAssemblyLocation(typeof(ModEntry).Assembly)} baseDir={AppContext.BaseDirectory} cwd={SafeCurrentDirectory()} framework={RuntimeInformation.FrameworkDescription} os={RuntimeInformation.OSDescription} arch={RuntimeInformation.ProcessArchitecture}");
            DllImportResolver resolver = new GodotDllImportResolver(godotDllHandle).OnResolveDllImport;
            NativeLibrary.SetDllImportResolver(typeof(GodotObject).Assembly, resolver);
            Console.Error.WriteLine($"[STS2Mobile] DIAG InitializeGodotSharp resolver installed godotSharpAssembly={SafeAssemblyLocation(typeof(GodotObject).Assembly)}");
            NativeFuncs.Initialize(unmanagedCallbacks, unmanagedCallbacksSize);
            Console.Error.WriteLine("[STS2Mobile] DIAG InitializeGodotSharp NativeFuncs initialized");
            ManagedCallbacks.Create(outManagedCallbacks);
            Console.Error.WriteLine("[STS2Mobile] GodotSharp bootstrapped successfully");
            return 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[STS2Mobile] GodotSharp bootstrap failed: {exception}");
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    public static void Apply()
    {
        Console.Error.WriteLine($"[STS2Mobile] DIAG Apply entry applied={_applied} assembly={SafeAssemblyLocation(typeof(ModEntry).Assembly)} baseDir={AppContext.BaseDirectory} cwd={SafeCurrentDirectory()} temp={SafeTempPath()} framework={RuntimeInformation.FrameworkDescription} os={RuntimeInformation.OSDescription} arch={RuntimeInformation.ProcessArchitecture}");
        LogRuntimeSnapshot("apply_entry");
        if (_applied)
            return;
        _applied = true;

        EnsureAndroidTempDirectory();
        LogRuntimeSnapshot("after_temp_directory");

        PatchHelper.Log("Initializing STS2Mobile Android port compatibility.");
        CompatBuildInfo.Log();
        PinStaticStringNames();
        HarmonyAndroidCompat.Initialize();
        LogRuntimeSnapshot("after_harmony_android_compat_init");
        _harmony = new Harmony("com.sts2mobile");
        PatchHelper.Log($"DIAG Harmony instance created id=com.sts2mobile assembly={typeof(Harmony).Assembly.FullName} location={SafeAssemblyLocation(typeof(Harmony).Assembly)}");

        ApplyPatchGroup("Critical platform patches", () => PlatformPatches.Apply(_harmony));
        ApplyPatchGroup("Critical save path patches", () => SavePathPatches.Apply(_harmony));

        // Keep the Java in-game panel bridge independent from the large feature
        // patch group below.  A version-specific UI/input patch can legitimately
        // fail to apply, but that must not leave the panel's inspector waiting
        // forever for a host which was skipped only because it was last in that
        // group.
        ApplyPatchGroup("Developer tools bridge", () => STS2Mobile.DevTools.DevToolsHost.Start());

        ApplyPatchGroup("Mod framework and model patches", () =>
        {
            BaseLibCompatPatches.Apply(_harmony);
            RitsuLibCompatPatches.Apply(_harmony);
            EarlyLocalizationFallbackPatches.Apply(_harmony);
            DeferredModPatchQueue.Apply(_harmony);
            ModelDbInitPatch.Apply(_harmony);
            UnlockStateCompatPatches.Apply(_harmony);
        });

        // Harmony wrapper generation can initialize patched UI types on Android/Mono.
        // Install the early localization guard above before touching run-history screens.
        ApplyPatchGroup("Run history platform fallback patches", () => RunHistoryPatches.Apply(_harmony));
        ApplyPatchGroup("Android background audio lifecycle", () => AndroidAudioLifecyclePatches.Apply(_harmony));

        ApplyPatchGroup("Release/settings/display patches", () =>
        {
            ReleaseInfoPatches.Apply(_harmony);
            SavePathPatches.Apply(_harmony);
            SettingsPatches.Apply(_harmony);
            AndroidSettingsPatches.Apply(_harmony);
            DisplaySettingsPatches.Apply(_harmony);
            AndroidFontCoveragePatches.Apply(_harmony);
            UiScalePatches.Apply(_harmony);
        });

        ApplyPatchGroup("Android resource lifetime safety", () =>
        {
            AndroidAssetCacheLifecyclePatches.Apply(_harmony);
        });

        ApplyPatchGroup("Android ambient particle safety", () => AndroidParticlePreprocessPatches.Apply(_harmony));

        ApplyPatchGroup("Android vfx rigid particle collision", () => AndroidVfxRigidCollisionPatches.Apply(_harmony));

        ApplyPatchGroup("Mobile layout/input patches", () =>
        {
            MobileLayoutPatches.Apply(_harmony);
            EventLayoutPatches.Apply(_harmony);
            MerchantLayoutPatches.Apply(_harmony);
            MobileInputPolicyPatches.Apply(_harmony);
            TouchInputPatches.Apply(_harmony);
            CardRewardPatches.Apply(_harmony);
            EarlyAccessDisclaimerPatches.Apply(_harmony);
            FeedbackScreenPatches.Apply(_harmony);
            CombatBackgroundPatches.Apply(_harmony);
        });

        ApplyPatchGroup("Android runtime feature patches", () =>
        {
            AndroidUiSafetyPatches.Apply(_harmony);
            ExternalSettingsPatches.Apply(_harmony);
            AndroidInGameSettingsPatches.Apply(_harmony);
            ShaderCompatibilityPatches.Apply(_harmony);
            DebugMenuPatches.Apply(_harmony);
            TransitionMaterialPatches.Apply(_harmony);
            MapDrawingSceneCachePatches.Apply(_harmony);
            AndroidInputCompatPatches.Apply(_harmony);
            MobileSelectionConfirmationPatches.Apply(_harmony);
            MerchantSelectionConfirmationPatches.Apply(_harmony);
            MobileTooltipPatches.Apply(_harmony);
            MobileTapPreviewPatches.Apply(_harmony);
            MobileReactionButtonPatches.Apply(_harmony);
            MobileHandLayoutPatches.Apply(_harmony);
            ExtendedMultiplayerRoomPatches.Apply(_harmony);
            IntentAnimationPatches.Apply(_harmony);
            CombatAnimationWarmupPatches.Apply(_harmony);
            CombatWarmupRevealGatePatches.Apply(_harmony);
            CombatGcLatencyPatches.Apply(_harmony);
            GcCollectPolicy.Apply(_harmony);
            IdleOverlayCullingPatches.Apply();
            CombatBackgroundMerge.Apply(_harmony);
            CombatFxBake.Apply(_harmony);
            SpineUpdateThrottle.Apply();
            CombatVfxPoolPatches.Apply(_harmony);
            RuntimeAssetLoadingPatches.Apply(_harmony);
            SpineSkeletonDataSafetyPatches.Apply(_harmony);
            QuickRestartPatches.Apply(_harmony);
            AndroidRenderBudgetPatches.Apply(_harmony);
            RunScopedPreloadPatches.Apply(_harmony);
            LifecycleAndPerformancePatches.Apply(_harmony);
        });

        // TASK-051 (2026-10-03): the generic VFX pool (CombatVfxPoolPatches.
        // TryInstallGenericPool) is enabled again. The earlier removal blamed
        // mass patching for the StringName/JNI aborts, but investigation
        // showed those crashes are the pre-existing Godot static-StringName
        // recycling bug (PinnedStaticStringNames above) that also fires with
        // no pooling active; upstream has the same Android+C# crash cluster
        // (godotengine/godot #92590/#92319/#97798). Escape hatch without a
        // rebuild: settings key preload_vfx_pool_scope=stock.
#if STS2_DIAG
        ApplyPatchGroup("Android frame time recorder", () => AndroidFrameTimeRecorderPatches.Apply(_harmony));
        // Separate unit from the recorder on purpose: the recorder only measures frames, while this one
        // changes the scene (mounts an extracted VFX and flips one property per block) to attribute a
        // frame cost to a named resource. Stays off unless preload_diag_vfx_isolate is set.
        ApplyPatchGroup("VFX isolate ladder probe", () => STS2Mobile.DevTools.VfxIsolateProbe.Apply(_harmony));
        // Third separate unit: ablating one knob at a time inside the live fight. The menu ladder proved the
        // extracted creature scenes draw there yet cost only the menu floor (and mounting Spine scenes
        // aborted the process), so the centipede's 29-49 ms bill has to be attributed where it happens.
        // Stays off unless preload_diag_combat_ablate is set.
        ApplyPatchGroup("Combat ablation ladder probe", () => STS2Mobile.DevTools.CombatAblationProbe.Apply(_harmony));
        // TASK-107: whole-session frame/scene-load auditor and the opt-in AutoSlay trigger that
        // gives it unattended room transitions. Both are read-only for the game and stay off unless
        // their perf_audit_* settings keys are set.
        ApplyPatchGroup("Perf audit recorder", () => STS2Mobile.DevTools.PerfAuditPatches.Apply(_harmony));
        ApplyPatchGroup("Perf audit autoslay trigger", () => STS2Mobile.DevTools.AutoSlayTrigger.Apply(_harmony));
        // Fourth separate unit: the ladder above cannot reach background/floor/HUD, which is where the
        // remaining ~15 ms of a ~21 ms combat frame has to be. This one hides full-screen layers one at a
        // time (and all at once) and prices them with the same GPU ruler. Stays off unless
        // preload_diag_layer_probe is set.
        ApplyPatchGroup("Full-screen layer probe", () => STS2Mobile.DevTools.FullScreenLayerProbe.Apply(_harmony));
        ApplyPatchGroup("Combat background dump", () => STS2Mobile.DevTools.CombatBackgroundDump.Apply(_harmony));
#else
        // AndroidFrameTimeRecorderPatches (FrameDiag window/stall logging) is
        // diagnostics-only and stays unregistered in normal builds. Build the
        // diagnostics DLL with -p:Sts2Diag=true instead of editing this line.
#endif
        ApplyPatchGroup("LAN/mod-loader diagnostic patches", () =>
        {
            LanMultiplayerBootstrapPatches.Apply(_harmony);
            ModLoaderPatches.Apply(_harmony);
            SaveDiagnosticPatches.Apply(_harmony);
        });

        ApplyPatchGroup("Render diagnostic patches", () => RenderDiagnosticPatches.Apply(_harmony));
        PatchHelper.Log("Android port compatibility patch pass finished.");
        LogRuntimeSnapshot("apply_finished");
    }

    private static void ApplyPatchGroup(string label, Action apply)
    {
        try
        {
            apply();
            PatchHelper.Log($"{label} applied.");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"{label} failed: {exception}");
        }
    }

    private static void LogRuntimeSnapshot(string phase)
    {
        try
        {
            var assemblyDir = Path.GetDirectoryName(SafeAssemblyLocation(typeof(ModEntry).Assembly));
            var filesDir = TryResolveFilesDirFromPublishDir(assemblyDir);
            PatchHelper.Log($"DIAG runtime_snapshot phase={phase}; assembly_dir={assemblyDir}; files_dir={filesDir}; base_dir={AppContext.BaseDirectory}; cwd={SafeCurrentDirectory()}; TMPDIR={System.Environment.GetEnvironmentVariable("TMPDIR") ?? "<null>"}; TMP={System.Environment.GetEnvironmentVariable("TMP") ?? "<null>"}; TEMP={System.Environment.GetEnvironmentVariable("TEMP") ?? "<null>"}; Path.GetTempPath={SafeTempPath()}; loaded_assemblies={DescribeLoadedAssemblies()}");
            LogFileSnapshot(phase, assemblyDir, "STS2Mobile.dll");
            LogFileSnapshot(phase, assemblyDir, "0Harmony.dll");
            LogFileSnapshot(phase, assemblyDir, "MonoMod.Core.dll");
            LogFileSnapshot(phase, assemblyDir, "MonoMod.Utils.dll");
            LogFileSnapshot(phase, assemblyDir, "MonoMod.Iced.dll");
            LogFileSnapshot(phase, assemblyDir, "GodotSharp.dll");
            LogFileSnapshot(phase, assemblyDir, "sts2.dll");
            LogFileSnapshot(phase, assemblyDir, "sts2.deps.json");
            LogFileSnapshot(phase, assemblyDir, "sts2.runtimeconfig.json");
            if (!string.IsNullOrWhiteSpace(filesDir))
            {
                LogFileSnapshot(phase, filesDir, "port_compat.pck");
                LogFileSnapshot(phase, Path.Combine(filesDir, "launcher"), "selected_instance.json");
                LogFileSnapshot(phase, Path.Combine(filesDir, "launcher"), "selected_compat_pack.json");
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"DIAG runtime_snapshot failed phase={phase}: {exception}");
        }
    }

    private static void LogFileSnapshot(string phase, string dir, string name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                PatchHelper.Log($"DIAG file_snapshot phase={phase}; name={name}; dir=<empty>");
                return;
            }
            var path = Path.Combine(dir, name);
            var file = new FileInfo(path);
            PatchHelper.Log($"DIAG file_snapshot phase={phase}; path={path}; exists={file.Exists}; bytes={(file.Exists ? file.Length : -1L)}; mtime_utc={(file.Exists ? file.LastWriteTimeUtc.ToString("O") : "<missing>")}");
            if (file.Exists && file.Length <= 8192 && (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                var text = File.ReadAllText(path).Replace('\n', ' ').Replace('\r', ' ');
                if (text.Length > 2000)
                    text = text.Substring(0, 2000) + "...<truncated>";
                PatchHelper.Log($"DIAG file_text phase={phase}; path={path}; text={text}");
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"DIAG file_snapshot failed phase={phase}; dir={dir}; name={name}; error={exception.Message}");
        }
    }

    private static string DescribeLoadedAssemblies()
    {
        try
        {
            var names = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetName().Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Where(name => name.Equals("STS2Mobile", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("sts2", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("0Harmony", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("MonoMod", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("GodotSharp", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
            return string.Join(",", names);
        }
        catch (Exception exception)
        {
            return "<failed:" + exception.Message + ">";
        }
    }

    private static string SafeAssemblyLocation(System.Reflection.Assembly assembly)
    {
        try
        {
            return assembly?.Location ?? "<null>";
        }
        catch (Exception exception)
        {
            return "<failed:" + exception.Message + ">";
        }
    }

    private static string SafeCurrentDirectory()
    {
        try
        {
            return Directory.GetCurrentDirectory();
        }
        catch (Exception exception)
        {
            return "<failed:" + exception.Message + ">";
        }
    }

    private static string SafeTempPath()
    {
        try
        {
            return Path.GetTempPath();
        }
        catch (Exception exception)
        {
            return "<failed:" + exception.Message + ">";
        }
    }

    private static void EnsureAndroidTempDirectory()
    {
        try
        {
            // Android does not guarantee a process-wide /tmp directory. MonoMod/Harmony's
            // shared-state bootstrap writes a temporary DMD assembly via Path.GetTempPath();
            // if the runtime falls back to /tmp on devices where it is absent,
            // HarmonySharedState's type initializer is permanently poisoned and every patch
            // appears to fail even though STS2Mobile.dll was loaded successfully.
            //
            // This entry point runs very early in GodotSharp startup. Avoid Godot APIs here:
            // on some vendor ROMs, calling Engine/OS before the script bridge has finished
            // initializing can trip native StringName lifetime assertions and terminate the
            // process. Derive a writable private directory from this managed assembly instead.
            var tempDir = ResolveWritableTempDirectory();
            if (string.IsNullOrWhiteSpace(tempDir))
            {
                PatchHelper.Log("Failed to configure Android temp directory; no writable candidate found. Harmony may fall back to /tmp.");
                return;
            }

            System.Environment.SetEnvironmentVariable("TMPDIR", tempDir);
            System.Environment.SetEnvironmentVariable("TMP", tempDir);
            System.Environment.SetEnvironmentVariable("TEMP", tempDir);

            PatchHelper.Log($"Android temp directory configured for Harmony/MonoMod: {tempDir}");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"Failed to configure Android temp directory; Harmony may fall back to /tmp: {exception}");
        }
    }

    private static string ResolveWritableTempDirectory()
    {
        var assemblyDir = Path.GetDirectoryName(typeof(ModEntry).Assembly.Location);
        var filesDir = TryResolveFilesDirFromPublishDir(assemblyDir);

        string[] candidates =
        {
            TryBuildEnvironmentCandidate("TMPDIR", null),
            TryBuildEnvironmentCandidate("TMP", null),
            TryBuildEnvironmentCandidate("TEMP", null),
            TryGetRuntimeTempPath(),
            string.IsNullOrWhiteSpace(filesDir) ? null : Path.Combine(filesDir, "tmp"),
            string.IsNullOrWhiteSpace(assemblyDir) ? null : Path.Combine(assemblyDir, "tmp"),
            TryBuildEnvironmentCandidate("HOME", "tmp"),
            TryBuildEnvironmentCandidate("ANDROID_DATA", "local/tmp/sts2mobile"),
        };

        foreach (var candidate in candidates)
        {
            if (TryPrepareTempDirectory(candidate, out var prepared))
                return prepared;
        }
        // Resolve this fallback lazily: AppPaths caches DataDir process-wide, so the
        // normal environment and publish-layout candidates must get the first chance.
        if (TryPrepareTempDirectory(TryGetDataDirTempFallback(), out var dataDirTemp))
            return dataDirTemp;

        return null;
    }

    private static string TryResolveFilesDirFromPublishDir(string assemblyDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(assemblyDir))
                return null;

            var dir = new DirectoryInfo(assemblyDir);
            // Expected: <files>/.godot/mono/publish/arm64/STS2Mobile.dll
            if (dir.Name == "arm64"
                && dir.Parent?.Name == "publish"
                && dir.Parent.Parent?.Name == "mono"
                && dir.Parent.Parent.Parent?.Name == ".godot"
                && dir.Parent.Parent.Parent.Parent != null)
            {
                return dir.Parent.Parent.Parent.Parent.FullName;
            }
        }
        catch
        {
            // Try the next candidate.
        }
        return null;
    }

    private static string TryGetDataDirTempFallback()
    {
        try
        {
            var dataDir = STS2Mobile.Android.AppPaths.DataDir;
            return string.IsNullOrWhiteSpace(dataDir) ? null : Path.Combine(dataDir, "tmp");
        }
        catch
        {
            return null;
        }
    }

    private static string TryBuildEnvironmentCandidate(string variable, string relativePath)
    {
        try
        {
            var root = System.Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(root))
                return null;
            return string.IsNullOrWhiteSpace(relativePath) ? root : Path.Combine(root, relativePath);
        }
        catch
        {
            return null;
        }
    }

    private static string TryGetRuntimeTempPath()
    {
        try
        {
            return Path.GetTempPath();
        }
        catch
        {
            return null;
        }
    }

    private static bool TryPrepareTempDirectory(string candidate, out string prepared)
    {
        prepared = null;
        try
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate == "/tmp")
                return false;

            var fullPath = Path.GetFullPath(candidate);
            Directory.CreateDirectory(fullPath);

            // Validate writability now so Harmony/MonoMod does not discover a bad temp path
            // inside HarmonySharedState's static initializer, which cannot recover cleanly.
            var probe = Path.Combine(fullPath, ".sts2mobile_tmp_probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            prepared = fullPath;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
