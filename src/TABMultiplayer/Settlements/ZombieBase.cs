using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's zombie base (design 3, user 2026-12-10): the waves come from the middle of the map, not from its
    /// edges. The game's waves are level events that hand their zombies to unit generators (CUnitGenerator); a generator
    /// puts each zombie on a free cell of its own area. The editor's map has neither, so at the level load the base
    /// gets one generator, Z, in the middle, and its waves as level events (Waves): the game runs them as its own
    /// (schedule, minimap skull, countdown, save). SwarmTargets sends each zombie to one of the standing Command
    /// Centers (every settlement gets the same share, a fallen one's go to the others). The middle is the corridors'
    /// hub, where the start units begin; the first zombies come days after that.
    ///
    /// Any other generator (a map with the game's edge generators) moves to the middle at the first tick (logic tick,
    /// every PC, entity ID order; idempotent).
    /// </summary>
    internal static class ZombieBase
    {
        /// <summary>Side of the base's area, in cells: zombies of a wave appear on its free cells.</summary>
        public const int Size = 16;

        private static bool _checked;
        private static long _waveTick = -1;

        public static void Reset()
        {
            _checked = false;
            _waveTick = -1;
            LastCell.Clear();
        }

        /// <summary>The base's unit generator (level events name their generators).</summary>
        public const string GeneratorName = "Z";

        /// <summary>
        /// One wave of the base: a level event on generator Z. Days and hours are game time (a game day is a minute at
        /// normal speed). Counts are per standing settlement (SwarmTargets.WaveScalePatch multiplies them). Every
        /// repetition adds Growth times the first count, up to MaxGrowth times.
        /// </summary>
        private sealed class Wave
        {
            public string Name;
            public int StartH, RepeatH, Repetitions; // Repetitions 0: no end
            public string[] Zombies; // "ZombieWeakA( 1 )", as the game's events
            public float Growth, MaxGrowth;
            public Notice Notice;

            public Wave(string name, int startH, int repeatH, float growth, float maxGrowth, Notice notice, params string[] zombies)
            {
                Name = name; StartH = startH; RepeatH = repeatH; Growth = growth; MaxGrowth = maxGrowth; Notice = notice; Zombies = zombies;
            }
        }

        /// <summary>How the players hear of a wave: not (a part that comes with an announced one), message and minimap skull, or also the countdown.</summary>
        private enum Notice { Silent, Announced, Boss, Final }

        /// <summary>Wave names the wave line (GameEnd.Info) looks for; saved with the level events, so never translated.</summary>
        public const string RegularWave = "Zombie wave", BossWave = "Boss wave", FinalWave = "Final wave";

        private const int Day = 24;

        /// <summary>The day the first waves come; the game's start before it belongs to the founding and the economy.</summary>
        public const int FirstWaveDay = 5;

        /// <summary>The regular wave's rhythm in game hours (user 2026-12-11: every 3 hours, before every 12).</summary>
        public const int WaveEveryH = 3;

        /// <summary>The days the stronger kinds and the bosses come in a game of final day F (Waves; the rules window).</summary>
        public struct Schedule
        {
            public int Soldiers, Strong, Venom, Horde, Elite, BossEvery, FirstBoss, BossGiant, Mutant, RegularMutant, RegularGiant, Fat, MoreMutants;

            /// <summary>The first boss day on or after <paramref name="day"/>.</summary>
            private int BossDay(int day) => day <= FirstBoss ? FirstBoss : FirstBoss + (day - FirstBoss + BossEvery - 1) / BossEvery * BossEvery;

            public static Schedule For(int f)
            {
                var s = new Schedule
                {
                    BossEvery = Math.Max(5, f / 10),
                    FirstBoss = Math.Max(10, Math.Max(5, f / 10)), // never with the first waves
                    // Earlier than before 2026-12-11 evening (10, 15, 20 % of F), and two more hordes in the middle of the
                    // game (user: days 10 to 30 were easier than the start).
                    Soldiers = HungerRules.DayAt(f, 0.08f, FirstWaveDay + 1),
                    Strong = HungerRules.DayAt(f, 0.12f, FirstWaveDay + 3),
                    Venom = HungerRules.DayAt(f, 0.18f, FirstWaveDay + 5),
                    Horde = HungerRules.DayAt(f, 0.10f, FirstWaveDay + 2),
                    Elite = HungerRules.DayAt(f, 0.20f, FirstWaveDay + 6),
                    // Special zombies in the regular waves (user 2026-12-11 evening: from day 30, the mutant first, then the
                    // giant; user 2026-12-12: the mutant from day 20, the giant from day 30, and more of them as the days
                    // go: fat ones from day 15, mutants from day 25, giants from day 30).
                    RegularMutant = HungerRules.DayAt(f, 0.20f, FirstWaveDay + 8),
                    RegularGiant = HungerRules.DayAt(f, 0.30f, FirstWaveDay + 12),
                    Fat = HungerRules.DayAt(f, 0.15f, FirstWaveDay + 4),
                    MoreMutants = HungerRules.DayAt(f, 0.25f, FirstWaveDay + 10),
                };
                // The stronger kinds not before day 15 (user 2026-12-12: "15일부터 등장"; kept when growth and the day-10
                // boss came back that evening): one a day in their old order, so day 15 is no wall of zombies.
                int calm = HungerRules.SpecialsFromDay;
                s.Soldiers = Math.Max(s.Soldiers, calm);
                s.Horde = Math.Max(s.Horde, calm + 1);
                s.Strong = Math.Max(s.Strong, calm + 2);
                s.Fat = Math.Max(s.Fat, calm);
                s.Venom = Math.Max(s.Venom, calm + 3);
                s.Elite = Math.Max(s.Elite, calm + 4);
                s.RegularMutant = Math.Max(s.RegularMutant, calm + 5);
                s.MoreMutants = Math.Max(s.MoreMutants, s.RegularMutant + 1);
                // The first boss wave stays on day 10 (at F = 100; user 2026-12-12 evening: "10일 보스웨이브도 다시 추가";
                // for a while it waited for day 20). The first two come without a giant (user 2026-12-11: it broke the
                // gates too easily). Then the mutants, and the giants a boss later, both from then on (user 2026-12-12
                // evening: "변이체 보스를 30일로 거대좀비를 40일로 ... 40일부터는 변이체와 거대좀비가 같이"; before: giants from 30 %
                // of F, mutants from 45 %).
                s.Mutant = s.BossDay(Math.Max(HungerRules.DayAt(f, 0.30f, s.FirstBoss), s.FirstBoss + 2 * s.BossEvery));
                s.BossGiant = s.BossDay(Math.Max(HungerRules.DayAt(f, 0.40f, s.FirstBoss), s.Mutant + s.BossEvery));
                s.RegularGiant = Math.Max(s.RegularGiant, s.RegularMutant + 1);
                return s;
            }
        }

        /// <summary>
        /// The base's waves for this game's final day F (HungerRules.FinalDay; user 2026-12-11: a wave every 12 hours from day
        /// 5, a boss wave every 10 days, the game's many kinds of zombies, growth in number and life; the final day a lobby
        /// choice). The schedule follows F (Claude 2026-12-11, first values, balance comes with play tests), so a shorter
        /// game reaches the same climax sooner:
        ///  - the wave: every 3 hours from day 5 (12 before 2026-12-11 evening), announced (message and minimap skull an hour
        ///    ahead, no music: GameMusic). Stronger kinds join it as silent parts at the same hours: soldiers and runners
        ///    from 8 % of F, a horde of colonists from 10 %, fat ones and harpies from 12 %, more fat ones from 15 %, venom
        ///    from 18 %, elite zombies from 20 %, a mutant once a day from 20 % and twice more from 25 %, a giant once a day
        ///    from 30 %, the specials growing to the final day (at F = 100: days 8, 10, 12, 15, 18, 20, 20, 25, 30; user
        ///    2026-12-11 evening: the middle of the game was too easy; 2026-12-12: the specials earlier and more of them);
        ///  - the boss wave: every F / 10 days (at least 5, the first never before day 10) with the countdown: a horde of
        ///    elite and colonist zombies; mutants join it from 30 % of F but never in the first two (user 2026-12-11: early
        ///    big ones broke the gates too easily), giants from 40 %, two and more each time, both from then on (at F = 100:
        ///    bosses from day 10, mutants 30, giants 40); the boss parts end before the final day;
        ///  - number: the wave's parts grow evenly to MaxGrowth more by day F (the wave 4 × its first count), the bosses
        ///    by half their first count each time;
        ///  - life: HungerRules.ToughPerDay (WallLevels.ZombiePercent).
        /// Counts are per standing settlement and HungerRules.WavePercent (SwarmTargets.WaveScalePatch multiplies them), so
        /// every player meets a whole wave and its own boss.
        /// </summary>
        private static Wave[] Waves()
        {
            int f = HungerRules.FinalDay;
            Schedule d = Schedule.For(f);
            int bossEvery = d.BossEvery, firstBoss = d.FirstBoss, soldiers = d.Soldiers, strong = d.Strong, venom = d.Venom, bossGiant = d.BossGiant, mutant = d.Mutant;
            const int every = WaveEveryH;
            // Growth per repetition: MaxGrowth more by the final day.
            float Grow(float max, int fromDay, int everyH) => GrowUntil(max, fromDay, f, everyH);
            // ... or by an earlier day, and from then on the same (the middle of the game's hordes).
            float GrowUntil(float max, int fromDay, int toDay, int everyH) => max / Math.Max(1, (toDay - fromDay) * Day / everyH);
            // The boss parts end before the final day: an event without an end counts as finished once it has come
            // (ZXLevelEvent.Finished), and the minimap's next-swarm day then showed the final day (user 2026-12-11).
            int BossTimes(int fromDay) => BossRepetitions(fromDay * Day, bossEvery * Day, f);
            // The regular wave: its first size until growth starts (HungerRules.GrowthFromDay), then growing to MaxGrowth
            // more by the final day. While growth started after the first wave (day 15, 2026-12-12) these were two events
            // of the same name (GameEnd and DevMode take the one still to come); from the first wave on it is one.
            int calm = HungerRules.GrowthFromDay;
            string[] regular = { "ZombieWeakA( 4 )", "ZombieWeakB( 3 )", "ZombieWeakC( 3 )", "ZombieWorkerA( 2 )", "ZombieWorkerB( 2 )" };
            var waves = new List<Wave>();
            if (calm > FirstWaveDay)
                waves.Add(new Wave(RegularWave, FirstWaveDay * Day, every, 0f, 0f, Notice.Announced, regular) { Repetitions = (calm - FirstWaveDay) * Day / every });
            waves.Add(new Wave(RegularWave, Math.Max(calm, FirstWaveDay) * Day, every, Grow(3f, Math.Max(calm, FirstWaveDay), every), 3f, Notice.Announced, regular));
            return waves.Concat(new[]
            {
                new Wave("Zombie wave: soldiers", soldiers * Day, every, Grow(3f, soldiers, every), 3f, Notice.Silent,
                         "ZombieMediumA( 2 )", "ZombieMediumB( 2 )", "ZombieDressedA( 2 )"),
                new Wave("Zombie wave: strong", strong * Day, every, Grow(3f, strong, every), 3f, Notice.Silent, "ZombieStrongA( 1-2 )", "ZombieHarpy( 1-2 )"),
                new Wave("Zombie wave: venom", venom * Day, every, Grow(3f, venom, every), 3f, Notice.Silent, "ZombieVenom( 1-2 )", "ZombieHarpy( 1 )"),
                // The middle of the game (user 2026-12-11 evening: days 10 to 30 were easier than the start and the end):
                // a horde of colonists from 10 % of F, 2.5 times as many by 30 %; elite zombies from 20 %, twice as many by 40 %.
                new Wave("Zombie wave: horde", d.Horde * Day, every, GrowUntil(1.5f, d.Horde, HungerRules.DayAt(f, 0.30f, d.Horde + 1), every), 1.5f, Notice.Silent,
                         "ZombieWeakA( 2 )", "ZombieWorkerA( 2 )", "ZombieWorkerB( 2 )"),
                new Wave("Zombie wave: elite", d.Elite * Day, every, GrowUntil(1f, d.Elite, HungerRules.DayAt(f, 0.40f, d.Elite + 1), every), 1f, Notice.Silent,
                         "ZombieMediumA( 1 )", "ZombieDressedA( 1 )", "ZombieStrongA( 1 )"),
                // Special zombies in the regular waves (user 2026-12-11 evening: a few, the mutant first and then the giant;
                // user 2026-12-12: earlier, and more as the days go):
                //  - fat ones from 15 % of F: one more with each wave, four by the final day;
                //  - a mutant once a day from 20 %, three a day by the final day; and from 25 % one more twice a day, two
                //    each by the final day (at F = 100: about 3 a day on day 30, 7 on day 100);
                //  - a giant once a day from 30 %, four a day by the final day.
                new Wave("Zombie wave: fat", d.Fat * Day, every, Grow(3f, d.Fat, every), 3f, Notice.Silent, "ZombieStrongA( 1 )"),
                new Wave("Zombie wave: mutant", d.RegularMutant * Day, Day, Grow(2f, d.RegularMutant, Day), 2f, Notice.Silent, "ZombieMutant( 1 )"),
                new Wave("Zombie wave: mutants", d.MoreMutants * Day, Day / 2, Grow(1f, d.MoreMutants, Day / 2), 1f, Notice.Silent, "ZombieMutant( 1 )"),
                new Wave("Zombie wave: giant", d.RegularGiant * Day, Day, Grow(3f, d.RegularGiant, Day), 3f, Notice.Silent, "ZombieGiant( 1 )"),
                // The boss wave: a horde of about 65 (user 2026-12-11: more than the first 40; no giant in the first ones) and, from bossGiant on, giants, from mutant on mutants.
                new Wave(BossWave, firstBoss * Day, bossEvery * Day, 0.5f, 10f, Notice.Boss,
                         "ZombieDressedA( 12 )", "ZombieMediumB( 12 )", "ZombieWorkerA( 15 )", "ZombieWorkerB( 15 )", "ZombieStrongA( 5 )", "ZombieHarpy( 5 )", "ZombieVenom( 1-3 )")
                    { Repetitions = BossTimes(firstBoss) },
                new Wave("Boss wave: giant", bossGiant * Day, bossEvery * Day, 0.5f, 5f, Notice.Silent, "ZombieGiant( 2 )") { Repetitions = BossTimes(bossGiant) },
                new Wave("Boss wave: mutant", mutant * Day, bossEvery * Day, 0.5f, 5f, Notice.Silent, "ZombieMutant( 1-2 )") { Repetitions = BossTimes(mutant) },
                // The final wave (GameEnd): once, on the final day, announced half a day ahead with the countdown. Whoever
                // still stands GameEnd.HoldHours later has survived the game. Not the game's FinalSwarm: that one only ends
                // when every zombie on the map is dead, which the waves that keep coming never allow.
                new Wave(FinalWave, f * Day, 0, 0f, 0f, Notice.Final,
                         "ZombieGiant( 3 )", "ZombieMutant( 2 )", "ZombieDressedA( 25 )", "ZombieMediumB( 25 )", "ZombieStrongA( 12 )",
                         "ZombieHarpy( 12 )", "ZombieVenom( 8 )", "ZombieWeakA( 60 )") { Repetitions = 1 },
            }).ToArray();
        }

        /// <summary>
        /// FixedMapGame, level-load scope (every PC, the same seed): the base's generator in the middle and its waves as
        /// the level's events. A new game copies them into the level state; a save keeps its own.
        /// </summary>
        public static void Setup(DXLevel level, ZXLevelExtension extension, int seed)
        {
            int n = level.NCells;
            var area = new RectangleF(n / 2 - Size / 2f, n / 2 - Size / 2f, Size, Size);
            DXEntity generator = level.CreateEntity(EntityTemplates.Survival.get_UnitGenerator(), area);
            generator.GetComponent<CUnitGenerator>().Configuration.Name = GeneratorName;
            int dropped = extension.LevelEvents.RemoveAll(ev => ev != null && !string.IsNullOrEmpty(ev.Generators));
            int id = extension.LevelEvents.Select(ev => ev.ID).DefaultIfEmpty(0).Max();
            Wave[] waves = Waves();
            for (int i = 0; i < waves.Length; i++)
            {
                Wave w = waves[i];
                var ev = new ZXLevelEvent { Name = w.Name, ID = ++id, Random = new DXRandom(seed + 7919 * (i + 1)) };
                ev.AttackCommandCenter = true;
                ev.Generators = GeneratorName;
                ev.GameTimeH = w.StartH;
                ev.RepeatTimeH = w.RepeatH;
                ev.MaxRepetitions = w.Repetitions;
                ev.FactorUnitsNumberPerRepetition = w.Growth;
                ev.MaxFactorUnitsNumberPerRepetition = w.MaxGrowth;
                ev.MaxCellDispersionGeneration = 8;
                bool told = w.Notice != Notice.Silent;
                ev.AutoNotifyPlayer = told;
                ev.ShowMiniMapIndicator = told;
                ev.ShowCountdown = w.Notice == Notice.Boss || w.Notice == Notice.Final;
                ev.ShowAsNextSwarm = told;
                if (told) ev.TimeToNotifyInAdvance = w.Notice == Notice.Final ? "12h" : w.Notice == Notice.Boss ? "8h" : "1h";
                for (int k = 0; k < w.Zombies.Length; k++) SetZombies(ev, k + 1, w.Zombies[k]);
                extension.LevelEvents.Add(ev);
            }
            Log.Info("ZombieBase: generator " + GeneratorName + " at the middle " + Rect(area) + ", " + waves.Length + " waves for final day " + HungerRules.FinalDay + " (" + string.Join(", ", waves.Select(x => x.Name + " @" + x.StartH / Day + "d")) + ")"
                     + (dropped > 0 ? " (the map's own " + dropped + " wave event(s) dropped)" : ""));
        }

        private static void SetZombies(ZXLevelEvent ev, int slot, string zombies)
        {
            switch (slot)
            {
                case 1: ev.EntityType1 = zombies; break;
                case 2: ev.EntityType2 = zombies; break;
                case 3: ev.EntityType3 = zombies; break;
                case 4: ev.EntityType4 = zombies; break;
                case 5: ev.EntityType5 = zombies; break;
                case 6: ev.EntityType6 = zombies; break;
                case 7: ev.EntityType7 = zombies; break;
                case 8: ev.EntityType8 = zombies; break;
                default: throw new ArgumentOutOfRangeException(nameof(slot));
            }
        }

        public static Point Middle
        {
            get
            {
                int n = DXWorldGrid.NCells > 0 ? DXWorldGrid.NCells : 512;
                return new Point(n / 2, n / 2);
            }
        }

        /// <summary>Founding.OnTickEnd (a They Hunger game).</summary>
        public static void OnTickEnd(long tick)
        {
            if (!_checked)
            {
                _checked = true;
                MoveGenerators();
                EndBossWaves();
            }
            int waveAt = Determinism.DeterminismTest.CurrentConfig?.TestWaveAtTick ?? 0;
            int track = Determinism.DeterminismTest.CurrentConfig?.TestWaveTrackTicks ?? 0;
            int every = track > 1800 ? 300 : 150;
            if (waveAt > 0 && tick >= waveAt && (tick - waveAt) % every == 0 && tick - waveAt <= Math.Max(1800, track)) ReportZombies(tick);
        }

        /// <summary>How many times a boss part starting at hour <paramref name="startH"/> comes before the final day <paramref name="f"/>.</summary>
        public static int BossRepetitions(int startH, int everyH, int f)
        {
            int last = f * Day - 1;
            if (everyH <= 0 || startH > last) return 1;
            return (last - startH) / everyH + 1;
        }

        /// <summary>
        /// The first tick (every PC, also for a save): boss parts of older games had no end, so after the first boss the
        /// minimap's next-swarm day showed the final day (ZXLevelEvent.Finished): they get the end of a new game's.
        /// </summary>
        private static void EndBossWaves()
        {
            ZXLevelState st = ZXLevelState.get_Current();
            if (st?.LevelEvents == null) return;
            var fixedOnes = new List<string>();
            foreach (ZXLevelEvent ev in st.LevelEvents.Where(e => e != null && e.Name != null && e.Name.StartsWith(BossWave, StringComparison.Ordinal)).OrderBy(e => e.ID))
            {
                if (ev.MaxRepetitions != 0 || ev.RepeatTimeH <= 0) continue;
                ev.MaxRepetitions = BossRepetitions(ev.GameTimeH, ev.RepeatTimeH, HungerRules.FinalDay);
                fixedOnes.Add(ev.Name + " x" + ev.MaxRepetitions);
            }
            if (fixedOnes.Count > 0) Log.Info("ZombieBase: boss waves of an older game end before the final day: " + string.Join(", ", fixedOnes));
        }

        private static void MoveGenerators()
        {
            Point m = Middle;
            // At the middle cell world and scene coordinates are the same point, so the area is right in either mode
            // (CUnitGenerator.GetGenerationWorldPoint).
            var area = new RectangleF(m.X - Size / 2f, m.Y - Size / 2f, Size, Size);
            var moved = new List<string>();
            foreach (CUnitGenerator g in DXGame.Current.ComponentsOfType<CUnitGenerator>().Where(g => g?.Entity != null).OrderBy(g => g.Entity.ID))
            {
                DXEntity e = g.Entity;
                if (e.Area == area) continue;
                moved.Add(g.Configuration.Name + " from " + Rect(e.Area));
                e.Width = area.Width;
                e.Height = area.Height;
                e.Area = area;
            }
            ZXLevelState st = ZXLevelState.get_Current();
            var events = st?.LevelEvents?.Where(ev => ev != null && !string.IsNullOrEmpty(ev._Generators)).OrderBy(ev => ev._StartTimeH).ToList() ?? new List<ZXLevelEvent>();
            Log.Info("ZombieBase: " + (moved.Count == 0 ? "the unit generators are at the middle already" : moved.Count + " unit generator(s) moved to the middle " + Rect(area) + ": " + string.Join(", ", moved))
                     + "; " + events.Count + " wave event(s): " + string.Join("; ", events.Take(12).Select(ev => ev.Name + " @" + ev._StartTimeH + "h from " + ev._Generators)));
        }

        /// <summary>Test (TestWaveAtTick): where the wave's zombies are and where they go.</summary>
        private static void ReportZombies(long tick)
        {
            Point m = Middle;
            var zombies = DXGame.Current.EntitiesOfType(typeof(Zombie)).OfType<Zombie>().Where(z => !z.Disposed && z.AttackCommandCenter).OrderBy(z => z.ID).ToList();
            if (zombies.Count == 0) { Log.Info("ZombieBase: tick " + tick + ": no wave zombies"); return; }
            if (_waveTick < 0)
            {
                _waveTick = tick;
                // Once: each kind's speeds and whether it runs (a run animation) or only walks.
                foreach (var kind in zombies.GroupBy(z => z.Template?.Name ?? z.GetType().Name).OrderBy(g => g.Key))
                {
                    ZXEntityDefaultParams p = kind.First().get_Params();
                    Log.Info("ZombieBase: kind " + kind.Key + ": walk " + p.WalkSpeed + ", run " + p.RunSpeed + ", run animation " + p.TimeAniRun
                             + (p.TimeAniRun > 0 ? " (runs)" : " (walks only)") + ", jumps " + p.CanJump + ", life " + p.Life);
                }
            }
            var near = zombies.Count(z => Math.Abs(z.CellX - m.X) <= Size && Math.Abs(z.CellY - m.Y) <= Size);
            var byTarget = zombies.GroupBy(z => SwarmTargets.TargetFor(z) as CommandCenter)
                                  .OrderBy(gr => gr.Key == null ? 0 : (Settlements.Active ? Settlements.OwnerOf(gr.Key) : 1))
                                  .Select(gr =>
                                  {
                                      CommandCenter cc = gr.Key;
                                      string who = cc == null ? "none" : "s" + (Settlements.Active ? Settlements.OwnerOf(cc) : 1);
                                      if (cc == null) return who + "=" + gr.Count();
                                      var d = gr.Select(z => Math.Sqrt((double)(z.CellX - cc.CellX) * (z.CellX - cc.CellX) + (double)(z.CellY - cc.CellY) * (z.CellY - cc.CellY))).ToList();
                                      int still = gr.Count(z => LastCell.TryGetValue(z.ID, out Point c) && c == z.Cell);
                                      int noTarget = gr.Count(z => z.get_CMovable()?.TargetPosition == null);
                                      return who + "=" + gr.Count() + " (to its HQ avg " + (int)d.Average() + ", nearest " + (int)d.Min() + ", within 15: " + d.Count(x => x <= 15)
                                             + ", not moved since last: " + still + ", no move target: " + noTarget + ")";
                                  });
            Log.Info("ZombieBase: tick " + tick + ": " + zombies.Count + " wave zombies, " + near + " still at the base; by target " + string.Join(", ", byTarget));
            LastCell.Clear();
            foreach (Zombie z in zombies) LastCell[z.ID] = z.Cell;
        }

        private static readonly Dictionary<ulong, Point> LastCell = new Dictionary<ulong, Point>();

        private static string Rect(RectangleF r) => "(" + (int)r.X + "," + (int)r.Y + " " + (int)r.Width + "x" + (int)r.Height + ")";
    }
}
