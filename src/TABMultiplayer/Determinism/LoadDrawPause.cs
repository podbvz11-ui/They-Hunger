using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using DXVision;
using HarmonyLib;
using ZX.Loading;

namespace TABMultiplayer.Determinism
{
    /// <summary>
    /// Loading hang fix (2026-12-11): the main thread draws almost no frames while the level loads on the loader task.
    /// About one two-window load in seven froze for good, at 0 % CPU (a deadlock, not slowness). Every dump showed the
    /// same two threads: the loader building the map's mountain pieces one by one (SequentialPhysics makes the load
    /// sequential, so it allocates for ~30 s), stuck inside the runtime while creating an exception; and the main thread
    /// drawing the loading screen, stopped in cooperative mode inside DXGame.SetCamera's system loop. So from
    /// ZXLoadingScreenPreload.Start until Finish (the game's loader task calls both around loadScene, Finish in a
    /// finally) the main thread draws a frame only every 2 s (RenderPatch): about 15 instead of ~900. Windows messages
    /// are still handled. The steps after the load (FinishLoadScreen, fades, showScene) run in normal frames again.
    /// ini DrawDuringLoad=true turns it off.
    /// </summary>
    internal static class LoadDrawPause
    {
        public static bool Enabled = true;

        private static int _loading;
        private static long _skipped, _drawn;

        public static bool Loading => Volatile.Read(ref _loading) != 0;

        [HarmonyPatch(typeof(ZXLoadingScreenPreload), nameof(ZXLoadingScreenPreload.Start))]
        private static class StartPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (!Enabled) return;
                Interlocked.Exchange(ref _skipped, 0);
                Interlocked.Exchange(ref _drawn, 0);
                _lastFrameMs = Clock.ElapsedMilliseconds;
                Volatile.Write(ref _loading, 1);
                Log.Info("LoadDrawPause: level load started, drawing paused until it ends");
            }
        }

        [HarmonyPatch(typeof(ZXLoadingScreenPreload), nameof(ZXLoadingScreenPreload.Finish))]
        private static class FinishPatch
        {
            [HarmonyFinalizer]
            private static void Finalizer()
            {
                if (Volatile.Read(ref _loading) == 0) return;
                Volatile.Write(ref _loading, 0);
                Log.Info("LoadDrawPause: level load ended, " + Interlocked.Read(ref _skipped) + " paints without drawing, " + Interlocked.Read(ref _drawn) + " frames drawn");
            }
        }

        private static readonly AccessTools.FieldRef<DXPostMethodManager, ConcurrentQueue<Action>> Pending =
            AccessTools.FieldRefAccess<DXPostMethodManager, ConcurrentQueue<Action>>("_PendingMethods");
        private static readonly Func<string, Exception, bool> AbsorbFrameFault =
            AccessTools.Method(typeof(DXFaultGuard), "AbsorbFrameFault") is System.Reflection.MethodInfo m
                ? AccessTools.MethodDelegate<Func<string, Exception, bool>>(m) : null;
        private static long _lastFrameMs;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        /// <summary>
        /// The load hands work to the main thread with InvokeOnStartFrame, and waits for some of it (the minimap image in
        /// LoadLevel). So the frame's queues still run on every paint, only the drawing is left out; and a whole frame
        /// runs every 2 s, for anything not known here and to keep the loading screen alive.
        /// </summary>
        [HarmonyPatch(typeof(DXGame), nameof(DXGame.OnRender))]
        private static class RenderPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXGame __instance)
            {
                if (Volatile.Read(ref _loading) == 0) return true;
                long now = Clock.ElapsedMilliseconds;
                if (now - _lastFrameMs >= 2000)
                {
                    _lastFrameMs = now;
                    Interlocked.Increment(ref _drawn);
                    return true;
                }
                // The load's work for the main thread (entities added to the scene, the minimap image, atlas preloads)
                // runs as in a frame, only without drawing: the start-frame queue, then the finish-frame queue.
                Drain(__instance.PostMethods_OnStartFrame, "OnStartFrame");
                Drain(__instance.PostMethods_OnFinishFrame, "OnFinishFrame");
                Interlocked.Increment(ref _skipped);
                Thread.Sleep(5); // the repaint pumps ask again within milliseconds
                return false;
            }
        }

        /// <summary>As DXGame.ExecutePostMethods: a fault the game's guard absorbs in a frame is absorbed here too.</summary>
        private static void Drain(DXPostMethodManager queue, string phase)
        {
            if (queue == null) return;
            var pending = Pending(queue);
            if (pending == null || pending.IsEmpty) return;
            try
            {
                queue.ExecuteAll();
            }
            catch (Exception ex)
            {
                if (AbsorbFrameFault == null || !AbsorbFrameFault(phase, ex)) throw;
            }
        }
    }
}
