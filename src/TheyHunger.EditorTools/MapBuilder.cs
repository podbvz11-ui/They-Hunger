using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.GameSystems;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// Draws the They Hunger map in code: a 512 map with an open zombie-base area in the middle and strongholds
    /// ("명당") around it. Each stronghold is a pocket walled by mountains with one entrance that faces the middle,
    /// and holds its own wood, stone, iron, gold, water and grass. Shapes are laid out in screen space (the scene
    /// square the player sees), so circles look round on screen; every cell is then tested against them.
    /// Command: build NAME SEED. The result is an ordinary project: open it in the editor to touch it up.
    /// </summary>
    internal static class MapBuilder
    {
        private sealed class Pocket
        {
            public PointF C;        // centre, screen units from the map centre
            public PointF Fwd;      // unit vector from the centre of the pocket towards its entrance
            public float R;         // inner radius (open ground)
            public float Wall;      // wall thickness
            public float Gap;       // entrance width
            public float[] Wobble;  // radius noise by angle
            public string Kind;
        }

        private const float S = 0.70710677f;

        public static void Build(string name, int seed)
        {
            var rnd = new Random(seed);
            ZXModFileProject p = Commands.NewProject(512);
            var custom = (ZXModFileCustomLevel)p.ModFile;
            DXLevel level = custom.Level;
            var md = ((ZXLevelExtension)level.Extension).MapDrawer;
            int n = level.NCells;
            float half = level.PlayableArea.Width / 2f;           // 149 for 512
            Log.Write($"  playable half-size {half:0.#} screen units");

            var pockets = new List<Pocket>();
            // Ring of 8, equally far from the zombie base.
            for (int i = 0; i < 8; i++)
                pockets.Add(MakePocket(rnd, AngleDeg(22.5f + 45f * i), 95f, 17f, "ring"));
            // Four corners: further away and a little larger.
            for (int i = 0; i < 4; i++)
                pockets.Add(MakePocket(rnd, AngleDeg(45f + 90f * i), 140f, 19f, "corner"));

            var terrain = md.LayerTerrain.Cells;
            var objects = md.LayerObjects.Cells;
            int mountain = 0, open = 0;
            for (int x = 0; x < n; x++)
            {
                for (int y = 0; y < n; y++)
                {
                    if (!level.IsCellInPlayableArea(x, y)) continue;
                    PointF q = Screen(x, y, n);
                    foreach (Pocket k in pockets)
                    {
                        float dx = q.X - k.C.X, dy = q.Y - k.C.Y;
                        float r = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (r > k.R + k.Wall + 4f) continue;
                        double ang = Math.Atan2(dy, dx);
                        float rr = k.R + k.Wobble[Bucket(ang)];
                        if (r < rr) { open++; break; }
                        if (r < rr + k.Wall)
                        {
                            // Inside the wall ring: leave the entrance open (measured as a width, not an angle).
                            float along = dx * k.Fwd.X + dy * k.Fwd.Y;
                            float side = Math.Abs(-dx * k.Fwd.Y + dy * k.Fwd.X);
                            if (along > 0 && side < k.Gap / 2f) break;
                            objects[x, y] = ZXMapLayerObjectType.Mountain;
                            mountain++;
                            break;
                        }
                    }
                }
            }

            // Inside each pocket: resources laid out relative to its entrance.
            foreach (Pocket k in pockets)
            {
                PointF f = k.Fwd, s = new PointF(-f.Y, f.X);
                PointF At(float a, float b) => new PointF(k.C.X + f.X * a * k.R + s.X * b * k.R, k.C.Y + f.Y * a * k.R + s.Y * b * k.R);
                Disc(level, terrain, null, At(0.05f, 0f), k.R * 0.75f, ZXMapLayerTerrainType.Grass, default);
                Disc(level, terrain, null, At(0.15f, -0.58f), 3.2f, ZXMapLayerTerrainType.Water, default);
                Disc(level, null, objects, At(-0.62f, 0f), 5.5f, default, ZXMapLayerObjectType.Tree);
                Disc(level, null, objects, At(-0.25f, 0.62f), 2.4f, default, ZXMapLayerObjectType.MineralStone);
                Disc(level, null, objects, At(-0.25f, -0.62f), 2.4f, default, ZXMapLayerObjectType.MineralIron);
                Disc(level, null, objects, At(0.25f, 0.6f), 1.6f, default, ZXMapLayerObjectType.MineralGold);
            }

            // Scenery on the open plain: groves and rocks, kept off the zombie base, the pockets and their approach roads.
            int groves = 0, rocks = 0;
            for (int tries = 0; tries < 4000 && (groves < 45 || rocks < 18); tries++)
            {
                var c = new PointF((float)(rnd.NextDouble() * 2 - 1) * (half - 8), (float)(rnd.NextDouble() * 2 - 1) * (half - 8));
                bool rock = groves >= 45 || (rocks < 18 && rnd.NextDouble() < 0.3);
                float rad = rock ? 2f + (float)rnd.NextDouble() * 2.5f : 3f + (float)rnd.NextDouble() * 4f;
                if (Len(c) < 34f + rad) continue;
                bool blocked = false;
                foreach (Pocket k in pockets)
                {
                    if (Dist(c, k.C) < k.R + k.Wall + 9f + rad) { blocked = true; break; }
                    var gate = new PointF(k.C.X + k.Fwd.X * (k.R + k.Wall), k.C.Y + k.Fwd.Y * (k.R + k.Wall));
                    if (SegDist(c, new PointF(0, 0), gate) < 11f + rad) { blocked = true; break; }
                }
                if (blocked) continue;
                Disc(level, null, objects, c, rad, default, rock ? ZXMapLayerObjectType.Mountain : ZXMapLayerObjectType.Tree);
                if (rock) rocks++; else groves++;
            }

            custom.ProjectName = name;
            md.RemoveCurrentEntities(level);
            p.SaveToFile(Commands.ProjectPath(name));
            Log.Write($"  built {name}: {pockets.Count} strongholds, mountain wall cells={mountain}, pocket cells={open}, groves={groves}, rocks={rocks}");
            for (int i = 0; i < pockets.Count; i++)
            {
                Pocket k = pockets[i];
                Point cell = Cell(k.C, n);
                Log.Write($"    stronghold {i + 1} ({k.Kind}): centre cell ({cell.X},{cell.Y}), inner radius {k.R:0}, distance to middle {Len(k.C):0}");
            }
            Commands.Report(name, level);
        }

        private static Pocket MakePocket(Random rnd, PointF dir, float dist, float r, string kind)
        {
            var k = new Pocket
            {
                C = new PointF(dir.X * dist, dir.Y * dist),
                R = r + (float)(rnd.NextDouble() * 2 - 1) * 1.5f,
                Wall = 5.5f,
                Gap = 8f,
                Kind = kind,
                Wobble = new float[36],
            };
            // Entrance faces the middle, turned a little either way so the pockets are not all alike.
            double turn = (rnd.NextDouble() * 2 - 1) * 0.35;
            double a = Math.Atan2(-k.C.Y, -k.C.X) + turn;
            k.Fwd = new PointF((float)Math.Cos(a), (float)Math.Sin(a));
            // Smooth radius noise: a few random harmonics.
            double p1 = rnd.NextDouble() * 6.28, p2 = rnd.NextDouble() * 6.28, a1 = 1.2 + rnd.NextDouble(), a2 = 0.6 + rnd.NextDouble() * 0.8;
            for (int i = 0; i < 36; i++)
            {
                double t = i * Math.PI * 2 / 36;
                k.Wobble[i] = (float)(a1 * Math.Sin(2 * t + p1) + a2 * Math.Sin(3 * t + p2));
            }
            return k;
        }

        private static int Bucket(double ang)
        {
            int b = (int)Math.Floor((ang + Math.PI) / (Math.PI * 2) * 36);
            return ((b % 36) + 36) % 36;
        }

        internal static void Disc(DXLevel level, ZXMapLayerTerrainType[,] terrain, ZXMapLayerObjectType[,] objects, PointF c, float rad,
                                 ZXMapLayerTerrainType t, ZXMapLayerObjectType o)
        {
            int n = level.NCells;
            Point cc = Cell(c, n);
            int span = (int)(rad * 2f) + 3;
            for (int x = Math.Max(0, cc.X - span); x <= Math.Min(n - 1, cc.X + span); x++)
                for (int y = Math.Max(0, cc.Y - span); y <= Math.Min(n - 1, cc.Y + span); y++)
                {
                    if (!level.IsCellInPlayableArea(x, y) || Dist(Screen(x, y, n), c) > rad) continue;
                    if (terrain != null) terrain[x, y] = t;
                    if (objects != null && objects[x, y] != ZXMapLayerObjectType.Mountain) objects[x, y] = o;
                }
        }

        /// <summary>Screen position of a cell, relative to the map centre (same axes as DXWorldGrid.ScenePointFromWorldPoint).</summary>
        private static PointF Screen(int x, int y, int n) => new PointF((x - y) * S, (x + y + 1) * 0.5f - n / 2f);

        private static Point Cell(PointF q, int n)
        {
            float u = q.X / S, v = (q.Y + n / 2f) * 2f - 1f; // u = x - y, v = x + y
            return new Point((int)Math.Round((u + v) / 2f), (int)Math.Round((v - u) / 2f));
        }

        private static PointF AngleDeg(float deg) => new PointF((float)Math.Cos(deg * Math.PI / 180), (float)Math.Sin(deg * Math.PI / 180));
        private static float Len(PointF a) => (float)Math.Sqrt(a.X * a.X + a.Y * a.Y);
        private static float Dist(PointF a, PointF b) => Len(new PointF(a.X - b.X, a.Y - b.Y));

        private static float SegDist(PointF p, PointF a, PointF b)
        {
            float vx = b.X - a.X, vy = b.Y - a.Y;
            float t = Math.Max(0, Math.Min(1, ((p.X - a.X) * vx + (p.Y - a.Y) * vy) / (vx * vx + vy * vy)));
            return Dist(p, new PointF(a.X + t * vx, a.Y + t * vy));
        }
    }
}
