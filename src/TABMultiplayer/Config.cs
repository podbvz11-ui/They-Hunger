using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TABMultiplayer
{
    /// <summary>
    /// Settings from Mods\TABMultiplayer\TABMultiplayer.ini (key = value, # comments).
    /// Re-read on every level load, so you can change it between two test runs without restarting.
    /// </summary>
    internal sealed class Config
    {
        public const string FileName = "TheyHunger.ini";

        /// <summary>Switch the game into its built-in multiplayer mode (DXGame.IsIADeterministic).</summary>
        public bool DeterministicMode { get; private set; }

        /// <summary>Record a checksum for this many logic ticks after a level loads (30 ticks = 1 s game time). 0 = off.</summary>
        public int RecordTicks { get; private set; } = 0;

        /// <summary>Write a full per-entity dump every N ticks (for finding what diverged). 0 = never.</summary>
        public int DumpEvery { get; private set; } = 30;

        /// <summary>In deterministic mode: seed DXRandom.Global and entity IDs on the logic tick (SimRandom).</summary>
        public bool SeedRandom { get; private set; } = true;

        /// <summary>In deterministic mode: drive GameTime ourselves, one fixed tick per frame, physics after logic.</summary>
        public bool OwnClock { get; private set; } = true;

        /// <summary>Pause the game when recording finishes.</summary>
        public bool PauseWhenDone { get; private set; } = true;

        /// <summary>
        /// Optional list like "SP,SP,MP,MP": each level load takes the next entry (progress kept in
        /// ModeSequence.state). When the list is used up, DeterministicMode applies again.
        /// </summary>
        public string ModeSequence { get; private set; } = "";

        /// <summary>
        /// Savegame name (without extension) to restore on every game start from
        /// Mods\TheyHunger\pinned-saves. The game saves automatically on exit, so without
        /// this every test run would start where the previous one ended.
        /// </summary>
        public string RestoreSaveOnStart { get; private set; } = "";

        /// <summary>Savegame name to load automatically from the main menu (unattended test runs). Empty = off.</summary>
        public string AutoRun { get; private set; } = "";

        /// <summary>With AutoRun: after loading and unpausing, leave the game open for the player (no recording needed, no
        /// auto-close, message windows allowed, ModeSequence not needed). Used by toolsplay-two.ps1.</summary>
        public bool AutoRunPlay { get; private set; }

        /// <summary>Test: after applying its own network order, keep that order's units selected, like a human player does.</summary>
        public bool TestKeepLocalSelection { get; private set; }

        /// <summary>Test (AutoRun): every second the camera centres on the first selected unit, like a human following their troops.</summary>
        public bool TestCameraFollowSelection { get; private set; }

        /// <summary>Diagnostics: entity IDs whose Angle/TargetAngle changes are logged to angle-watch.csv (AngleWatch).</summary>
        public string WatchEntities { get; private set; } = "";

        /// <summary>Security: a client loads the host's save only with the game's own types and a few safe framework types (Net/SaveFilter). Default true.</summary>
        public bool SaveTypeFilter { get; private set; } = true;

        /// <summary>Diagnostics (HiddenStateProbe): every zombie's turn/walk state per tick of the first 60 into hidden.csv, and writes to it from outside the simulation into the log.</summary>
        public bool RecordHiddenState { get; private set; }

        /// <summary>Test: the old jittery render (units not moved by the render at all), to calibrate RenderSmoothness.</summary>
        public bool TestRenderNoDisplayPosition { get; private set; }

        /// <summary>Test: window 2 pretends its own grass setting is this (e.g. Low), to show the grass desync. Empty = off.</summary>
        public string TestGrassQualityInstance2 { get; private set; } = "";

        /// <summary>Test: false = do not force the same grass setting in multiplayer (shows the desync the fix prevents).</summary>
        public bool EnforceGrassQuality { get; private set; } = true;

        /// <summary>Test: window 2 sees a completely different set of game options (Determinism.SettingsVariation).</summary>
        public bool TestDifferentSettingsInstance2 { get; private set; }

        /// <summary>
        /// Test: this window saves into Saves.tests (not synced by Steam Cloud) instead of Saves. Read at game start. Also the
        /// marker of a test/dev window: only then does an instance 2+ get its own save folder (Saves.tests.i2, ...).
        /// </summary>
        public bool TestSaveFolder { get; private set; }

        /// <summary>
        /// Test: this window runs silently in the background (Determinism.BackgroundTest): windowed (TestWindowSize), never
        /// activated or raised, no sound output, and it never writes the player's Configuration.txt. Read at game start.
        /// run-tests.ps1 and ui-check.ps1 set it by default; normal play leaves it off.
        /// </summary>
        public bool TestBackground { get; private set; }

        /// <summary>Test: client size of a TestBackground window, "1280x720" by default; "0" keeps the player's resolution.</summary>
        public string TestWindowSize { get; private set; } = "1280x720";

        /// <summary>
        /// Test: the campaign guard (CampaignGuard: inventory, backup, recovery) works on this folder instead of
        /// Documents\My Games\They Are Billions, and then also runs in a TestSaveFolder window. Empty = the real folder.
        /// </summary>
        public string TestDocumentsFolder { get; private set; } = "";

        /// <summary>Test: guard (almost) every game method against endless recursion (Determinism.StackGuard.ApplyWide).</summary>
        public bool TestStackGuardWide { get; private set; }

        /// <summary>True when ModeSequence is set and not all of its steps were used yet.</summary>
        public bool HasSequenceStepsLeft { get; private set; }

        /// <summary>Diagnostics: tick where the trace / rng / body-detail / dense-dump windows start (default 0).</summary>
        public int ProbeFromTick { get; private set; }

        /// <summary>Milestone 5: off / host / client / auto (auto: instance 1 hosts, others join).</summary>
        public string NetMode { get; private set; } = "off";

        public string NetAddress { get; private set; } = "127.0.0.1";

        public int NetPort { get; private set; } = 27750;

        /// <summary>TCP test sessions: number of players the host waits for (2-4); instances 2..N join as clients.</summary>
        public int NetPlayers { get; private set; } = 2;

        /// <summary>Check GitHub for a newer release at game start and install it (Updater). Default true.</summary>
        public bool AutoUpdate { get; private set; } = true;
        /// <summary>One zip per multiplayer game in game-zips (Net.GameZip).</summary>
        public bool GameZips { get; private set; } = true;
        public bool TestGameZips { get; private set; }
        /// <summary>Also copy every game zip to this folder (e.g. a network drive); empty: only Mods\TABMultiplayer\game-zips.</summary>
        public string GameZipFolder { get; private set; } = "";
        /// <summary>
        /// Host: where the clients' logs and merged.log of each game are also written live (Net.LiveLog). Empty: GameZipFolder\
        /// TABMultiplayer-logs, else W:\TABMultiplayer-logs when W: exists (not in test windows); "off": only the local client-logs.
        /// </summary>
        public string LiveLogFolder { get; private set; } = "";

        /// <summary>Unattended lobby test (Net.AutoSession): off / auto / host / join.</summary>
        public string AutoSession { get; private set; } = "";
        public int AutoSessionPlayers { get; private set; } = 2;
        public string AutoSessionSave { get; private set; } = "";
        public string AutoSessionAddress { get; private set; } = "127.0.0.1";
        public int AutoSessionPort { get; private set; } = 27750;

        /// <summary>Lockstep input delay in ticks (30 ticks = 1 s): the minimum; it goes up by itself when the ping needs it (AdaptiveDelay).</summary>
        public int InputDelay { get; private set; } = 4;

        /// <summary>Test only: every outgoing lockstep message waits this many ms (round trip = 2x). 0 = off.</summary>
        public int TestLatencyMs { get; private set; }

        /// <summary>Test only: TestLatencyMs stops at this tick (0 = never), to test the delay going down again.</summary>
        public long TestLatencyUntilTick { get; private set; }

        /// <summary>Raise the input delay when the ping needs it (default on). Off = always InputDelay.</summary>
        public bool AdaptiveDelay { get; private set; } = true;
        /// <summary>
        /// Live desync correction (Net.LiveFix, default on; the host's value decides): after a state-hash mismatch the host
        /// sends its state of the differing entities, economy and random generators and the clients apply it between two
        /// ticks; the full reload only when that cannot work. Off: the full reload right away (as before 2026-12-04).
        /// </summary>
        public bool LiveDesyncFix { get; private set; } = true;

        /// <summary>Run extra ticks in a frame when this PC falls behind (default on).</summary>
        public bool CatchUp { get; private set; } = true;

        /// <summary>Test only: instance 2 sleeps this many ms in every frame (a slow PC). 0 = off.</summary>
        public int TestSlowFramesInstance2Ms { get; private set; }

        /// <summary>Test only: every window gives a random order this often (determinism fuzz test, TestBot). 0 = off.</summary>
        public int TestBotEveryMs { get; private set; }

        /// <summary>
        /// Phase C (in development): the host's lobby gives every player an own settlement (own Command Center), or a
        /// shared one (same settlement number). Off = one shared colony for everyone, as before.
        /// </summary>
        public bool Settlements { get; private set; }

        /// <summary>Test only: every settlement of a new settlement game starts rich (gold, wood, stone, iron), so bots research and build.</summary>
        public bool TestRich { get; private set; }

        /// <summary>Test only: settlement 2's Command Center is destroyed at this tick (0 = never).</summary>
        public int TestDestroySettlement2AtTick { get; private set; }
        /// <summary>Test only: settlement 2's Command Center (the first one without settlements) gets the Great Telescope at this tick, almost finished (0 = never; Determinism.TelescopeReveal).</summary>
        public int TestTelescopeAtTick { get; private set; }
        /// <summary>Test only: at this tick every Command Center gets lethal damage, in ID order (a lost game; Settlements.TestLose).</summary>
        public int TestLoseAtTick { get; private set; }
        /// <summary>Test only: instance 2 holds back every Nth boundary's orders for one frame, as a PC whose input came late (0 = never).</summary>
        public int TestStallInstance2Every { get; private set; }
        /// <summary>Test only: the old frame order (orders before the start-frame queue), to show the desync it caused.</summary>
        public bool TestOldOrderPlacement { get; private set; }

        /// <summary>Test only: at this tick every player unit that can be a veteran becomes one (0 = never).</summary>
        public int TestVeteransAtTick { get; private set; }

        /// <summary>Test only: new-map size in cells (128..512; 0 = automatic).</summary>
        public int TestMapCells { get; private set; }

        /// <summary>Test only: at this tick every zombie joins a swarm (and how they spread over the settlements is logged).</summary>
        public int TestSwarmAtTick { get; private set; }

        /// <summary>Test only: at this tick settlement 2's units travel to settlement 1's start (versus: they fight).</summary>
        public int TestVersusClashAtTick { get; private set; }

        /// <summary>Test only: the equal-start top-up aims at this percentage of settlement 1's resources (default 100).</summary>
        public int TestStartResourcesPercent { get; private set; } = 100;

        /// <summary>Test only: distance in cells between the starts of new-map settlements (0 = automatic).</summary>
        public int TestStartDistance { get; private set; }

        /// <summary>Zombies update on all cores, with the same result on every PC (Determinism/ParallelZombies).</summary>
        public bool ParallelZombies { get; private set; } = true;

        /// <summary>Wave paths: searches towards a blocked target (a Command Center) share one distance field per tick (FlowFields).</summary>
        public bool FlowFields { get; private set; } = true;

        /// <summary>Frames are drawn while the level loads (off: Determinism.LoadDrawPause, the loading hang fix).</summary>
        public bool DrawDuringLoad { get; private set; }

        /// <summary>The logic tick runs while the frame is drawn (DeterministicClock.OverlapDrawing).</summary>
        public bool OverlapDrawing { get; private set; } = true;
        /// <summary>Frames draw on while a slow tick still runs (DeterministicClock.DecoupledDrawing).</summary>
        public bool DecoupledDrawing { get; private set; } = false;

        /// <summary>Moving units are drawn at a draw time between two ticks (DeterministicClock.SmoothDrawing).</summary>
        public bool SmoothDrawing { get; private set; } = true;

        /// <summary>Catch-up (extra ticks without drawing) only when this many ticks behind real time.</summary>
        public int CatchUpBehindTicks { get; private set; } = 3;
        public int CatchUpFrameBudgetMs { get; private set; } = 40;
        /// <summary>Least time between two drawing-only frames (DecoupledDrawing); 0 = as fast as possible.</summary>
        public int PendingFrameMs { get; private set; } = 25;

        /// <summary>Profiler: also time every update method of zombies (costly; research only).</summary>
        public bool ProfileZombieParts { get; private set; }

        /// <summary>Worker threads for ParallelZombies (0 = cores - 1, at most 15).</summary>
        public int ParallelWorkers { get; private set; }

        /// <summary>Test only: instance 2 uses this many workers (proves the result does not depend on it).</summary>
        public int TestParallelWorkersInstance2 { get; private set; }

        /// <summary>Test only: at this tick every settlement's units walk to settlement 1's start (0 = never).</summary>
        public int TestGatherAtTick { get; private set; }

        /// <summary>Test only: hue tolerance (percent of the colour wheel) for green building parts (0 = default 8).</summary>
        public int TestBuildingColorPercent { get; private set; }

        /// <summary>Test only: colour every player entity of a normal game as this settlement (0 = off).</summary>
        public int TestColorAllSettlement { get; private set; }

        /// <summary>Test only: at this tick player 1 sends 100 gold and 100 wood to settlement 2 (no market needed).</summary>
        public int TestGiftAtTick { get; private set; }

        /// <summary>Test only (They Hunger map): from this tick each player walks the start unit to the nearest free stronghold and founds the Command Center there.</summary>
        public int TestFoundHqAtTick { get; private set; }

        /// <summary>Test only (They Hunger map): from this tick WallRules.Test damages one of settlement 1's walls and destroys another (heal, no repair, blocked cells).</summary>
        public int TestWallRulesAtTick { get; private set; }

        /// <summary>Test (the play video): TestFoundHqAtTick skips this many strongholds, so the start unit walks farther (0 = the nearest).</summary>
        public int TestFoundHqSkip { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick the last settlement's start unit dies (before it founded).</summary>
        public int TestKillStartUnitAtTick { get; private set; }

        /// <summary>Test only (They Hunger map): write Maps\entrances.png (terrain, entrances, added rock) at the load.</summary>
        public bool TestMapImage { get; private set; }

        /// <summary>Test only: the settlement ring's width in percent of the unit's sprite frame (0 = default).</summary>
        public int TestRingPercent { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick a tent appears in a stronghold and a Venom zombie in the corridor behind its rock wall.</summary>
        public int TestVenomWallAtTick { get; private set; }

        /// <summary>Test only: zombie spit is not stopped by rock (the game's own rule), to compare with TestVenomWallAtTick.</summary>
        public bool TestNoWallSight { get; private set; }

        /// <summary>Test only: TestVenomWallAtTick picks a spot where the game's own sight check sees through the rock.</summary>
        public bool TestVenomGap { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick, log whether a farm can stand on bare ground and its food.</summary>
        public int TestFarmAtTick { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick, put a tent and a sawmill of settlement 2 (of 1 alone) down; its player levels them to 7 with orders, then it is upgraded (HouseLevels).</summary>
        public int TestHouseUpgradeAtTick { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick the game's end comes (as on the last day: everyone still standing has survived).</summary>
        public int TestGameEndAtTick { get; private set; }
        /// <summary>Test only: with TestWaveAtTick, report the wave zombies this many ticks long (default 1800).</summary>
        public int TestWaveTrackTicks { get; private set; }

        /// <summary>Test only (They Hunger map): at this tick, log whether settlement 1 may build far from its Command Center in its stronghold.</summary>
        public int TestStrongholdBuildAtTick { get; private set; }

        /// <summary>Test only: the Tab player overview is always shown (and logged).</summary>
        public bool TestPlayerOverview { get; private set; }

        /// <summary>Test only: at this tick player 2 selects settlement 1's Command Center (view only).</summary>
        public int TestViewAllyAtTick { get; private set; }

        /// <summary>Test only: at this tick the first wave that has not come yet comes now.</summary>
        public int TestWaveAtTick { get; private set; }

        /// <summary>Test only: TestWaveAtTick brings the last wave (the final swarm) instead of the first.</summary>
        public bool TestWaveLast { get; private set; }

        /// <summary>Test only: TestWaveAtTick brings this many waves at once (default 1): a late-game pile of zombies.</summary>
        public int TestWaveCount { get; private set; } = 1;

        /// <summary>Test only: TestWaveAtTick brings the first wave with a minimap skull that is not the final swarm.</summary>
        public bool TestWaveSkull { get; private set; }

        /// <summary>Test only: at this tick a unit of the last settlement takes the first gold item on the map.</summary>
        public int TestPickupAtTick { get; private set; }
        public bool TestOldInputContext { get; private set; }
        /// <summary>Test only: the placement cursor is evaluated with the simulation's settlement again (the 2026-12-05 host bug).</summary>
        public bool TestOldCursorContext { get; private set; }

        /// <summary>Replay to play from the main menu: a folder name under Mods\TABMultiplayer\replays (or a full path). Empty = none.</summary>
        public string PlayReplay { get; private set; } = "";
        /// <summary>Replay playback: up to this many ticks per drawn frame (1 = normal speed).</summary>
        public int FastForwardSpeed { get; private set; } = 1;
        /// <summary>Replay playback: compare the recorded state hashes and stop at the first difference (default on).</summary>
        public bool VerifyDeterminism { get; private set; } = true;

        /// <summary>Test only: at this tick instance 2 alone gets 1 gold more (a deliberate desync).</summary>
        public int TestDesyncAtTick { get; private set; }

        /// <summary>Test only: instance 2 gets 1 gold more at every multiple of this tick count (repeated desyncs, reload budget).</summary>
        public int TestDesyncEveryTicks { get; private set; }
        /// <summary>Test only: with TestDesyncAtTick, instance 2 also moves 200 zombies a little (a deep desync).</summary>
        public bool TestDesyncZombies { get; private set; }
        /// <summary>
        /// Test only: with TestDesyncAtTick, instance 2 turns this many zombies by 18 degrees instead of taking 1 gold more (the
        /// idle-zombie angle desync of new co-op maps, made on purpose: the live correction must fix it without a reload).
        /// </summary>
        public int TestDesyncAngles { get; private set; }
        /// <summary>
        /// Test only: instance 2 (a client) disturbs its state again after each of its first N live corrections (Net.LiveFix):
        /// 1 = the verification fails once and the retry must hold, 2 = the retry fails too and the full reload follows.
        /// </summary>
        public int TestLiveFixDisturb { get; private set; }
        /// <summary>Test only: at this tick the simulation schedules a won game 2 s later, as the end of the final swarm does (EndGameDeferral).</summary>
        public int TestWinAtTick { get; private set; }
        /// <summary>Test only: a replay folder whose recorded orders every window sends as its own player (Determinism.ReplayFeed).</summary>
        public string TestFeedReplay { get; private set; } = "";
        /// <summary>The host page's last Steam lobby choice: friends, public or off (remembered by the UI).</summary>
        public string SteamLobby { get; private set; } = "friends";
        /// <summary>Test only: at this tick every army unit gets experience for rank 1..5 in turn (Expert Veterancy).</summary>
        public int TestExperienceAtTick { get; private set; }
        /// <summary>Test only: with TestExperienceAtTick, every army unit gets this rank (0: ranks 1..5 in turn).</summary>
        public int TestExperienceRank { get; private set; }
        /// <summary>Diagnostics: log every gold change between these ticks (Determinism.GoldTrace).</summary>
        public long TestTraceGoldFrom { get; private set; }
        public long TestTraceGoldTo { get; private set; }
        /// <summary>Test switch (default on): compute the economy totals at the end of every logic tick.</summary>
        public bool TestStatsOnTick { get; private set; } = true;
        /// <summary>Diagnostics: log who draws seeded IDs while a level loads (SimRandom.LoadIdCallers).</summary>
        public bool TestTraceLoadIds { get; private set; }
        /// <summary>Test only: "Lucifer*2,Thanatos,Mutant,Titan@200" spawns these units next to player 1's Command Center at that tick (Settlements.TestSpawn).</summary>
        public string TestSpawnUnits { get; private set; } = "";
        /// <summary>Test only: "SoldierRegular,Ranger,Titan" selects one unit of each in turn and opens its rank tooltip (UI.RankTooltipTest).</summary>
        public string TestRankTooltip { get; private set; } = "";
        /// <summary>Test only (AutoSession host): Expert Veterancy on.</summary>
        public bool AutoSessionVeterancy { get; private set; }
        /// <summary>Test only (AutoSession host): They Hunger's rules, "finalDay,toughPerDay,wavePercent" (empty: the defaults).</summary>
        public string AutoSessionHunger { get; private set; } = "";

        /// <summary>Test only: at this tick the host types /resync (once per session).</summary>
        public int TestResyncAtTick { get; private set; }
        /// <summary>Test: physics on the tick thread next to drawing-only frames (DeterministicClock.PhysicsOnTickThread).</summary>
        public bool TestPhysicsOnTickThread { get; private set; }
        public bool TestPendingCull { get; private set; } = true;
        public int TestPhysicsIterations { get; private set; }
        public bool TestPhysicsSleep { get; private set; } = true;
        /// <summary>Measurement switch: zombies' StartUpdatePhysics on all cores (ParallelPhysics.StartUpdateAll).</summary>
        public bool TestParallelStartPhysics { get; private set; } = true;
        /// <summary>Research: physics steps at rest before a far zombie loses its body (0 = 30).</summary>
        public int TestSleepRestSteps { get; private set; }
        /// <summary>Far zombies have no physics body, also while walking (PhysicsSleep.NoBodyWhenFar). Part of the host option "Far zombies" since 2026-12-03 (user); the ini key is a measurement switch only and must be equal on every PC.</summary>
        public bool TestFarZombiesNoBody { get; private set; } = true;
        /// <summary>Measurement switch: far zombies without a body take their steps one by one on the logic thread (as before 2026-12-04). Same result either way.</summary>
        public bool TestBodilessSerial { get; private set; }
        /// <summary>Test: compare the cached component fields IsActive reads with GetComponent.</summary>
        public bool TestCheckCachedComponents { get; private set; }
        /// <summary>Test: half of the bot's orders are given as if Shift were held.</summary>
        public bool TestBotShift { get; private set; }
        /// <summary>Far quiet zombies think every N-th tick in performance mode (2 or 4; 4 since 2026-12-03, user). Measurement switch only, equal on every PC.</summary>
        public int TestFarZombieEvery { get; private set; } = 4;
        /// <summary>Measurement switch: the clock's position and sprite passes in one (DeterministicClock.ClockStepMerged).</summary>
        public bool TestMergedClockStep { get; private set; } = true;
        /// <summary>Test: skip CLife updates that would do nothing (Determinism.LifeUpdateFast; default on).</summary>
        public bool TestLifeUpdateFast { get; private set; } = true;
        /// <summary>Test: AutoRun gives up after this many seconds (default 300; long replay tests need hours).</summary>
        public int TestMaxRunSeconds { get; private set; } = 300;
        /// <summary>Test: the camera jumps to a teammate's ghost when it appears (screenshots of UI.PendingBuildGhosts).</summary>
        public bool TestCenterOnRemoteGhost { get; private set; }
        /// <summary>Test (screenshots, e.g. the Workshop picture): "x,y[,width[,dx,dy]]" or "starts[,width[,dx,dy]]": on every frame
        /// (with settlements), the camera centres on that cell or the middle of the settlement starts, showing <c>width</c>
        /// scene units across (the game's normal view is 30; more = zoomed out). View only.</summary>
        public string TestCameraAt { get; private set; } = "";
        /// <summary>Test (the play video): "follow[,width]" (the own start unit, then its Command Center) or
        /// "entrance[,width[,dx,dy]]" (the own stronghold's entrance): a camera that glides there on every drawn frame. View only.</summary>
        public string TestDemoCamera { get; private set; } = "";
        /// <summary>Test: Chase ignores control groups in a lockstep game (Determinism.ChaseGroupsFix; default on).</summary>
        public bool TestChaseGroupsFix { get; private set; } = true;
        /// <summary>Research: priority of the logic task's thread (0 normal, 1 above normal, 2 highest).</summary>
        public int TestLogicThreadPriority { get; private set; }
        /// <summary>Measurement switch: the logic task's entity pass looks at every entity on all cores first (FastEntityUpdate.PassList).</summary>
        public bool TestParallelEntityPass { get; private set; } = true;
        /// <summary>Our own build of the physics library (Determinism.OwnPhysics); false = the game's own.</summary>
        /// <summary>Test: our physics library's spatial hash cell size (0 = the original's trees) and table size.</summary>
        public float TestPhysicsHashDim { get; private set; }
        public int TestPhysicsHashCount { get; private set; } = 100003;
        public bool OwnPhysics { get; private set; } = false; // off until the in-game crash with optimised builds is solved (to-do)
        /// <summary>Far zombies (more than 32 cells from every colony) think every 4th tick, without a physics body. Always on (test switch TestFarZombiesOff).</summary>
        public bool PerfFarZombies { get; private set; }
        /// <summary>Host's choice (Options > Multiplayer): every PC records every tick's state (to analyse a desync). Costs speed.</summary>
        public bool DebugLogs { get; private set; }

        /// <summary>Test only: at this tick instance 2 loses its connection to the host and joins again 3 s later.</summary>
        public int TestRejoinAtTick { get; private set; }

        /// <summary>Diagnostics: log where each tick's time goes, every 300 ticks (Profiler).</summary>
        public bool Profile { get; private set; }

        /// <summary>Test only: mayor choices are voted at once (odd players the first candidate, even players the second).</summary>
        public bool TestMayorAutoVote { get; private set; }

        /// <summary>Test only: at this tick every settlement (or the colony) starts choosing a mayor (0 = never).</summary>
        public int TestMayorAtTick { get; private set; }

        /// <summary>Test only: infected population of a new map in percent of the lobby's choice (0 = 100%).</summary>
        public int TestZombieFactor { get; private set; }

        /// <summary>Test only: research done at the start for settlement 2 only, e.g. "TechFarms" (command type names, comma separated).</summary>
        public string TestResearchSettlement2 { get; private set; } = "";

        /// <summary>Test only: window 2 may select every settlement's units (as a cheating client); orders must still leave them out.</summary>
        public bool TestSelectAnyInstance2 { get; private set; }

        /// <summary>Test only (AutoSession host): settlement number per lobby slot, e.g. "1,2" or "1,1,2". Empty = own settlement each.</summary>
        public string AutoSessionSettlements { get; private set; } = "";

        /// <summary>Test only (AutoSession host): the game mode: one, coop or versus (empty: Settlements decides).</summary>
        public string AutoSessionMode { get; private set; } = "";

        /// <summary>
        /// Test only (AutoSession + AutoRun): play this many session games back to back in the same game processes. After
        /// each recording but the last, every window leaves with Exit (no save) (the ExitTest path) and AutoSession hosts or
        /// joins a new lobby (2026-12-05: the second game in a process stood still at tick 4-8).
        /// </summary>
        public int AutoSessionGames { get; private set; } = 1;

        /// <summary>Test only (AutoSessionGames): &gt; 0 the clients leave each game that many seconds after the host; &lt; 0 the host leaves later.</summary>
        public int AutoSessionGamesStagger { get; private set; }

        /// <summary>Test only (AutoSessionGames): per instance the host's games it plays, e.g. "1-2,1-1,2-2" (instance 3, a fresh
        /// process, joins the host's game 2: a PC in its 2nd game with a PC in its 1st). Empty: every instance plays 1-AutoSessionGames.</summary>
        public string AutoSessionInstanceGames { get; private set; } = "";

        /// <summary>The host's games this instance plays (AutoSessionInstanceGames, else 1 to AutoSessionGames).</summary>
        public void AutoSessionRange(out int first, out int last)
        {
            first = 1; last = AutoSessionGames;
            string[] parts = (AutoSessionInstanceGames ?? "").Split(',');
            if (Instance.Id < 1 || Instance.Id > parts.Length) return;
            string[] r = parts[Instance.Id - 1].Split('-');
            if (r.Length == 2 && int.TryParse(r[0].Trim(), out int f) && int.TryParse(r[1].Trim(), out int l) && f >= 1 && l >= f) { first = f; last = l; }
        }

        /// <summary>Test: the host's resource multiplier (1 = the game's own).</summary>
        public float AutoSessionResources { get; private set; } = 1f;
        public bool AutoSessionPerformance { get; private set; }

        /// <summary>
        /// The level load of a Steam session game: always deterministic, never paused by the recorder,
        /// no replay of recorded test input.
        /// </summary>
        /// <summary>
        /// The level load of a session game (lobby or Steam): always deterministic, never paused by the recorder, no camera
        /// test. A real game records everything (see below); an AutoSession test keeps its RecordTicks and ReplayInputs.
        /// </summary>
        public void ForSession(bool keepTestSettings, bool debugLogs = true)
        {
            DeterministicMode = true;
            PauseWhenDone = false;
            CameraWander = false;
            if (keepTestSettings) return;
            DeterministicMode = true;
            PauseWhenDone = false;
            // Debug logs (the host's option, user 2026-12-01): record the whole game (state hash every tick, entity dump every
            // 5 s, all orders), so any desync can be analysed afterwards. Off: no recording, the least load (lockstep still
            // compares state hashes and writes its desync files).
            RecordTicks = debugLogs ? Math.Max(RecordTicks, 216000) : 0; // 2 hours; the recording also ends when the level unloads
            DumpEvery = debugLogs ? (DumpEvery <= 0 || DumpEvery < 150 ? 150 : DumpEvery) : 0;
            ReplayInputs = "";
            TestLatencyMs = 0; // never in a real game
            TestLatencyUntilTick = 0;
            TestSlowFramesInstance2Ms = 0;
            TestStallInstance2Every = 0;
            TestOldOrderPlacement = false;
            TestBotEveryMs = 0;
            CameraWander = false;
        }

        /// <summary>Diagnostics: length in ticks of the trace and rng-state windows (default 60).</summary>
        public int ProbeTicks { get; private set; } = 60;

        /// <summary>Diagnostics: entity ID whose complete state is dumped each tick in the probe window. 0 = off.</summary>
        public ulong TraceEntity { get; private set; }

        /// <summary>Test: AutoRun moves the camera to a random cell every second (ModeSequence entry MPCAM).</summary>
        public bool CameraWander { get; private set; }

        /// <summary>Path of an inputs.csv to replay (milestone 4). Empty = no replay.</summary>
        public string ReplayInputs { get; private set; } = "";

        /// <summary>Which entry of ModeSequence this load used (1-based), 0 if none.</summary>
        public int SequenceStep { get; private set; }

        /// <summary>
        /// Takes the next ModeSequence entry, if any, and overrides DeterministicMode with it.
        /// Call once per level load.
        /// </summary>
        private string[] SequenceSteps => ModeSequence.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        private string SequenceSignature => string.Join(",", SequenceSteps).ToUpperInvariant();

        /// <summary>Steps already used, from ModeSequence.state ("&lt;sequence&gt;|&lt;steps done&gt;"). A changed sequence restarts.</summary>
        private int SequenceStepsDone(string modPath)
        {
            string statePath = Path.Combine(modPath, "ModeSequence" + Instance.FileSuffix + ".state");
            try
            {
                if (File.Exists(statePath))
                {
                    string[] parts = File.ReadAllText(statePath).Trim().Split('|');
                    if (parts.Length == 2 && parts[0] == SequenceSignature && int.TryParse(parts[1], out int done)) return done;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Could not read " + statePath, ex);
            }
            return 0;
        }

        public void AdvanceSequence(string modPath)
        {
            string[] steps = SequenceSteps;
            if (steps.Length == 0) return;

            string statePath = Path.Combine(modPath, "ModeSequence" + Instance.FileSuffix + ".state");
            string signature = SequenceSignature;
            try
            {
                int done = SequenceStepsDone(modPath);
                if (done >= steps.Length) return;

                string step = steps[done].Trim().ToUpperInvariant();
                DeterministicMode = step == "MP" || step == "MPCAM";
                CameraWander = step == "MPCAM"; // test: move the camera around during the run
                SequenceStep = done + 1;
                File.WriteAllText(statePath, signature + "|" + (done + 1));
            }
            catch (Exception ex)
            {
                Log.Error("Could not update " + statePath, ex);
            }
        }

        private const string DefaultFile =
@"# They Hunger settings. Re-read every time a level/savegame loads.

# false = normal singleplayer simulation, true = the game's built-in multiplayer/deterministic mode
DeterministicMode = false

# In deterministic mode: seed the simulation's random numbers and new entity IDs with a fixed seed
SeedRandom = true

# Determinism test: record a state checksum for N logic ticks after load (30 ticks = 1 second). 0 = off.
# Multiplayer sessions always record, whatever this says.
RecordTicks = 0

# Full per-entity dump every N ticks, used to see what diverged. 0 = never
DumpEvery = 30

# Pause the game when the recording is finished
PauseWhenDone = true

# Optional: each level load takes the next mode from this list, e.g. SP,SP,MP,MP.
# Progress is kept in ModeSequence.state (delete it to start over). Empty = use DeterministicMode.
ModeSequence =

# Optional: savegame name (no extension) restored from Mods\TheyHunger\pinned-saves on every
# game start, because the game saves automatically on exit. Restart the game between test runs.
RestoreSaveOnStart =

";

        /// <summary>The default ini written by mod 0.1.0 and earlier: every solo game recorded a minute and then paused.
        /// An ini that still matches it exactly is replaced once by DefaultFile (MigrateLegacyDefault).</summary>
        private const string LegacyDefaultFile =
@"# They Hunger settings. Re-read every time a level/savegame loads.

# false = normal singleplayer simulation, true = the game's built-in multiplayer/deterministic mode
DeterministicMode = false

# In deterministic mode: seed the simulation's random numbers and new entity IDs with a fixed seed
SeedRandom = true

# Determinism test: record a state checksum for N logic ticks after load (30 ticks = 1 second). 0 = off
RecordTicks = 1800

# Full per-entity dump every N ticks, used to see what diverged. 0 = never
DumpEvery = 30

# Pause the game when the recording is finished
PauseWhenDone = true

# Optional: each level load takes the next mode from this list, e.g. SP,SP,MP,MP.
# Progress is kept in ModeSequence.state (delete it to start over). Empty = use DeterministicMode.
ModeSequence =

# Optional: savegame name (no extension) restored from Mods\TheyHunger\pinned-saves on every
# game start, because the game saves automatically on exit. Restart the game between test runs.
RestoreSaveOnStart =

";

        /// <summary>
        /// Write one setting into the ini (the Multiplayer tab of the game's Options): replaces the line "Key = ..." or adds it at
        /// the end. Other lines and comments stay as they are.
        /// </summary>
        public static void SetValue(string modPath, string key, string value)
        {
            string path = Path.Combine(modPath, FileName);
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
            int at = lines.FindIndex(l => l.Contains("=") && !l.TrimStart().StartsWith(";") && !l.TrimStart().StartsWith("#")
                                          && string.Equals(l.Substring(0, l.IndexOf('=')).Trim(), key, StringComparison.OrdinalIgnoreCase));
            string line = key + " = " + value;
            if (at >= 0) lines[at] = line; else lines.Add(line);
            File.WriteAllLines(path, lines);
            Log.Info("Config: " + line + " (from the Options window)");
        }

        public static Config Load(string modPath)
        {
            var config = new Config();
            string path = Path.Combine(modPath, FileName);
            try
            {
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, DefaultFile);
                }
                else
                {
                    MigrateLegacyDefault(path);
                }
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                config.DeterministicMode = GetBool(values, "DeterministicMode", config.DeterministicMode);
                config.RecordTicks = GetInt(values, "RecordTicks", config.RecordTicks);
                config.DumpEvery = GetInt(values, "DumpEvery", config.DumpEvery);
                config.PauseWhenDone = GetBool(values, "PauseWhenDone", config.PauseWhenDone);
                config.SeedRandom = GetBool(values, "SeedRandom", config.SeedRandom);
                config.OwnClock = GetBool(values, "OwnClock", config.OwnClock);
                if (values.TryGetValue("ModeSequence", out var seq)) config.ModeSequence = seq;
                if (values.TryGetValue("RestoreSaveOnStart", out var save)) config.RestoreSaveOnStart = save;
                if (values.TryGetValue("AutoRun", out var auto)) config.AutoRun = auto;
                config.AutoRunPlay = GetBool(values, "AutoRunPlay", false);
                config.TestKeepLocalSelection = GetBool(values, "TestKeepLocalSelection", false);
                config.TestCameraFollowSelection = GetBool(values, "TestCameraFollowSelection", false);
                if (values.TryGetValue("WatchEntities", out var watch)) config.WatchEntities = watch;
                config.RecordHiddenState = GetBool(values, "RecordHiddenState", false);
                config.SaveTypeFilter = GetBool(values, "SaveTypeFilter", true);
                config.TestRenderNoDisplayPosition = GetBool(values, "TestRenderNoDisplayPosition", false);
                if (values.TryGetValue("TestGrassQualityInstance2", out var tg)) config.TestGrassQualityInstance2 = tg.Trim();
                config.EnforceGrassQuality = GetBool(values, "EnforceGrassQuality", true);
                config.TestDifferentSettingsInstance2 = GetBool(values, "TestDifferentSettingsInstance2", false);
                config.TestStackGuardWide = GetBool(values, "TestStackGuardWide", false);
                config.TestSaveFolder = GetBool(values, "TestSaveFolder", false);
                config.TestBackground = GetBool(values, "TestBackground", false);
                if (values.TryGetValue("TestWindowSize", out var tws) && tws.Trim().Length > 0) config.TestWindowSize = tws.Trim();
                if (values.TryGetValue("TestDocumentsFolder", out var tdf)) config.TestDocumentsFolder = tdf.Trim();
                if (values.TryGetValue("ReplayInputs", out var replay)) config.ReplayInputs = replay;
                config.ProbeFromTick = GetInt(values, "ProbeFromTick", 0);
                config.ProbeTicks = GetInt(values, "ProbeTicks", 60);
                if (values.TryGetValue("NetMode", out var nm)) config.NetMode = nm.Trim().ToLowerInvariant();
                if (values.TryGetValue("NetAddress", out var na) && na.Trim().Length > 0) config.NetAddress = na.Trim();
                config.NetPort = GetInt(values, "NetPort", 27750);
                config.AutoUpdate = GetBool(values, "AutoUpdate", true);
                config.GameZips = GetBool(values, "GameZips", true);
                config.TestGameZips = GetBool(values, "TestGameZips", false);
                if (values.TryGetValue("GameZipFolder", out var zipFolder)) config.GameZipFolder = zipFolder.Trim();
                if (values.TryGetValue("LiveLogFolder", out var liveLogFolder)) config.LiveLogFolder = liveLogFolder.Trim();
                config.NetPlayers = Math.Max(1, Math.Min(Net.Lockstep.MaxPlayers, GetInt(values, "NetPlayers", 2)));
                if (values.TryGetValue("AutoSession", out var autoSession) && autoSession.Trim().ToLowerInvariant() != "off") config.AutoSession = autoSession.Trim();
                config.AutoSessionPlayers = Math.Max(1, Math.Min(Net.Lockstep.MaxPlayers, GetInt(values, "AutoSessionPlayers", 2)));
                config.AutoSessionSave = values.TryGetValue("AutoSessionSave", out var ass) && ass.Trim().Length > 0 ? ass.Trim() : config.RestoreSaveOnStart;
                if (values.TryGetValue("AutoSessionAddress", out var asa) && asa.Trim().Length > 0) config.AutoSessionAddress = asa.Trim();
                config.AutoSessionPort = GetInt(values, "AutoSessionPort", 27750);
                config.InputDelay = GetInt(values, "InputDelay", 4);
                config.TestLatencyMs = GetInt(values, "TestLatencyMs", 0);
                config.TestLatencyUntilTick = GetInt(values, "TestLatencyUntilTick", 0);
                config.AdaptiveDelay = GetBool(values, "AdaptiveDelay", true);
                config.LiveDesyncFix = GetBool(values, "LiveDesyncFix", true);
                config.CatchUp = GetBool(values, "CatchUp", true);
                config.TestSlowFramesInstance2Ms = GetInt(values, "TestSlowFramesInstance2Ms", 0);
                config.TestBotEveryMs = GetInt(values, "TestBotEveryMs", 0);
                config.Settlements = GetBool(values, "Settlements", false);
                if (values.TryGetValue("AutoSessionMode", out var asm)) config.AutoSessionMode = asm.Trim();
                config.AutoSessionGames = Math.Max(1, Math.Min(10, GetInt(values, "AutoSessionGames", 1)));
                config.AutoSessionGamesStagger = Math.Max(-120, Math.Min(120, GetInt(values, "AutoSessionGamesStagger", 0)));
                if (values.TryGetValue("AutoSessionInstanceGames", out var asig)) config.AutoSessionInstanceGames = asig.Trim();
                config.AutoSessionPerformance = GetBool(values, "AutoSessionPerformance", false);
                if (values.TryGetValue("AutoSessionResources", out var asr) && float.TryParse(asr.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float asrv)) config.AutoSessionResources = asrv;
                config.TestSelectAnyInstance2 = GetBool(values, "TestSelectAnyInstance2", false);
                config.TestRich = GetBool(values, "TestRich", false);
                config.TestDestroySettlement2AtTick = GetInt(values, "TestDestroySettlement2AtTick", 0);
                config.TestTelescopeAtTick = GetInt(values, "TestTelescopeAtTick", 0);
                config.TestLoseAtTick = GetInt(values, "TestLoseAtTick", 0);
                config.TestStallInstance2Every = GetInt(values, "TestStallInstance2Every", 0);
                config.TestOldOrderPlacement = GetBool(values, "TestOldOrderPlacement", false);
                config.TestVeteransAtTick = GetInt(values, "TestVeteransAtTick", 0);
                config.TestMapCells = GetInt(values, "TestMapCells", 0);
                config.TestSwarmAtTick = GetInt(values, "TestSwarmAtTick", 0);
                config.TestVersusClashAtTick = GetInt(values, "TestVersusClashAtTick", 0);
                config.TestStartResourcesPercent = GetInt(values, "TestStartResourcesPercent", 100);
                config.TestStartDistance = GetInt(values, "TestStartDistance", 0);
                config.ParallelZombies = GetBool(values, "ParallelZombies", true);
                config.FlowFields = GetBool(values, "FlowFields", true);
                config.OverlapDrawing = GetBool(values, "OverlapDrawing", true);
                config.DrawDuringLoad = GetBool(values, "DrawDuringLoad", false);
                // Test only (user, 2026-12-02: removed from the options, it bought frames at the cost of ticks). The old key
                // "DecoupledDrawing" is ignored on purpose, so a player who had it on is back to drawing tied to the tick.
                config.DecoupledDrawing = GetBool(values, "TestDecoupledDrawing", false);
                config.SmoothDrawing = GetBool(values, "SmoothDrawing", true);
                config.CatchUpBehindTicks = Math.Max(1, GetInt(values, "CatchUpBehindTicks", 3));
                config.CatchUpFrameBudgetMs = Math.Max(0, GetInt(values, "CatchUpFrameBudgetMs", 40));
                config.PendingFrameMs = Math.Max(0, GetInt(values, "PendingFrameMs", 25));
                config.ProfileZombieParts = GetBool(values, "ProfileZombieParts", false);
                config.ParallelWorkers = GetInt(values, "ParallelWorkers", 0);
                config.TestParallelWorkersInstance2 = GetInt(values, "TestParallelWorkersInstance2", 0);
                config.TestGatherAtTick = GetInt(values, "TestGatherAtTick", 0);
                config.TestBuildingColorPercent = GetInt(values, "TestBuildingColorPercent", 0);
                config.TestColorAllSettlement = GetInt(values, "TestColorAllSettlement", 0);
                config.TestGiftAtTick = GetInt(values, "TestGiftAtTick", 0);
                config.TestFoundHqAtTick = GetInt(values, "TestFoundHqAtTick", 0);
                config.TestFoundHqSkip = Math.Max(0, GetInt(values, "TestFoundHqSkip", 0));
                config.TestWallRulesAtTick = GetInt(values, "TestWallRulesAtTick", 0);
                config.TestKillStartUnitAtTick = GetInt(values, "TestKillStartUnitAtTick", 0);
                config.TestMapImage = GetBool(values, "TestMapImage", false);
                config.TestRingPercent = GetInt(values, "TestRingPercent", 0);
                config.TestVenomWallAtTick = GetInt(values, "TestVenomWallAtTick", 0);
                config.TestNoWallSight = GetBool(values, "TestNoWallSight", false);
                config.TestVenomGap = GetBool(values, "TestVenomGap", false);
                config.TestFarmAtTick = GetInt(values, "TestFarmAtTick", 0);
                config.TestHouseUpgradeAtTick = GetInt(values, "TestHouseUpgradeAtTick", 0);
                config.TestGameEndAtTick = GetInt(values, "TestGameEndAtTick", 0);
                config.TestWaveTrackTicks = GetInt(values, "TestWaveTrackTicks", 0);
                config.TestStrongholdBuildAtTick = GetInt(values, "TestStrongholdBuildAtTick", 0);
                config.TestPlayerOverview = GetBool(values, "TestPlayerOverview", false);
                config.TestViewAllyAtTick = GetInt(values, "TestViewAllyAtTick", 0);
                config.TestWaveAtTick = GetInt(values, "TestWaveAtTick", 0);
                config.TestWaveLast = GetBool(values, "TestWaveLast", false);
                config.TestWaveCount = GetInt(values, "TestWaveCount", 1);
                config.TestWaveSkull = GetBool(values, "TestWaveSkull", false);
                config.TestPickupAtTick = GetInt(values, "TestPickupAtTick", 0);
                config.TestOldInputContext = GetBool(values, "TestOldInputContext", false);
                config.TestOldCursorContext = GetBool(values, "TestOldCursorContext", false);
                if (values.TryGetValue("PlayReplay", out var playReplay)) config.PlayReplay = playReplay.Trim();
                config.FastForwardSpeed = Math.Max(1, Math.Min(50, GetInt(values, "FastForwardSpeed", 1)));
                config.VerifyDeterminism = GetBool(values, "VerifyDeterminism", true);
                config.TestDesyncAtTick = GetInt(values, "TestDesyncAtTick", 0);
                config.TestDesyncEveryTicks = GetInt(values, "TestDesyncEveryTicks", 0);
                config.TestDesyncZombies = GetBool(values, "TestDesyncZombies", false);
                config.TestDesyncAngles = GetInt(values, "TestDesyncAngles", 0);
                config.TestLiveFixDisturb = GetInt(values, "TestLiveFixDisturb", 0);
                config.TestWinAtTick = GetInt(values, "TestWinAtTick", 0);
                if (values.TryGetValue("TestFeedReplay", out var feed)) config.TestFeedReplay = feed.Trim();
                if (values.TryGetValue("SteamLobby", out var sl)) config.SteamLobby = sl.Trim().ToLowerInvariant();
                config.TestExperienceAtTick = GetInt(values, "TestExperienceAtTick", 0);
                config.TestExperienceRank = GetInt(values, "TestExperienceRank", 0);
                config.TestTraceGoldFrom = GetInt(values, "TestTraceGoldFrom", 0);
                config.TestTraceGoldTo = GetInt(values, "TestTraceGoldTo", 0);
                config.TestStatsOnTick = GetBool(values, "TestStatsOnTick", true);
                config.TestTraceLoadIds = GetBool(values, "TestTraceLoadIds", false);
                if (values.TryGetValue("TestSpawnUnits", out var spawn)) config.TestSpawnUnits = spawn.Trim();
                if (values.TryGetValue("TestRankTooltip", out var rankTip)) config.TestRankTooltip = rankTip.Trim();
                config.AutoSessionVeterancy = GetBool(values, "AutoSessionVeterancy", false);
                if (values.TryGetValue("AutoSessionHunger", out var hunger)) config.AutoSessionHunger = hunger.Trim();
                config.TestResyncAtTick = GetInt(values, "TestResyncAtTick", 0);
                config.TestPhysicsOnTickThread = GetBool(values, "TestPhysicsOnTickThread", false);
                config.TestPendingCull = GetBool(values, "TestPendingCull", true);
                config.TestPhysicsIterations = GetInt(values, "TestPhysicsIterations", 0);
                config.TestPhysicsSleep = GetBool(values, "TestPhysicsSleep", true);
                config.TestParallelStartPhysics = GetBool(values, "TestParallelStartPhysics", true);
                config.TestSleepRestSteps = GetInt(values, "TestSleepRestSteps", 0);
                config.TestFarZombiesNoBody = GetBool(values, "TestFarZombiesNoBody", true);
                config.TestBodilessSerial = GetBool(values, "TestBodilessSerial", false);
                config.TestCheckCachedComponents = GetBool(values, "TestCheckCachedComponents", false);
                config.TestBotShift = GetBool(values, "TestBotShift", false);
                config.TestFarZombieEvery = GetInt(values, "TestFarZombieEvery", 4);
                config.TestMergedClockStep = GetBool(values, "TestMergedClockStep", true);
                config.TestLifeUpdateFast = GetBool(values, "TestLifeUpdateFast", true);
                config.TestMaxRunSeconds = GetInt(values, "TestMaxRunSeconds", 300);
                config.TestCenterOnRemoteGhost = GetBool(values, "TestCenterOnRemoteGhost", false);
                if (values.TryGetValue("TestCameraAt", out var camAt)) config.TestCameraAt = camAt.Trim();
                if (values.TryGetValue("TestDemoCamera", out var demoCam)) config.TestDemoCamera = demoCam.Trim();
                config.TestChaseGroupsFix = GetBool(values, "TestChaseGroupsFix", true);
                config.TestLogicThreadPriority = GetInt(values, "TestLogicThreadPriority", 0);
                config.TestParallelEntityPass = GetBool(values, "TestParallelEntityPass", true);
                config.OwnPhysics = GetBool(values, "OwnPhysics", false);
                if (values.TryGetValue("TestPhysicsHashDim", out var hd) && float.TryParse(hd, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float hdv)) config.TestPhysicsHashDim = hdv;
                config.TestPhysicsHashCount = GetInt(values, "TestPhysicsHashCount", 100003);
                // Always on since 2026-12-03 (user: "trust the optimisations, pick the best as default"); an old ini PerfFarZombies is ignored.
                config.PerfFarZombies = !GetBool(values, "TestFarZombiesOff", false);
                config.DebugLogs = GetBool(values, "DebugLogs", false);
                config.TestRejoinAtTick = GetInt(values, "TestRejoinAtTick", 0);
                config.Profile = GetBool(values, "Profile", false);
                config.TestMayorAutoVote = GetBool(values, "TestMayorAutoVote", false);
                config.TestMayorAtTick = GetInt(values, "TestMayorAtTick", 0);
                config.TestZombieFactor = GetInt(values, "TestZombieFactor", 0);
                if (values.TryGetValue("TestResearchSettlement2", out var trs)) config.TestResearchSettlement2 = trs.Trim();
                if (values.TryGetValue("AutoSessionSettlements", out var ast)) config.AutoSessionSettlements = ast.Trim();
                if (values.TryGetValue("TraceEntity", out var te) && ulong.TryParse(te, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong teId))
                    config.TraceEntity = teId;
                config.HasSequenceStepsLeft = config.SequenceStepsDone(modPath) < config.SequenceSteps.Length;
            }
            catch (Exception ex)
            {
                Log.Error("Could not read " + path + ", using defaults", ex);
            }
            return config;
        }

        /// <summary>
        /// Replaces an untouched old default ini (LegacyDefaultFile) by the current default. An ini that the player or a
        /// test script edited never matches, so it is left alone; after the migration it no longer matches either.
        /// </summary>
        private static void MigrateLegacyDefault(string path)
        {
            try
            {
                if (NormalizeIni(File.ReadAllText(path)) != NormalizeIni(LegacyDefaultFile)) return;
                File.WriteAllText(path, DefaultFile);
                Log.Info("Replaced the old default " + FileName + " (RecordTicks = 1800, paused solo games) by the new default (RecordTicks = 0)");
            }
            catch (Exception ex)
            {
                Log.Error("Could not migrate " + path, ex);
            }
        }

        private static string NormalizeIni(string text) => text.Replace("\r", "").Trim();

        public override string ToString() =>
            $"DeterministicMode={DeterministicMode}, SeedRandom={SeedRandom}, OwnClock={OwnClock}, RecordTicks={RecordTicks}, DumpEvery={DumpEvery}, PauseWhenDone={PauseWhenDone}"
            + (SequenceStep > 0 ? $", ModeSequence={ModeSequence} (step {SequenceStep})" : "");

        private static bool GetBool(Dictionary<string, string> v, string key, bool fallback) =>
            v.TryGetValue(key, out var s) && bool.TryParse(s, out var b) ? b : fallback;

        private static int GetInt(Dictionary<string, string> v, string key, int fallback) =>
            v.TryGetValue(key, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : fallback;
    }
}
