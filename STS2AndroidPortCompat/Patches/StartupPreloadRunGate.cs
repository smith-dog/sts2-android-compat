using System;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Runs;

namespace STS2Mobile.Patches;

/// <summary>
/// Lets the startup preload stand aside while a run is on screen.
///
/// TASK-107 measured what happens when it does not: the deferred startup preload (842 resources), the VFX
/// scene warmup (312 scenes) and the run's own asset session all ran at the same time as the first rooms,
/// and the recorder caught six frames between 1.1 s and 3.6 s in that window - the whole frame inside the
/// process step, with none of the load seams firing. The preload is a menu-time nicety; it must never
/// compete with gameplay for the main thread.
/// </summary>
public static class StartupPreloadRunGate
{
    /// <summary>True while a run is in progress (RunManager has a state).</summary>
    public static bool IsRunActive
    {
        get
        {
            try
            {
                return RunManager.Instance != null && RunManager.Instance.IsInProgress;
            }
            catch
            {
                // A run manager that cannot answer must not freeze the preload forever.
                return false;
            }
        }
    }

    /// <summary>
    /// Waits one frame at a time while a run is active, up to <paramref name="maxFrames"/> frames.
    /// Returns the number of frames spent waiting.
    /// </summary>
    public static async Task<int> WaitWhileRunActiveAsync(Func<Task> yieldFrame, int maxFrames)
    {
        int waited = 0;
        while (IsRunActive && waited < maxFrames)
        {
            await yieldFrame();
            waited++;
        }
        return waited;
    }
}
