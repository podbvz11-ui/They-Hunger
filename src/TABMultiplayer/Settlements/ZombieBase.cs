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
            public bool Horde; // announced: message, minimap skull, countdown

            public Wave(string name, int startH, int repeatH, float growth, float maxGrowth, bool horde, params string[] zombies)
            {
                Name = name; StartH = startH; RepeatH = repeatH; Growth = growth; MaxGrowth = maxGrowth; Horde = horde; Zombies = zombies;
            }
        }

        private const int Day = 24;

        /// <summary>
        /// Initial values (Claude, 2026-12-11, from the design's "2 + 0.5 x days a minute per player, stronger with the days,
        /// a big group every 5 days"); balance comes with play tests. The steady stream starts on day 3, when the players
        /// have walked to their strongholds.
        /// Economy (2026-12-11): building levels have no end and a level costs the building's price times the level, so a
        /// settlement's income grows about in step with the days. The waves therefore keep growing for about 100 days
        /// (MaxGrowth) instead of stopping at day 40-60; the weak stream levels off early, the stronger kinds take over.
        /// </summary>
        private static readonly Wave[] Waves =
        {
            // The steady stream, a few zombies every 6 hours, its kinds stronger with the days.
            new Wave("Zombie base: weak", 3 * Day, 6, 0.03f, 2f, false, "ZombieWeakA( 1 )"),
            new Wave("Zombie base: medium", 10 * Day, 6, 0.03f, 6f, false, "ZombieWorkerA( 1 )", "ZombieMediumA( 0-1 )"),
            new Wave("Zombie base: strong", 20 * Day, 12, 0.04f, 8f, false, "ZombieDressedA( 1 )", "ZombieStrongA( 0-1 )", "ZombieHarpy( 0-1 )"),
            new Wave("Zombie base: venom", 30 * Day, Day, 0.05f, 6f, false, "ZombieVenom( 1 )"),
            new Wave("Zombie base: giant", 40 * Day, 10 * Day, 0.5f, 6f, false, "ZombieGiant( 1 )"),
            // The hordes, every 5 days, announced.
            new Wave("Zombie base: horde", 5 * Day, 5 * Day, 0.5f, 20f, true,
                     "ZombieWeakA( 3 )", "ZombieWeakB( 3 )", "ZombieWorkerA( 2 )", "ZombieWorkerB( 2 )", "ZombieMediumA( 0-2 )"),
            new Wave("Zombie base: big horde", 25 * Day, 10 * Day, 0.5f, 12f, true,
                     "ZombieDressedA( 6 )", "ZombieMediumB( 6 )", "ZombieStrongA( 2 )", "ZombieHarpy( 2 )", "ZombieVenom( 1 )"),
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
                ev.AutoNotifyPlayer = w.Horde;
                ev.ShowMiniMapIndicator = w.Horde;
                ev.ShowCountdown = w.Horde;
                ev.ShowAsNextSwarm = w.Horde;
                if (w.Horde) ev.TimeToNotifyInAdvance = "8h";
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
            var byTarget = zombies.GroupBy(z => SwarmTargets.TargetFor(z) is CommandCenter cc ? Settlements.OwnerOf(cc) : 0)
                                  .OrderBy(gr => gr.Key)
                                  .Select(gr => "s" + gr.Key + "=" + gr.Count() + " (avg " + (int)gr.Average(z => Math.Sqrt((z.CellX - m.X) * (z.CellX - m.X) + (z.CellY - m.Y) * (z.CellY - m.Y))) + " cells out)");
            Log.Info("ZombieBase: tick " + tick + ": " + zombies.Count + " wave zombies, " + near + " still at the base; by target " + string.Join(", ", byTarget));
        }

        private static string Rect(RectangleF r) => "(" + (int)r.X + "," + (int)r.Y + " " + (int)r.Width + "x" + (int)r.Height + ")";
    }
}
