using System;
using System.IO;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;

namespace TABMultiplayer.Determinism
{
    /// <summary>
    /// On every level/savegame load: re-read the config, set the player mode
    /// (singleplayer or the game's built-in deterministic multiplayer mode),
    /// and start a new StateRecorder run.
    /// </summary>
    [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.LoadLevel))]
    internal static class DeterminismTest
    {
        private static StateRecorder _recorder;

        /// <summary>Settings of the current level load.</summary>
        internal static Config CurrentConfig => _config;

        /// <summary>The run of the current level (stays set after it finished, until the level unloads).</summary>
        internal static StateRecorder CurrentRecorder => _recorder;

        /// <summary>
        /// False while LoadLevel runs (on the loading thread). It builds the level's GUI (_OGUI) there; main-thread code
        /// that adds objects to it in the meantime makes LoadLevel fail with "Collection was modified" and the game stays
        /// on the loading screen (2026-11-30: our network status overlay did that, about 1 load in 7).
        /// </summary>
        internal static volatile bool LevelReady = true;
        /// <summary>Levels loaded so far (main thread reads it to tell the level on screen from the next one).</summary>
        internal static volatile int LevelLoads;
        private static DXGame _subscribedTo;
        private static Config _config;

        // Prefix: the player mode must be set before LoadLevel runs, because LoadLevel seeds
        // the AI behaviour RNG only when the game is in multiplayer mode.
        [HarmonyPrefix]
        private static void Prefix(DXLevel level)
        {
            try
            {
                LevelReady = false;
                LoadLeftovers.Reset();
                _recorder?.Finish("aborted: new level loaded");
                _recorder = null;

                _config = Config.Load(ModEntry.DataPath);
                Settlements.ResourceBoost.Off(); // single player: the game's own economy
                Settlements.HungerRules.Defaults(); // single player: the default rules (a session game sets the host's below)
                bool sessionGame = Net.Session.TakePendingGame();
                Extras.ExtrasLoader.BeforeLevelLoad(sessionGame); // optional game rules (Expert Veterancy): set or removed before the level loads
                ParallelZombies.PerformanceMode = sessionGame && Net.Session.PerformanceMode; // the host's lobby option, the same on every PC
                PhysicsSleep.Reset();
                PhysicsSleep.Enabled = _config.TestPhysicsSleep;
                ParallelPhysics.ParallelStart = _config.TestParallelStartPhysics;
                PhysicsSleep.RestTicks = _config.TestSleepRestSteps > 0 ? _config.TestSleepRestSteps : 30;
                PhysicsSleep.NoBodyWhenFar = _config.TestFarZombiesNoBody;
                PhysicsSleep.BodilessSerial = _config.TestBodilessSerial;
                ParallelZombies.CheckCachedComponents = _config.TestCheckCachedComponents;
                TestBot.ShiftOrders = _config.TestBotShift;
                ParallelZombies.FarEveryMask = _config.TestFarZombieEvery >= 4 ? 3 : 1;
                DeterministicClock.MergedClockStep = _config.TestMergedClockStep;
                LifeUpdateFast.Enabled = _config.TestLifeUpdateFast;
                ChaseGroupsFix.Enabled = _config.TestChaseGroupsFix;
                LogicThreadPriority.Level = _config.TestLogicThreadPriority;
                FastEntityUpdate.ParallelPass = _config.TestParallelEntityPass;
                GoldTrace.From = _config.TestTraceGoldFrom; GoldTrace.To = _config.TestTraceGoldTo;
                StatsOnTick = _config.TestStatsOnTick;
                SimRandom.LoadIdCallers = _config.TestTraceLoadIds ? new System.Collections.Generic.Dictionary<string, int>() : null;
                if (ParallelZombies.PerformanceMode) Log.Info("ParallelZombies: performance mode on (idle zombies far from every colony think every 2nd tick)");
                if (sessionGame)
                {
                    _config.ForSession(keepTestSettings: Net.AutoSession.Enabled || (Net.Replay.Playing && !string.IsNullOrEmpty(_config.AutoRun)), debugLogs: Net.Session.DebugLogs);
                    Settlements.ResourceBoost.Configure(Net.Session.ResourceFactor, Net.Session.GameIsNewMap);
                    Settlements.HungerRules.FromSession(); // the host's They Hunger rules, the same on every PC
                }
                else if (ZXGame.get_Current()?.LoadingSaveGame == true)
                {
                    _config.AdvanceSequence(ModEntry.DataPath); // only savegame loads count as test runs
                }
                // Fixed seed for a new level. A savegame gets a seed from its own content (the same for every player):
                // with 12345 again, the ID generator repeated the IDs of the session that made the save, the new
                // entities' IDs collided with saved zombies, and AddEntityToList gave those zombies new IDs that
                // differed per player (the restore desync of 2026-11-30).
                int seed = 12345;
                if (ZXGame.get_Current()?.LoadingSaveGame == true && level != null) seed ^= SaveSeed(level);
                SimRandom.Reset(_config.DeterministicMode && _config.SeedRandom, seed: seed);
                if (seed != 12345) Log.Info("SimRandom: savegame seed " + seed + " (from the saved entity IDs)");
                DeterministicClock.Reset(_config.DeterministicMode && _config.OwnClock, seed: 12345);
                SimRandom.ProbeFrom = _config.ProbeFromTick;
                EntityProbe.Reset(_config.TraceEntity);
                AngleWatch.Reset(_config.WatchEntities);
                RenderSmoothness.Reset();
                RenderPosition.TestNoDisplayPosition = _config.TestRenderNoDisplayPosition;
                GrassQuality.Enforce = _config.EnforceGrassQuality;
                if (Instance.Id == 2 && System.Enum.TryParse(_config.TestGrassQualityInstance2, true, out DXVision.DXQuality4Type tq)) GrassQuality.TestOverride = tq;
                else if (!SettingsVariation.Active) GrassQuality.TestOverride = null;
                SimRandom.StartTrace(_config.ProbeTicks);
                SimScheduler.Reset();
                PhysicsProbe.Reset();
                InputCapture.Reset(_config.DeterministicMode ? _config.ReplayInputs : null);

                // Milestone 5: network lockstep (NetMode = host / client / auto; auto = instance 1 hosts).
                Net.Lockstep.TestLatencyMs = _config.TestLatencyMs;
                Net.Lockstep.TestLatencyUntilTick = _config.TestLatencyUntilTick;
                Net.Lockstep.AdaptiveDelay = _config.AdaptiveDelay;
                Net.LiveFix.Enabled = _config.LiveDesyncFix;
                DeterministicClock.CatchUp = _config.CatchUp;
                TestBot.Reset(_config.TestBotEveryMs);
                Profiler.Reset(_config.Profile, _config.ProfileZombieParts);
                DeterministicClock.OverlapDrawing = _config.OverlapDrawing;
                DeterministicClock.DecoupledDrawing = _config.DecoupledDrawing && _config.OverlapDrawing;
                DeterministicClock.SmoothDrawing = _config.SmoothDrawing;
                DeterministicClock.CatchUpBehindTicks = _config.CatchUpBehindTicks;
                DeterministicClock.FrameBudgetMs = _config.CatchUpFrameBudgetMs;
                DeterministicClock.PendingFrameMs = _config.PendingFrameMs;
                DeterministicClock.PhysicsOnTickThread = _config.TestPhysicsOnTickThread;
                PendingRenderKeep.CullEnabled = _config.TestPendingCull;
                FlowFields.Enabled = _config.FlowFields;
                FlowFields.Reset();
                Settlements.Economy.InputWithOwnSettlement = !_config.TestOldInputContext;
                Settlements.Economy.CursorWithOwnSettlement = !_config.TestOldCursorContext;
                ParallelZombies.Reset(_config.DeterministicMode && _config.ParallelZombies, SimRandom.Seed,
                    Instance.Id == 2 && _config.TestParallelWorkersInstance2 > 0 ? _config.TestParallelWorkersInstance2 : _config.ParallelWorkers);
                TABMultiplayer.Settlements.Settlements.TestSelectAny = Instance.Id == 2 && _config.TestSelectAnyInstance2;
                GateStructureFix.Reset();
                DeterministicClock.TestSlowFramesMs = Instance.Id == 2 ? _config.TestSlowFramesInstance2Ms : 0;
                if (DeterministicClock.TestSlowFramesMs > 0) Log.Info("TestSlowFramesInstance2Ms: every frame sleeps " + DeterministicClock.TestSlowFramesMs + " ms");
                DeterministicClock.TestOldOrderPlacement = _config.TestOldOrderPlacement;
                if (DeterministicClock.TestOldOrderPlacement) Log.Info("TestOldOrderPlacement: orders run before the start-frame queue (the old frame order)");
                Net.Lockstep.TestStallEvery = Instance.Id == 2 ? _config.TestStallInstance2Every : 0;
                if (Net.Lockstep.TestStallEvery > 0) Log.Info("TestStallInstance2Every: every " + Net.Lockstep.TestStallEvery + "th boundary's orders wait one frame here");
                if (_config.TestLatencyMs > 0) Log.Info("TestLatencyMs: every lockstep message waits " + _config.TestLatencyMs + " ms");
                string netMode = _config.NetMode;
                if (netMode == "auto") netMode = Instance.Id == 1 ? "host" : "client";
                if (sessionGame)
                    Net.Session.StartLockstep(_config.InputDelay);
                else if (_config.DeterministicMode && (netMode == "host" || netMode == "client"))
                    Net.Lockstep.Start(netMode, _config.NetAddress, _config.NetPort, _config.InputDelay, _config.AutoRun, _config.NetPlayers);
                else
                    Net.Lockstep.Stop();

                // Object pool: whether DXPool.New returns a recycled object depends on when objects were freed,
                // which happens after rendering (frame timing). Recycled and fresh projectiles reach the scene
                // differently, so impacts moved by a tick. The game's own editor runs with the pool disabled.
                DXPool.Enabled = !_config.DeterministicMode;
                ZXGame.set_PlayerMode(_config.DeterministicMode
                    ? ZXGame.ZXPlayerModeType.Multiplayer
                    : ZXGame.ZXPlayerModeType.Singleplayer);
                Log.Info("LoadLevel '" + level?.Name + "' (savegame: " + ZXGame.get_Current()?.LoadingSaveGame + "). "
                         + _config + " -> IsIADeterministic=" + DXGame.IsIADeterministic);
            }
            catch (Exception ex)
            {
                Log.Error("LoadLevel prefix failed", ex);
            }
            SimRandom.EnterLevelLoad(); // seeded random + sequential For for the rest of LoadLevel
        }

        [HarmonyFinalizer]
        private static void Finalizer(Exception __exception)
        {
            SimRandom.ExitLevelLoad();
            LevelReady = true;
            if (__exception == null) LevelLoads++;
            // The game only logs "Error when loading scene: Exception!" and the window then stays on the loading screen.
            if (__exception != null) Log.Error("LoadLevel failed", __exception);
        }

        /// <summary>
        /// LoadLevel waits (without a timeout) until the minimap image is made on the main thread. If making it throws,
        /// nobody sets the wait handle and the game stays on the loading screen: log it.
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.TryGetMiniMapImage))]
        private static class MiniMapPatch
        {
            [HarmonyFinalizer]
            private static void Finalizer(Exception __exception)
            {
                if (__exception != null) Log.Error("TryGetMiniMapImage failed (LoadLevel waits for it)", __exception);
            }
        }

        /// <summary>A hash of all entity IDs in a loaded level: equal for every player loading the same save.</summary>
        private static int SaveSeed(DXLevel level)
        {
            ulong h = 14695981039346656037UL;
            foreach (DXEntity e in level.Entities)
            {
                if (e == null) continue;
                h ^= e.ID;
                h *= 1099511628211UL;
            }
            // The level's own entities are the map: the same in every later save of one game. A save made during a session
            // (Save and Exit, a resync, an autosave) then got the seed of the game's start, and the ID generator repeated the
            // IDs of everything made since (2026-12-01: "Entity ID is taken", effects vs the bots' buildings). The colony's
            // saved entities and its time differ per save: mix them in (order-free, so a dictionary's order does not matter).
            ZX.ZXLevelState st = ZX.ZXLevelState.get_Current();
            if (st?.LevelEntities != null)
            {
                ulong sum = 0;
                foreach (ulong id in st.LevelEntities.Keys) { ulong x = id * 0x9E3779B97F4A7C15UL; sum += x ^ (x >> 31); }
                h ^= sum + (ulong)st.LevelEntities.Count;
                h *= 1099511628211UL;
                h ^= (ulong)st.GameTimeInSeconds;
                h *= 1099511628211UL;
            }
            return (int)(h ^ (h >> 32));
        }

        [HarmonyPostfix]
        private static void Postfix(DXLevel level)
        {
            try
            {
                if (_config == null) return;

                // End-of-tick hook: scheduled delayed actions, then the recorder.
                DXGame game = DXGame.Current;
                if (game != _subscribedTo)
                {
                    if (_subscribedTo != null) _subscribedTo.EventOnUpdate -= OnLogicTick;
                    game.EventOnUpdate += OnLogicTick;
                    _subscribedTo = game;
                }
                SceneInitScope.ArmAfterLoad();
                if (_config.RecordTicks <= 0) return;

                string mode = _config.DeterministicMode ? "MP" : "SP";
                string name = new string((level?.Name ?? "level").Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                string dir = Path.Combine(ModEntry.DataPath, "runs", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + mode + "-" + name + Instance.FileSuffix.Replace(".", "-"));
                _recorder = new StateRecorder(dir, _config.RecordTicks, _config.DumpEvery, _config.PauseWhenDone);
                Log.Info("Recording " + _config.RecordTicks + " ticks into " + dir + " (starts at the first logic tick; don't give any commands)");
            }
            catch (Exception ex)
            {
                Log.Error("LoadLevel postfix failed", ex);
            }
        }

        /// <summary>Leaving the level (lost, won, back to menu): write what we have.</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UnLoadLevel))]
        private static class UnLoadLevelPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try
                {
                    _recorder?.Finish("level unloaded");
                    _recorder = null;
                }
                catch (Exception ex)
                {
                    Log.Error("UnLoadLevel prefix failed", ex);
                }
            }
        }

        /// <summary>ini TestStatsOnTick (default on): the economy totals at the end of every tick (see OnLogicTick).</summary>
        public static bool StatsOnTick = true;

        private static void OnLogicTick()
        {
            try
            {
                if (SimRandom.LoadIdCallers != null)
                {
                    var callers = SimRandom.LoadIdCallers;
                    SimRandom.LoadIdCallers = null;
                    lock (callers) foreach (var kv in callers.OrderByDescending(k => k.Value)) Log.Info("LoadIds: " + kv.Value + " x " + kv.Key);
                }
                SimScheduler.RunDue();
                TABMultiplayer.Settlements.Defeat.OnTickEnd(DeterministicClock.Ticks);
                TABMultiplayer.Settlements.Mayors.OnTickEnd(DeterministicClock.Ticks);
                GoldTrace.OnTickEnd(DeterministicClock.Ticks);
                Extras.ExtrasLoader.OnTickEnd(DeterministicClock.Ticks); // optional rules (Expert Veterancy abilities); nothing when not loaded
                // The economy totals (gold income, storage, army upkeep) for the next tick: the game computes them at every drawn
                // frame start, and the tick that pays out gold uses them. How many frames fall between two ticks differs per
                // PC (frame rate, catching up), so a payout could use older totals on one PC (found 2026-12-04: a replay's
                // gold went another way at a payout, 4 runs in 5). Computed here at the end of every tick as well, the same
                // on every PC. The computation reads the buildings and units only (no state of its own).
                if (StatsOnTick && ZX.ZXLevelState.get_EnableUpdateResourceStats())
                {
                    EnhancerCache.SimStats++; // simulation order: may rebuild the enhancer lists
                    try { ZX.ZXLevelState.get_Current()?.UpdateResourcesStats(); }
                    finally { EnhancerCache.SimStats--; }
                }
                long hashStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (Net.Lockstep.Active) Net.Lockstep.OnTickEnd(DeterministicClock.Ticks);
                if (Profiler.Enabled) Profiler.Add("mod:lockstep state hash", System.Diagnostics.Stopwatch.GetTimestamp() - hashStart);
                Profiler.OnTickEnd(DeterministicClock.Ticks);
                SpeedLog.OnTickEnd(DeterministicClock.Ticks);
            }
            catch (Exception ex)
            {
                Log.Error("SimScheduler failed", ex);
            }

            StateRecorder recorder = _recorder;
            if (recorder == null || recorder.Finished) return;
            long recStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                recorder.OnLogicTick();
                if (Profiler.Enabled) Profiler.Add("mod:recorder", System.Diagnostics.Stopwatch.GetTimestamp() - recStart);
            }
            catch (Exception ex)
            {
                Log.Error("Recorder failed, stopping this run", ex);
                recorder.Finish("error");
            }
        }
    }
}
