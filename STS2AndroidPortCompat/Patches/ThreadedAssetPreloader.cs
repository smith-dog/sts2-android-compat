using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Assets;

namespace STS2Mobile.Patches;

/// <summary>
/// Loads a set of resources without blocking the main thread.
///
/// The startup preload used ResourceLoader.Load() inside a loop that yielded one frame every eight
/// resources. One big texture or scene in such a batch stalls the frame for as long as the load takes,
/// which is what produced the 1.1-3.6 s frames measured in TASK-107 while a run was already on screen.
/// This unit issues ResourceLoader.LoadThreadedRequest() instead, keeps a bounded number of requests in
/// flight, polls them once per frame and only calls LoadThreadedGet() on the ones the loader has already
/// finished - so the main thread pays for the hand-off, not for the load.
///
/// It also refuses to start new requests while a run is in progress (StartupPreloadRunGate): in-flight
/// requests keep draining, so nothing piles up in the engine's queue.
/// </summary>
public static class ThreadedAssetPreloader
{
    public const int DefaultMaxInFlight = 6;
    private const int MaxLoggedNulls = 20;
    private const int MaxLoggedFailures = 30;

    public sealed class Result
    {
        public int Visited;
        public int CachedBefore;
        public int LoadedNow;
        public int NullLoads;
        public int Failed;
        public int PausedFrames;
        public ulong ElapsedMs;
    }

    /// <param name="paths">Resource paths to load, in the order they should be requested.</param>
    /// <param name="onProgress">Called with (visited, lastPath) after every completion.</param>
    /// <param name="yieldFrame">Awaits one frame.</param>
    /// <param name="maxInFlight">Concurrent threaded requests kept in flight.</param>
    public static async Task<Result> LoadAsync(
        IReadOnlyList<string> paths,
        Action<int, string> onProgress,
        Func<Task> yieldFrame,
        int maxInFlight = DefaultMaxInFlight)
    {
        var result = new Result();
        ulong started = Time.GetTicksMsec();
        var pending = new Queue<string>(paths);
        var inFlight = new List<string>(Math.Max(1, maxInFlight));
        string lastPath = paths.Count > 0 ? paths[0] : string.Empty;

        while (pending.Count > 0 || inFlight.Count > 0)
        {
            bool paused = StartupPreloadRunGate.IsRunActive;
            if (!paused)
            {
                while (pending.Count > 0 && inFlight.Count < maxInFlight)
                {
                    string path = pending.Dequeue();
                    result.Visited++;
                    lastPath = path;
                    if (PreloadManager.Cache.ContainsKey(path))
                    {
                        result.CachedBefore++;
                        continue;
                    }
                    Error error;
                    try
                    {
                        error = ResourceLoader.LoadThreadedRequest(path, "", useSubThreads: false, ResourceLoader.CacheMode.Reuse);
                    }
                    catch (Exception exception)
                    {
                        error = Error.CantOpen;
                        if (result.Failed++ < MaxLoggedFailures)
                            PatchHelper.Log($"Threaded preload request failed {path}: {exception.Message}");
                    }
                    if (error == Error.Ok)
                    {
                        inFlight.Add(path);
                    }
                    else
                    {
                        result.Failed++;
                        if (result.Failed <= MaxLoggedFailures)
                            PatchHelper.Log($"Threaded preload request rejected {path}: {error}");
                    }
                }
            }
            else
            {
                result.PausedFrames++;
            }

            for (int i = inFlight.Count - 1; i >= 0; i--)
            {
                string path = inFlight[i];
                ResourceLoader.ThreadLoadStatus status;
                try
                {
                    status = ResourceLoader.LoadThreadedGetStatus(path);
                }
                catch
                {
                    status = ResourceLoader.ThreadLoadStatus.Failed;
                }

                if (status == ResourceLoader.ThreadLoadStatus.Loaded)
                {
                    Resource resource = null;
                    try
                    {
                        resource = ResourceLoader.LoadThreadedGet(path);
                    }
                    catch (Exception exception)
                    {
                        if (result.Failed++ < MaxLoggedFailures)
                            PatchHelper.Log($"Threaded preload get failed {path}: {exception.Message}");
                    }
                    if (resource != null)
                    {
                        PreloadManager.Cache.SetAsset(path, resource);
                        result.LoadedNow++;
                    }
                    else if (result.NullLoads++ < MaxLoggedNulls)
                    {
                        PatchHelper.Log($"Threaded preload returned null: {path}");
                    }
                    inFlight.RemoveAt(i);
                    lastPath = path;
                    onProgress?.Invoke(result.Visited, lastPath);
                }
                else if (status == ResourceLoader.ThreadLoadStatus.Failed || status == ResourceLoader.ThreadLoadStatus.InvalidResource)
                {
                    result.Failed++;
                    if (result.Failed <= MaxLoggedFailures)
                        PatchHelper.Log($"Threaded preload failed: {path} ({status})");
                    inFlight.RemoveAt(i);
                    lastPath = path;
                    onProgress?.Invoke(result.Visited, lastPath);
                }
            }

            await yieldFrame();
        }

        result.ElapsedMs = Time.GetTicksMsec() - started;
        return result;
    }
}
