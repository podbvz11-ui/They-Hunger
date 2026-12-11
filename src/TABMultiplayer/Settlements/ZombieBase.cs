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

        /// <summary>
        /// User 2026-12-11: a wave every 12 hours from day 5, a boss wave every 10 days, the game's many kinds of zombies,
        /// and growth in both number and life. Numbers (Claude, first values, balance comes with play tests):
        ///  - the wave: every 12 hours from day 5, announced (message and minimap skull 2 hours ahead). Stronger kinds join
        ///    it on later days as silent parts at the same hours (day 10 soldiers and runners, 15 fat ones and harpies,
        ///    20 venom, 35 a giant once a day);
        ///  - the boss wave: every 10 days from day 10, with the countdown: a giant and its escort, from day 30 a mutant too;
        ///  - number: each repetition adds Growth × the first count (12-hour parts: 1.5 %, about 3 % a day), up to MaxGrowth;
        ///  - life: every zombie takes 3 % less damage per day from day 5 on (WallLevels.ZombiePercent), so day 30 is about
        ///    1.75 × the number and 1.75 × the life of day 5.
        /// Counts are per standing settlement (SwarmTargets.WaveScalePatch multiplies them), so every player meets a whole
        /// wave and its own boss.
        /// </summary>
        private static readonly Wave[] Waves =
        {
            new Wave(RegularWave, 5 * Day, 12, 0.015f, 3f, Notice.Announced,
                     "ZombieWeakA( 4 )", "ZombieWeakB( 3 )", "ZombieWeakC( 3 )", "ZombieWorkerA( 2 )", "ZombieWorkerB( 2 )"),
            new Wave("Zombie wave: soldiers", 10 * Day, 12, 0.015f, 3f, Notice.Silent, "ZombieMediumA( 2 )", "ZombieMediumB( 2 )", "ZombieDressedA( 2 )"),
            new Wave("Zombie wave: strong", 15 * Day, 12, 0.015f, 3f, Notice.Silent, "ZombieStrongA( 1-2 )", "ZombieHarpy( 1-2 )"),
            new Wave("Zombie wave: venom", 20 * Day, 12, 0.015f, 3f, Notice.Silent, "ZombieVenom( 1-2 )", "ZombieHarpy( 1 )"),
            new Wave("Zombie wave: giant", 35 * Day, Day, 0.02f, 2f, Notice.Silent, "ZombieGiant( 1 )"),
            new Wave(BossWave, 10 * Day, 10 * Day, 0.5f, 10f, Notice.Boss,
                     "ZombieGiant( 1 )", "ZombieDressedA( 8 )", "ZombieMediumB( 8 )", "ZombieStrongA( 3 )", "ZombieHarpy( 3 )", "ZombieVenom( 0-2 )"),
            new Wave("Boss wave: mutant", 30 * Day, 10 * Day, 0.5f, 5f, Notice.Silent, "ZombieMutant( 1 )"),
            // The final wave (GameEnd): once, on the last day, announced half a day ahead with the countdown. Whoever still
            // stands GameEnd.HoldHours later has survived the game. Not the game's FinalSwarm: that one only ends when every
            // zombie on the map is dead, which the waves that keep coming never allow.
            new Wave(FinalWave, GameEnd.FinalDay * Day, 0, 0f, 0f, Notice.Final,
                     "ZombieGiant( 3 )", "ZombieMutant( 2 )", "ZombieDressedA( 25 )", "ZombieMediumB( 25 )", "ZombieStrongA( 12 )",
                     "ZombieHarpy( 12 )", "ZombieVenom( 8 )", "ZombieWeakA( 60 )") { Repetitions = 1 },
        };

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
            for (int i = 0; i < Waves.Length; i++)
            {
                Wave w = Waves[i];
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
                if (told) ev.TimeToNotifyInAdvance = w.Notice == Notice.Final ? "12h" : w.Notice == Notice.Boss ? "8h" : "2h";
                for (int k = 0; k < w.Zombies.Length; k++) SetZombies(ev, k + 1, w.Zombies[k]);
                extension.LevelEvents.Add(ev);
            }
            Log.Info("ZombieBase: generator " + GeneratorName + " at the middle " + Rect(area) + ", " + Waves.Length + " waves"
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
            }
            int waveAt = Determinism.DeterminismTest.CurrentConfig?.TestWaveAtTick ?? 0;
            if (waveAt > 0 && tick >= waveAt && (tick - waveAt) % 150 == 0 && tick - waveAt <= 1800) ReportZombies(tick);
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
            if (_waveTick < 0) _waveTick = tick;
            var near = zombies.Count(z => Math.Abs(z.CellX - m.X) <= Size && Math.Abs(z.CellY - m.Y) <= Size);
            var byTarget = zombies.GroupBy(z => SwarmTargets.TargetFor(z) is CommandCenter cc ? (Settlements.Active ? Settlements.OwnerOf(cc) : 1) : 0)
                                  .OrderBy(gr => gr.Key)
                                  .Select(gr => "s" + gr.Key + "=" + gr.Count() + " (avg " + (int)gr.Average(z => Math.Sqrt((z.CellX - m.X) * (z.CellX - m.X) + (z.CellY - m.Y) * (z.CellY - m.Y))) + " cells out)");
            Log.Info("ZombieBase: tick " + tick + ": " + zombies.Count + " wave zombies, " + near + " still at the base; by target " + string.Join(", ", byTarget));
        }

        private static string Rect(RectangleF r) => "(" + (int)r.X + "," + (int)r.Y + " " + (int)r.Width + "x" + (int)r.Height + ")";
    }
}
