using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.GameSystems;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// The map in cell space (user, 2026-12-11): buildings stand on the cell grid, which the player sees turned by
    /// 45 degrees, so strongholds drawn square on the screen never fit buildings flush. Here every stronghold is walled
    /// along the cell grid and its entrance is cut along it too: on the screen they are turned the same way as the
    /// buildings. Only where a room meets the edge of the buildable area (a square on the screen, so a diagonal in cell
    /// space) does its wall follow that edge.
    ///
    /// The map works in units of 2 x 2 cells: the game builds mountains in 2 x 2 pieces from even cells only, so a
    /// wall off that grid loses cells or eats into the grass (seen in game: 4-cell doors, 65-cell "entrances").
    ///
    /// Plan (user: the strongholds need not be regular, every one different, little space left empty): a cross of
    /// corridors and a square around the zombie base in the middle; each quarter between them is cut up at random,
    /// the longer side first, by a shared wall where both parts still reach a corridor, otherwise by a new corridor;
    /// a part small enough becomes a room. Some rooms are then joined with a neighbour (L shapes and the like); rooms
    /// at the edge of the area and by the middle square keep the cut shape. Each room gets a door of 4 cells in a
    /// straight wall in front of a corridor, on the side facing the middle where it can. Outside the area: rock.
    ///
    /// Command: cells NAME [ROOM] [CORRIDOR] [SEED] (typical room side in cells, default 42; corridor width, default 8).
    /// </summary>
    internal static partial class MapLayout
    {
        /// <summary>In units of 2 x 2 cells: half the corridor cross, half the middle square, the shortest room side, a door.</summary>
        private const int ArmUnits = 3, PlazaUnits = 7, MinSideUnits = 12, DoorUnits = 2;
        /// <summary>Rooms stay this far (screen units) inside the playable area: the buildable limit is 12 in.</summary>
        private const float RoomMargin = 13f;

        public static void BuildCells(string name, int room, int corridor, int seed)
        {
            ZXModFileProject proj = Commands.NewProject(512);
            var custom = (ZXModFileCustomLevel)proj.ModFile;
            DXLevel level = custom.Level;
            var md = ((ZXLevelExtension)level.Extension).MapDrawer;
            int n = level.NCells, u = n / 2, uc = u / 2;
            RectangleF inner = level.PlayableArea;
            inner.Inflate(-RoomMargin, -RoomMargin);
            var rnd = new Random(seed);

            // Units a room may cover: all four cells inside the buildable area, off the cross and the middle square.
            int Off(int v) => v >= uc ? v - uc : uc - 1 - v;
            var free = new int[u, u];
            var inPlay = new bool[u, u];
            for (int ux = 0; ux < u; ux++)
                for (int uy = 0; uy < u; uy++)
                {
                    bool inside = true, play = false;
                    for (int i = 0; i < 4; i++)
                    {
                        int x = 2 * ux + (i & 1), y = 2 * uy + (i >> 1);
                        inside &= inner.Contains(DXWorldGrid.ScenePointFromWorldCell(x, y, n));
                        play |= level.IsCellInPlayableArea(x, y);
                    }
                    int a = Off(ux), b = Off(uy);
                    bool reserved = a < ArmUnits || b < ArmUnits || (a < PlazaUnits && b < PlazaUnits);
                    free[ux, uy] = inside && !reserved ? 1 : 0;
                    inPlay[ux, uy] = play;
                }
            int[,] freeSum = Prefix(free, u);
            int FreeIn(Rectangle r) => r.Width <= 0 || r.Height <= 0 ? 0 : Sum(freeSum, r);
            Rectangle Shrink(Rectangle r)
            {
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
                for (int x = r.Left; x < r.Right; x++)
                    for (int y = r.Top; y < r.Bottom; y++)
                        if (free[x, y] != 0) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
                return x1 < 0 ? Rectangle.Empty : Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1);
            }

            int corrU = Math.Max(3, corridor / 2);
            double avg = Math.Pow(room / 2.0 + 1, 2); // units in a typical room, its walls included
            int minRoom = (int)(avg * 0.55), maxSide = (int)(Math.Sqrt(avg) * 1.7);
            var leaves = new List<Rectangle>();
            int corridorCuts = 0;

            // A part of a cut: empty, or a room's worth that is not too thin across the cut.
            bool PartOk(Rectangle c, bool vertical, out bool empty)
            {
                int f = FreeIn(c);
                empty = f == 0;
                if (empty) return true;
                Rectangle s = Shrink(c);
                return f >= minRoom && (vertical ? s.Width : s.Height) >= MinSideUnits;
            }

            // Access flags: which sides of the part lie on a corridor (left, right, top, bottom in cell space).
            bool TryCut(Rectangle r, bool vertical, bool wall, bool L, bool R, bool T, bool B, int depth)
            {
                // A wall keeps both parts only the sides along the cut; a corridor must start from one.
                bool along = vertical ? (T || B) : (L || R);
                if (wall ? !(along || (vertical ? L && R : T && B)) : !along) return false;
                int len = vertical ? r.Width : r.Height, gap = wall ? 0 : corrU;
                var ok = new List<int>();
                var good = new List<int>();
                for (int k = 0; k + gap <= len; k++)
                {
                    Rectangle a = vertical ? new Rectangle(r.X, r.Y, k, r.Height) : new Rectangle(r.X, r.Y, r.Width, k);
                    Rectangle b = vertical ? Rectangle.FromLTRB(r.X + k + gap, r.Y, r.Right, r.Bottom) : Rectangle.FromLTRB(r.X, r.Y + k + gap, r.Right, r.Bottom);
                    if (!PartOk(a, vertical, out bool ea) || !PartOk(b, vertical, out bool eb) || (ea && eb)) continue;
                    if (wall && (ea || eb)) continue;
                    ok.Add(k);
                    if (k >= len * 0.3 && k + gap <= len * 0.7 + gap) good.Add(k);
                }
                if (ok.Count == 0) return false;
                int kk = good.Count > 0 ? good[rnd.Next(good.Count)] : ok[rnd.Next(ok.Count)];
                if (!wall) corridorCuts++;
                if (vertical)
                {
                    Split(new Rectangle(r.X, r.Y, kk, r.Height), L, !wall, T, B, depth + 1);
                    Split(Rectangle.FromLTRB(r.X + kk + gap, r.Y, r.Right, r.Bottom), !wall, R, T, B, depth + 1);
                }
                else
                {
                    Split(new Rectangle(r.X, r.Y, r.Width, kk), L, R, T, !wall, depth + 1);
                    Split(Rectangle.FromLTRB(r.X, r.Y + kk + gap, r.Right, r.Bottom), L, R, !wall, B, depth + 1);
                }
                return true;
            }

            void Split(Rectangle r, bool L, bool R, bool T, bool B, int depth)
            {
                r = Shrink(r);
                if (r.IsEmpty) return;
                int f = FreeIn(r);
                double target = avg * (0.75 + 0.6 * rnd.NextDouble());
                if ((f <= target && r.Width <= maxSide && r.Height <= maxSide) || depth >= 24) { leaves.Add(r); return; }
                bool v = r.Width >= r.Height; // cut across the longer side
                if (TryCut(r, v, true, L, R, T, B, depth)) return;
                if (TryCut(r, !v, false, L, R, T, B, depth)) return;
                if (TryCut(r, v, false, L, R, T, B, depth)) return;
                if (TryCut(r, !v, true, L, R, T, B, depth)) return;
                leaves.Add(r);
            }

            int lo = uc - ArmUnits, hi = uc + ArmUnits;
            Split(Rectangle.FromLTRB(hi, hi, u, u), true, false, true, false, 0);
            Split(Rectangle.FromLTRB(hi, 0, u, lo), true, false, false, true, 0);
            Split(Rectangle.FromLTRB(0, hi, lo, u), false, true, true, false, 0);
            Split(Rectangle.FromLTRB(0, 0, lo, lo), false, true, false, true, 0);

            // Regions: room number per unit (0: corridor or rock).
            var reg = new int[u, u];
            for (int i = 0; i < leaves.Count; i++)
                for (int x = leaves[i].Left; x < leaves[i].Right; x++)
                    for (int y = leaves[i].Top; y < leaves[i].Bottom; y++)
                        if (free[x, y] != 0) reg[x, y] = i + 1;
            int regions = leaves.Count;
            bool InU(int x, int y) => x >= 0 && y >= 0 && x < u && y < u;
            int[] Sizes()
            {
                var s = new int[regions + 1];
                for (int x = 0; x < u; x++) for (int y = 0; y < u; y++) s[reg[x, y]]++;
                return s;
            }
            Dictionary<(int, int), int> Shared()
            {
                var d = new Dictionary<(int, int), int>();
                for (int x = 0; x < u; x++)
                    for (int y = 0; y < u; y++)
                    {
                        int r0 = reg[x, y];
                        if (r0 == 0) continue;
                        foreach (var (nx, ny) in new[] { (x + 1, y), (x, y + 1) })
                        {
                            if (!InU(nx, ny)) continue;
                            int r1 = reg[nx, ny];
                            if (r1 == 0 || r1 == r0) continue;
                            var key = (Math.Min(r0, r1), Math.Max(r0, r1));
                            d.TryGetValue(key, out int c);
                            d[key] = c + 1;
                        }
                    }
                return d;
            }
            void Join(int from, int to)
            {
                for (int x = 0; x < u; x++) for (int y = 0; y < u; y++) if (reg[x, y] == from) reg[x, y] = to;
            }
            List<(int other, int len)> Neighbours(Dictionary<(int, int), int> shared, int r)
                => shared.Where(kv => kv.Key.Item1 == r || kv.Key.Item2 == r)
                         .Select(kv => (kv.Key.Item1 == r ? kv.Key.Item2 : kv.Key.Item1, kv.Value))
                         .OrderBy(t => t.Item1).ToList();

            // Parts too small for a room join the neighbour they share the most wall with (else become corridor).
            int[] size = Sizes();
            for (int r = 1; r <= regions; r++)
            {
                if (size[r] == 0 || size[r] >= minRoom) continue;
                var nb = Neighbours(Shared(), r);
                if (nb.Count == 0) { Join(r, 0); size = Sizes(); continue; }
                Join(r, nb.OrderByDescending(t => t.len).ThenBy(t => t.other).First().other);
                size = Sizes();
            }
            // Variety: some rooms join a neighbour along a long enough wall, if the two are not too big together.
            int joined = 0;
            var used = new HashSet<int>();
            foreach (int r in Enumerable.Range(1, regions).OrderBy(_ => rnd.Next()).ToList())
            {
                if (size[r] == 0 || used.Contains(r) || rnd.NextDouble() > 0.3) continue;
                var nb = Neighbours(Shared(), r).Where(t => !used.Contains(t.other) && t.len >= MinSideUnits / 2
                    && size[r] + size[t.other] <= avg * 1.7).ToList();
                if (nb.Count == 0) continue;
                int other = nb[rnd.Next(nb.Count)].other;
                Join(other, r);
                used.Add(r); used.Add(other);
                size = Sizes();
                joined++;
            }

            // Walls, corridors reached from the middle, doors; a room without a door joins a neighbour, and again.
            var wall = new bool[u, u];
            var reached = new bool[u, u];
            var door = new bool[u, u];
            var dirs = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
            int pass = 0;
            for (; ; pass++)
            {
                // A unit is wall where it touches (also corner to corner) anything but its own room, except a room
                // numbered higher: between two rooms the wall is one unit, on the side of the higher number.
                for (int x = 0; x < u; x++)
                    for (int y = 0; y < u; y++)
                    {
                        int r0 = reg[x, y];
                        bool w = false;
                        if (r0 != 0)
                            for (int dx = -1; dx <= 1 && !w; dx++)
                                for (int dy = -1; dy <= 1 && !w; dy++)
                                {
                                    int nx = x + dx, ny = y + dy;
                                    if (!InU(nx, ny)) { w = true; break; }
                                    int r1 = reg[nx, ny];
                                    if (r1 != r0 && r1 < r0) w = true;
                                }
                        wall[x, y] = w;
                    }
                Array.Clear(reached, 0, reached.Length);
                var queue = new Queue<Point>();
                queue.Enqueue(new Point(uc, uc));
                reached[uc, uc] = true;
                while (queue.Count > 0)
                {
                    Point p = queue.Dequeue();
                    foreach (Point d in dirs)
                    {
                        int nx = p.X + d.X, ny = p.Y + d.Y;
                        if (!InU(nx, ny) || reached[nx, ny] || reg[nx, ny] != 0 || !inPlay[nx, ny]) continue;
                        reached[nx, ny] = true;
                        queue.Enqueue(new Point(nx, ny));
                    }
                }

                Array.Clear(door, 0, door.Length);
                var units = new List<Point>[regions + 1];
                for (int x = 0; x < u; x++)
                    for (int y = 0; y < u; y++)
                        if (reg[x, y] != 0) { if (units[reg[x, y]] == null) units[reg[x, y]] = new List<Point>(); units[reg[x, y]].Add(new Point(x, y)); }
                bool Interior(int x, int y, int r) => InU(x, y) && reg[x, y] == r && !wall[x, y];
                bool Open(int x, int y) => InU(x, y) && reg[x, y] == 0 && reached[x, y];
                var doorless = new List<int>();
                for (int r = 1; r <= regions; r++)
                {
                    if (units[r] == null) continue;
                    float cx = (float)units[r].Average(p => p.X) - uc + 0.5f, cy = (float)units[r].Average(p => p.Y) - uc + 0.5f;
                    float cl = (float)Math.Sqrt(cx * cx + cy * cy) + 1e-3f;
                    Point bestStart = Point.Empty, bestStep = Point.Empty;
                    int bestLen = 0;
                    double bestScore = double.MinValue;
                    foreach (Point d in dirs)
                    {
                        var step = new Point(Math.Abs(d.Y), Math.Abs(d.X));
                        var cand = new HashSet<Point>(units[r].Where(p => wall[p.X, p.Y] && Interior(p.X - d.X, p.Y - d.Y, r) && Open(p.X + d.X, p.Y + d.Y)));
                        foreach (Point s in cand)
                        {
                            if (cand.Contains(new Point(s.X - step.X, s.Y - step.Y))) continue;
                            int len = 1;
                            while (cand.Contains(new Point(s.X + len * step.X, s.Y + len * step.Y))) len++;
                            if (len < DoorUnits + 2) continue;
                            double score = -(d.X * cx + d.Y * cy) / cl * 100 + Math.Min(len, 12) + rnd.NextDouble();
                            if (score <= bestScore) continue;
                            bestScore = score; bestStart = s; bestStep = step; bestLen = len;
                        }
                    }
                    if (bestLen == 0) { doorless.Add(r); continue; }
                    int room0 = (bestLen - DoorUnits) / 2, jitter = Math.Max(0, room0 - 1);
                    int at = room0 + rnd.Next(-jitter, jitter + 1);
                    for (int i = 0; i < DoorUnits; i++) door[bestStart.X + (at + i) * bestStep.X, bestStart.Y + (at + i) * bestStep.Y] = true;
                }
                if (doorless.Count == 0 || pass == 30) break;
                var sh = Shared();
                bool changed = false;
                foreach (int r in doorless)
                {
                    var nb = Neighbours(sh, r);
                    if (nb.Count == 0) { Log.Write($"  room {r} has no door and no neighbour"); continue; }
                    Join(r, nb.OrderByDescending(t => t.len).ThenBy(t => t.other).First().other);
                    sh = Shared();
                    changed = true;
                }
                if (!changed) break;
            }

            // Cells: rock outside the playable area and in corridor pockets the middle cannot reach.
            var cls = new char[n, n];
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                {
                    int ux = x / 2, uy = y / 2;
                    char c;
                    if (!level.IsCellInPlayableArea(x, y)) c = Wall;
                    else if (reg[ux, uy] != 0) c = wall[ux, uy] && !door[ux, uy] ? Wall : Room;
                    else c = reached[ux, uy] ? Corridor : Wall;
                    cls[x, y] = c;
                }
            var innerUnits = new Dictionary<int, int>();
            for (int x = 0; x < u; x++)
                for (int y = 0; y < u; y++)
                    if (reg[x, y] != 0 && (!wall[x, y] || door[x, y])) { innerUnits.TryGetValue(reg[x, y], out int c); innerUnits[reg[x, y]] = c + 1; }
            Log.Write($"  cell layout: seed {seed}, room ~{room}, corridor {corrU * 2}: {leaves.Count} parts ({corridorCuts} corridor cuts), "
                + $"{joined} joined for variety, door passes {pass + 1}: {innerUnits.Count} rooms, inner cells "
                + string.Join(" ", innerUnits.Values.OrderBy(v => v).Select(v => v * 4)));
            Finish(name, proj, level, md, cls, Path.Combine(EditorEntry.ModPath, name + ".cells.png"));
        }


        /// <summary>Summed-area table of v (with positive: of v &gt; 0 as 1).</summary>
        private static int[,] Prefix(int[,] v, int n, bool positive = false)
        {
            var s = new int[n + 1, n + 1];
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    s[x + 1, y + 1] = (positive ? (v[x, y] > 0 ? 1 : 0) : v[x, y]) + s[x, y + 1] + s[x + 1, y] - s[x, y];
            return s;
        }

        private static int Sum(int[,] s, Rectangle r) => s[r.Right, r.Bottom] - s[r.Left, r.Bottom] - s[r.Right, r.Top] + s[r.Left, r.Top];

        /// <summary>The rest, as for a picture, with one picture pixel per cell.</summary>
        private static void Finish(string name, ZXModFileProject proj, DXLevel level, ZXMapDrawer md, char[,] cls, string debugPath)
        {
            int n = level.NCells;
            FindRooms(cls, n, n, out int[,] comp, out List<List<Point>> rooms);
            if (EnsureDoors(cls, rooms, n, n)) FindRooms(cls, n, n, out comp, out rooms);
            var terrain = md.LayerTerrain.Cells;
            var objects = md.LayerObjects.Cells;
            int walls = 0, roomCells = 0;
            var cellRoom = new int[n, n];
            for (int pass = 0; ; pass++)
            {
                md.LayerTerrain.Fill(ZXMapLayerTerrainType.Earth);
                md.LayerObjects.Fill(ZXMapLayerObjectType.None);
                walls = roomCells = 0;
                Array.Clear(cellRoom, 0, cellRoom.Length);
                for (int x = 0; x < n; x++)
                    for (int y = 0; y < n; y++)
                    {
                        if (!level.IsCellInPlayableArea(x, y)) continue;
                        char c = cls[x, y];
                        if (c == Wall) { objects[x, y] = ZXMapLayerObjectType.Mountain; walls++; }
                        else if (c == Room) { terrain[x, y] = ZXMapLayerTerrainType.Grass; roomCells++; cellRoom[x, y] = comp[x, y]; }
                    }
                var cut = UnreachableRooms(level, objects, cellRoom, rooms.Count);
                if (cut.Count == 0) { Log.Write($"  every room can be reached from the middle (pass {pass + 1})"); break; }
                if (pass == 3) { Log.Write("  WARNING: rooms still cut off: " + string.Join(", ", cut.Select(id => Mid(rooms[id - 1])))); break; }
                foreach (int id in cut) ForceDoor(cls, rooms[id - 1], n, n);
                FindRooms(cls, n, n, out comp, out rooms);
            }
            int[,] dist = DistanceToNonRoom(cls, n, n);

            // Resources, as for a picture: the same small deposits in every room, far from the door and each other.
            // Sizes as on the picture map: one picture pixel was about 1.33 cells across.
            const float PixelCells = 1.33f, PixelScreen = 1.12f;
            int placed = 0;
            for (int i = 0; i < rooms.Count; i++)
            {
                List<Point> room = rooms[i];
                var doors = room.Where(p => Neighbours4(p).Any(q => In(q, n, n) && cls[q.X, q.Y] == Corridor)).ToList();
                var taken = new List<PointF>(doors.Select(d => new PointF(d.X, d.Y)));
                var wants = new List<(float r, ZXMapLayerTerrainType? t, ZXMapLayerObjectType? o, string what)>
                {
                    (3.0f, null, ZXMapLayerObjectType.Tree, "trees"),
                    (1.8f, null, ZXMapLayerObjectType.MineralStone, "stone"),
                    (1.8f, null, ZXMapLayerObjectType.MineralIron, "iron"),
                    (1.3f, null, ZXMapLayerObjectType.MineralGold, "gold"),
                    (2.0f, ZXMapLayerTerrainType.Water, null, "pond"),
                };
                var got = new List<string>();
                foreach (var want in wants)
                {
                    Point best = Point.Empty; float bestScore = -1;
                    foreach (Point p in room)
                    {
                        if (dist[p.X, p.Y] < (want.r + 1.5f) * PixelCells) continue;
                        float sc = taken.Count == 0 ? 999f : taken.Min(t => (t.X - p.X) * (t.X - p.X) + (t.Y - p.Y) * (t.Y - p.Y));
                        if (sc > bestScore) { bestScore = sc; best = p; }
                    }
                    if (bestScore < 0) continue;
                    taken.Add(new PointF(best.X, best.Y));
                    var c = new PointF((best.X - best.Y) * 0.70710677f, (best.X + best.Y + 1) * 0.5f - n / 2f);
                    if (want.t.HasValue) MapBuilder.Disc(level, terrain, null, c, want.r * PixelScreen, want.t.Value, default);
                    else MapBuilder.Disc(level, null, objects, c, want.r * PixelScreen, default, want.o.Value);
                    got.Add(want.what);
                    placed++;
                }
                Log.Write($"    room {i + 1}: {room.Count} cells, doors {doors.Count}, {Mid(room)}, {string.Join(" ", got)}");
            }

            WriteDebug(debugPath, cls, comp, n, n);
            ((ZXModFileCustomLevel)proj.ModFile).ProjectName = name;
            md.RemoveCurrentEntities(level);
            proj.SaveToFile(Commands.ProjectPath(name));
            Log.Write($"  built {name}: {rooms.Count} rooms, wall cells={walls}, room cells={roomCells}, resource spots={placed}");
            Commands.Report(name, level);
        }
    }
}
