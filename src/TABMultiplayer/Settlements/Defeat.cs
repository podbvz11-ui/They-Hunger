using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Phase C step 6: a settlement whose Command Center is destroyed or infected has fallen, but the game goes on while
    /// another settlement still has one. The game ends a level through ZXSystem_GameLevel.EndGame(won: false), queued at
    /// the next frame start by the Command Center's death (CLife) or infection (CInfected): the same moment on every PC.
    /// There we look which settlements still have a standing Command Center. A fallen settlement's players watch from
    /// then on: they can no longer select or order anything. When no settlement is left, the game is lost as usual.
    /// </summary>
    internal static class Defeat
    {
        private static readonly HashSet<int> Fallen = new HashSet<int>();

        private static bool _versusOver;
        private static bool _testWon;
        private static bool _testDesynced, _testResynced, _testRejoined; // once per process: the reloaded game starts at an earlier tick

        public static void Reset() { Fallen.Clear(); _versusOver = false; }

        public static bool HasFallen(int settlement) => settlement > 0 && Fallen.Contains(settlement);

        /// <summary>Settlements with a standing (alive, not infected) Command Center.</summary>
        private static HashSet<int> Standing()
        {
            var result = new HashSet<int>();
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)))
            {
                if (e == null || e.Disposed || !(e is Building b) || b.Infected) continue;
                CLife life = e.GetComponent<CLife>();
                if (life == null || !life.IsAlive) continue;
                int s = Settlements.OwnerOf(e);
                if (s > 0) result.Add(s);
            }
            return result;
        }

        private static string Members(int settlement)
        {
            var names = new List<string>();
            foreach (Net.Session.Slot slot in Net.Session.Slots)
                if (slot.Taken && Settlements.SettlementOfPlayer(slot.Player) == settlement) names.Add(slot.Name);
            return names.Count == 0 ? "" : " (" + string.Join(", ", names) + ")";
        }

        public static IEnumerable<int> FallenList => Fallen.OrderBy(s => s);

        public static void MarkFallen(int settlement) => Fallen.Add(settlement);

        /// <summary>Test (TestDestroySettlement2AtTick): destroy settlement 2's Command Center at that tick (logic thread, every PC).</summary>
        public static void OnTickEnd(long tick)
        {
            if (Settlements.Active && tick == 300) OwnCounts.LogCheck();
            ResourceBoost.OnTickEnd(tick);
            TestLose.OnTickEnd(tick);
            if (Settlements.Active && tick == 2) LogArmies();
            int pickAt = Determinism.DeterminismTest.CurrentConfig?.TestPickupAtTick ?? 0;
            if (Settlements.Active && pickAt > 0 && tick == pickAt) TestPickup();
            int desyncEvery = Determinism.DeterminismTest.CurrentConfig?.TestDesyncEveryTicks ?? 0;
            if (desyncEvery > 0 && tick > 0 && tick % desyncEvery == 0 && Instance.Id == 2)
            {
                // Repeated desyncs (the automatic reload budget, 3 per 10 minutes per session): every reload resumes at the
                // saved tick, so the next multiple of N desyncs again.
                ZXLevelState.get_Current().Gold += 1;
                Log.Info("Test: instance 2 makes a deliberate desync at tick " + tick + " (1 gold more, TestDesyncEveryTicks)");
            }
            int desyncAt = Determinism.DeterminismTest.CurrentConfig?.TestDesyncAtTick ?? 0;
            if (desyncAt > 0 && tick == desyncAt && Instance.Id == 2 && !_testDesynced)
            {
                _testDesynced = true;
                int angles = Determinism.DeterminismTest.CurrentConfig?.TestDesyncAngles ?? 0;
                if (angles > 0)
                {
                    // The idle-zombie angle desync of new co-op maps, on purpose (live correction test): the same zombies
                    // (ID order), the same turn, on instance 2 only. Its look-around target angle turns too, so it stays.
                    int turned = 0;
                    foreach (var z in DXGame.Current.Entities.OfType<ZX.Entities.Zombie>().Where(z => !z.Disposed).OrderBy(z => z.ID).Take(angles))
                    {
                        z.Angle = (z.Angle + 18f) % 360f;
                        ZX.Components.CMovable m = z.get_CMovable();
                        if (m != null) m._TargetAngle = (m._TargetAngle + 18f) % 360f;
                        turned++;
                    }
                    Log.Info("Test: instance 2 makes a deliberate desync at tick " + tick + " (" + turned + " zombies turned 18 degrees)");
                }
                else
                {
                    ZXLevelState.get_Current().Gold += 1;
                    Log.Info("Test: instance 2 makes a deliberate desync at tick " + tick + " (1 gold more)");
                }
                if (Determinism.DeterminismTest.CurrentConfig?.TestDesyncZombies == true)
                {
                    // A desync that reaches the simulation's depths (physics, paths, caches), not only a saved number: does an
                    // automatic reload really make both PCs equal again? (user, 2026-12-03: desyncs came back right after a reload)
                    int moved = 0;
                    foreach (var z in DXGame.Current.Entities.OfType<ZX.Entities.Zombie>().Where(z => !z.Disposed).OrderBy(z => z.ID).Take(200))
                    {
                        z.Position = new System.Drawing.PointF(z.Position.X + 0.35f, z.Position.Y);
                        moved++;
                    }
                    Log.Info("Test: instance 2 also moved " + moved + " zombies a little");
                }
            }
            int winAt = Determinism.DeterminismTest.CurrentConfig?.TestWinAtTick ?? 0;
            if (winAt > 0 && tick == winAt && !_testWon)
            {
                _testWon = true;
                Log.Info("Test: the simulation schedules a won game at tick " + tick + " (as the final swarm's end does)");
                DXHelper_Task.ExecuteWithDelay(2000, () => ZXSystem_GameLevel.get_Current().EndGame(won: true));
            }
            TestSpawn.OnTickEnd(tick);
            Founding.OnTickEnd(tick);
            int xpAt = Determinism.DeterminismTest.CurrentConfig?.TestExperienceAtTick ?? 0;
            if (xpAt > 0 && tick == xpAt)
            {
                // Expert Veterancy test: army units get experience for rank 1..5 in turn (ID order: the same on every PC).
                int[] factor = { 1, 4, 10, 25, 60 };
                int n = 0;
                foreach (var u in DXGame.Current.Entities.OfType<ZX.Entities.HumanArmyUnit>().Where(u => !u.Disposed).OrderBy(u => u.ID))
                {
                    int v = u.get_Params()?.ExperienceNeededToVeteran ?? 0;
                    int fixedRank = Determinism.DeterminismTest.CurrentConfig?.TestExperienceRank ?? 0;
                    // Big units (no threshold of their own) use the Soldier's 80 (user, 2026-12-04).
                    u.AddExperience((v > 0 ? v : 80) * factor[fixedRank > 0 ? Math.Min(fixedRank, 5) - 1 : n % factor.Length] - u.Experience);
                    n++;
                }
                Log.Info("Test: " + n + " army unit(s) got experience for ranks 1-5 at tick " + tick);
            }
            int resyncAt = Determinism.DeterminismTest.CurrentConfig?.TestResyncAtTick ?? 0;
            if (resyncAt > 0 && tick == resyncAt && Net.Lockstep.IsHost && !_testResynced)
            {
                _testResynced = true;
                Log.Info("Test: the host types /resync at tick " + tick);
                Net.Session.Post(() => Net.Session.Chat("/resync"));
            }
            int rejoinAt = Determinism.DeterminismTest.CurrentConfig?.TestRejoinAtTick ?? 0;
            if (rejoinAt > 0 && tick == rejoinAt && Instance.Id == 2 && !_testRejoined)
            {
                _testRejoined = true;
                Net.Session.Post(Net.Session.TestDropLink);
            }
            int waveAt = Determinism.DeterminismTest.CurrentConfig?.TestWaveAtTick ?? 0;
            if (waveAt > 0 && tick == waveAt) TestWaveNow();
            int gatherAt = Determinism.DeterminismTest.CurrentConfig?.TestGatherAtTick ?? 0;
            if (Settlements.Active && gatherAt > 0 && tick == gatherAt && Settlements.StartCells.Count > 0)
            {
                // Test (TestGatherAtTick): every settlement's units walk to settlement 1's start, side by side (colour shots).
                var travel = ZXCommand.Get<ZX.Commands.Travel>();
                Point to = Settlements.StartCells[0];
                foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Unit)).OrderBy(x => x.ID).ToList())
                {
                    if (!(e is Unit u) || u.Disposed) continue;
                    int s = Settlements.OwnerOf(u);
                    if (s > 0) travel?.Execute(u, new ZXCommandTarget(new PointF(to.X + 2f + s * 3f, to.Y + 6f)));
                }
                Log.Info("Settlements: test gathers every settlement's units at settlement 1 at tick " + tick);
            }
            int clashAt = Determinism.DeterminismTest.CurrentConfig?.TestVersusClashAtTick ?? 0;
            if (Settlements.Active && clashAt > 0 && tick == clashAt && Settlements.StartCells.Count > 0)
            {
                // Test (TestVersusClashAtTick): settlement 2's units travel to settlement 1's start (versus: they fight).
                var travel = ZXCommand.Get<ZX.Commands.Travel>();
                Point to = Settlements.StartCells[0];
                int n = 0;
                foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Unit)).OrderBy(x => x.ID).ToList())
                {
                    if (!(e is Unit u) || u.Disposed || Settlements.OwnerOf(u) != 2) continue;
                    travel?.Execute(u, new ZXCommandTarget(new PointF(to.X + 3.5f, to.Y + 3.5f)));
                    n++;
                }
                Log.Info("Settlements: test sends " + n + " unit(s) of settlement 2 to settlement 1 at tick " + tick);
            }
            if (Settlements.Active && clashAt > 0 && tick % 300 == 0 && tick > clashAt)
            {
                var alive = new int[Settlements.Count + 1];
                foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Unit)))
                    if (e is Unit u && !u.Disposed && u.get_CLife()?.IsAlive == true) alive[Settlements.OwnerOf(u)]++;
                Log.Info("Settlements: units alive at tick " + tick + ": " + string.Join(" ", Enumerable.Range(1, Settlements.Count).Select(s => "s" + s + "=" + alive[s])));
            }
            int swarmAt = Determinism.DeterminismTest.CurrentConfig?.TestSwarmAtTick ?? 0;
            if (Settlements.Active && swarmAt > 0 && (tick == swarmAt || tick == swarmAt + 600 || tick == swarmAt + 1200))
            {
                // Test (TestSwarmAtTick): every zombie becomes part of a swarm; how they spread, and later where they are.
                var targets = new int[Settlements.Count + 1];
                var near = new int[Settlements.Count + 1];
                int n = 0;
                foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Zombie)).OrderBy(x => x.ID).ToList())
                {
                    if (!(e is Zombie z) || z.Disposed) continue;
                    if (tick == swarmAt) z.AttackCommandCenter = true;
                    n++;
                    CommandCenter cc = SwarmTargets.TargetFor(z);
                    if (cc != null) targets[Settlements.OwnerOf(cc)]++;
                    for (int s = 1; s <= Settlements.Count; s++)
                        if (s <= Settlements.StartCells.Count && Math.Abs(z.CellX - Settlements.StartCells[s - 1].X) + Math.Abs(z.CellY - Settlements.StartCells[s - 1].Y) <= 40) near[s]++;
                }
                Log.Info("Swarm test at tick " + tick + ": " + n + " zombies; targets " + string.Join(" ", Enumerable.Range(1, Settlements.Count).Select(s => "s" + s + "=" + targets[s]))
                         + "; within 40 cells " + string.Join(" ", Enumerable.Range(1, Settlements.Count).Select(s => "s" + s + "=" + near[s])));
            }
            int veteransAt = Determinism.DeterminismTest.CurrentConfig?.TestVeteransAtTick ?? 0;
            if (Settlements.Active && veteransAt > 0 && tick == veteransAt)
            {
                // Test (TestVeteransAtTick): every player unit that can be a veteran becomes one (chevrons on screen).
                int n = 0;
                foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Human)).OrderBy(x => x.ID).ToList())
                    if (e is Human h && !h.Disposed && h._Team == ZXTeamType.Player && h.CanBeVeteran && !h.IsVeteran) { h.IsVeteran = true; n++; }
                Log.Info("Settlements: test made " + n + " veteran(s) at tick " + tick);
            }
            int at = Determinism.DeterminismTest.CurrentConfig?.TestDestroySettlement2AtTick ?? 0;
            if (!Settlements.Active || at <= 0 || tick != at) return;
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)).ToList())
            {
                if (e == null || e.Disposed || Settlements.OwnerOf(e) != 2) continue;
                Log.Info("Settlements: test destroys settlement 2's Command Center #" + e.ID + " at tick " + tick);
                e.GetComponent<CLife>()?.AddDamage(10000000, false, default(ZXDamageType));
            }
        }

        /// <summary>Test (TestPickupAtTick): a unit of the last settlement takes the first gold item on the map; who gets the gold?</summary>
        private static void TestPickup()
        {
            DXEntity item = DXGame.Current.EntitiesOfType(typeof(PickableGold)).OrderBy(e => e.ID).FirstOrDefault(e => !e.Disposed);
            Human unit = DXGame.Current.EntitiesOfType(typeof(Human)).OrderBy(e => e.ID).OfType<Human>().FirstOrDefault(h => Settlements.OwnerOf(h) == Settlements.Count);
            if (item == null || unit == null) { Log.Info("Test pickup: no gold item or unit"); return; }
            string Gold()
            {
                int before = Economy.Loaded;
                var parts = new List<string>();
                try { for (int s = 1; s <= Settlements.Count; s++) { Economy.Ensure(s); parts.Add("s" + s + "=" + ZXLevelState.get_Current().Gold); } }
                finally { Economy.Ensure(before); }
                return string.Join(" ", parts);
            }
            string was = Gold();
            ((PickableItem)item).TakeBy(unit);
            Log.Info("Test pickup: settlement " + Settlements.Count + "'s " + unit.GetType().Name + " took " + item.GetType().Name + "; gold " + was + " -> " + Gold());
        }

        /// <summary>At the start: how far each settlement's units are from its own Command Center (the start army belongs next to it).</summary>
        private static void LogArmies()
        {
            var parts = new List<string>();
            for (int s = 1; s <= Settlements.Count; s++)
            {
                DXEntity cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).FirstOrDefault(e => Settlements.OwnerOf(e) == s);
                if (cc == null) continue;
                var d = DXGame.Current.EntitiesOfType(typeof(Unit)).Where(e => Settlements.OwnerOf(e) == s)
                    .Select(e => (int)Math.Sqrt((e.CellX - cc.CellX) * (e.CellX - cc.CellX) + (e.CellY - cc.CellY) * (e.CellY - cc.CellY))).OrderBy(x => x).ToList();
                parts.Add("s" + s + ": " + d.Count + " unit(s) at " + string.Join(",", d) + " cells");
            }
            Log.Info("Settlements: start armies from their Command Center: " + string.Join("; ", parts));
        }

        /// <summary>Test (TestWaveAtTick, logic thread, every PC): the first wave that has not come yet comes now
        /// (TestWaveCount: that many of them, the late-game pile of zombies at the walls in one go).</summary>
        private static void TestWaveNow()
        {
            ZXLevelState st = ZXLevelState.get_Current();
            // The earliest wave that has not come yet.
            bool skull = Determinism.DeterminismTest.CurrentConfig?.TestWaveSkull == true; // a wave with a minimap skull
            int count = Math.Max(1, Determinism.DeterminismTest.CurrentConfig?.TestWaveCount ?? 1), brought = 0;
            foreach (ZX.GameSystems.ZXLevelEvent ev in st.LevelEvents.Where(e => e != null && !string.IsNullOrEmpty(e._Generators) && e.NTimesTriggered == 0 && (!skull || (e.ShowMiniMapIndicator && !e.FinalSwarm))).OrderBy(e => (Determinism.DeterminismTest.CurrentConfig?.TestWaveLast == true ? -1 : 1) * e._StartTimeH).ToList())
            {
                int now = (int)st.ColonyHours;
                ev._StartTimeH = now;
                ev._StartNotifyTimeH = now;
                ev._TimeToNotifyInAdvanceH = 0;
                ev._GameTimeRandomOffsetH = 0;
                Log.Info("Settlements: test brings the wave '" + ev + "' forward to hour " + now);
                if (++brought >= count) return;
            }
            if (brought == 0) Log.Info("Settlements: test found no wave to bring forward");
        }
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.EndGame))]
        private static class EndGamePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(bool won)
            {
                if (won || !Settlements.Active || _versusOver) return true;
                try
                {
                    HashSet<int> standing = Standing();
                    // They Hunger: a settlement whose start unit still walks to its stronghold has not fallen.
                    var waiting = new HashSet<int>(Enumerable.Range(1, Settlements.Count).Where(Founding.Waiting));
                    List<int> newlyFallen = Enumerable.Range(1, Settlements.Count).Where(s => !standing.Contains(s) && !waiting.Contains(s) && !Fallen.Contains(s)).ToList();
                    if (standing.Count == 0 && waiting.Count == 0) { Log.Info("Settlements: no settlement is left; the game is lost"); return true; }
                    if (newlyFallen.Count == 0)
                    {
                        // Every settlement still stands: a loss for another reason (a level event); the game's own rule.
                        if (Fallen.Count == 0) return true;
                        return false; // a late duplicate of an earlier fall
                    }
                    int own = Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                    foreach (int s in newlyFallen)
                    {
                        Fallen.Add(s);
                        Stats.OnFallen(s);
                        Log.Info("Settlements: settlement " + s + Members(s) + " has fallen at tick " + Determinism.DeterministicClock.Ticks
                                 + "; standing: " + string.Join(",", standing.OrderBy(x => x)));
                        string text = s == own
                            ? "내 정착지가 함락되었습니다. 다른 플레이어들의 게임을 계속 지켜볼 수 있습니다: 이제 맵 전체가 보입니다."
                            : s + "번 정착지" + Members(s) + "가 함락되었습니다.";
                        try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.OrangeRed, 12000); }
                        catch (Exception ex) { Log.Error("Settlements: could not show the fall message", ex); }
                    }
                    if (Settlements.Versus && standing.Count == 1)
                    {
                        // Versus: the last settlement standing wins. Everyone's game ends at this frame start: the
                        // winner's players see the victory, everyone else the defeat.
                        int winner = standing.First();
                        _versusOver = true;
                        Log.Info("Settlements: settlement " + winner + Members(winner) + " wins the versus game at tick " + Determinism.DeterministicClock.Ticks);
                        try { ZXSystem_GameLevel.get_Current()?.ShowMessage(winner + "번 정착지" + Members(winner) + "가 승리했습니다!", Color.Gold, 12000); }
                        catch { }
                        bool weWon = own == winner;
                        DXGame.Current.InvokeOnStartFrame(() => ZXSystem_GameLevel.get_Current()?.EndGame(weWon));
                    }
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("Settlements: defeat check failed; the game's own rule applies", ex);
                    return true;
                }
            }
        }
    }
}
