using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.GameSystems;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// Builds the 512 map from a top-down layout picture (a minimap-like image, any size, square):
    /// light pixels are walls (mountains), blue-dark pixels are corridors (open ground), black pixels are rooms
    /// (strongholds: grass, with wood, stone, iron, gold and a pond placed away from the door).
    /// The picture is laid over the screen square the player sees. Its outer wall (border px from each edge)
    /// is lined up with the buildable limit, so every room can be built on; everything outside is mountain.
    /// Command: layout NAME PICTURE.png [BORDER_PX]. Writes PICTURE.debug.png showing how each pixel was read.
    /// </summary>
    internal static class MapLayout
    {
        private const char Wall = '#', Corridor = '.', Room = 'r';

        public static void Build(string name, string picture, int border, int minRoom)
        {
            string path = Path.IsPathRooted(picture) ? picture : Path.Combine(EditorEntry.ModPath, picture);
            char[,] cls; int w, h;
            using (var bmp = new Bitmap(path))
            {
                w = bmp.Width; h = bmp.Height;
                cls = new char[w, h];
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                    {
                        bool edge = x < border || y < border || x >= w - border || y >= h - border;
                        cls[x, y] = edge ? Wall : Classify(bmp.GetPixel(x, y));
                    }
            }

            // Minimaps draw a 1-pixel dark line between a wall and the corridor. It reads as room and would join every
            // room to the corridor all along its outside. Keep only room pixels that lie in some 3x3 block of room
            // (a morphological opening): real rooms and door gaps survive, thin lines become corridor.
            int thin = 0;
            var keep = new bool[w, h];
            for (int x = 0; x + 2 < w; x++)
                for (int y = 0; y + 2 < h; y++)
                {
                    bool all = true;
                    for (int dx = 0; dx < 3 && all; dx++)
                        for (int dy = 0; dy < 3 && all; dy++)
                            all = cls[x + dx, y + dy] == Room;
                    if (!all) continue;
                    for (int dx = 0; dx < 3; dx++)
                        for (int dy = 0; dy < 3; dy++)
                            keep[x + dx, y + dy] = true;
                }
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (cls[x, y] == Room && !keep[x, y]) { cls[x, y] = Corridor; thin++; }
            Log.Write($"  thin room-coloured pixels turned into corridor: {thin}");
            ApplyEdits(Path.ChangeExtension(path, ".edits.txt"), cls, w, h);

            FindRooms(cls, w, h, out int[,] comp, out List<List<Point>> rooms);
            var filled = new List<Point>();
            if (minRoom > 0 && FixSmallRooms(cls, comp, rooms, w, h, minRoom, filled))
            {
                // Blocks filled with rock waste space: join them to each other or to a neighbouring room.
                ReuseFilledBlocks(cls, w, h, filled);
                FindRooms(cls, w, h, out comp, out rooms);
            }
            if (EnsureDoors(cls, rooms, w, h)) FindRooms(cls, w, h, out comp, out rooms);
            int[,] dist = DistanceToNonRoom(cls, w, h);
            Log.Write($"  layout {Path.GetFileName(path)} {w}x{h}: {rooms.Count} rooms, sizes(px) " + string.Join(",", rooms.Select(r => r.Count).OrderByDescending(c => c)));

            ZXModFileProject proj = Commands.NewProject(512);
            var custom = (ZXModFileCustomLevel)proj.ModFile;
            DXLevel level = custom.Level;
            var md = ((ZXLevelExtension)level.Extension).MapDrawer;
            int n = level.NCells;

            // Screen square used for the picture: the buildable square (PlayableArea less 12 on each side, see
            // ZXSystem_GameLevel.GetBuildableCellsGrid) holds the picture's pixels border..w-border.
            const float margin = 12f;
            RectangleF pa = level.PlayableArea;
            float bx = pa.X + margin, by = pa.Y + margin, bw = pa.Width - 2 * margin;
            float scale = bw / (w - 2 * border);          // screen units per pixel
            Log.Write($"  buildable square {bw:0} screen units, {scale:0.###} per pixel");
            PointF PixelToScreen(float px, float py) => new PointF(bx + (px - border) * scale - n / 2f, by + (py - border) * scale - n / 2f);

            var terrain = md.LayerTerrain.Cells;
            var objects = md.LayerObjects.Cells;
            int walls = 0, roomCells = 0;
            var cellRoom = new int[n, n];
            // Paint the cells, then walk the finished map from the zombie base: a room no path reaches (its door was
            // lost in a merge, or is too thin once drawn in cells) gets a door forced in, and the map is painted again.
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
                        PointF s = DXWorldGrid.ScenePointFromWorldCell(x, y, n);
                        int px = (int)Math.Floor(border + (s.X - bx) / scale), py = (int)Math.Floor(border + (s.Y - by) / scale);
                        char c = px < 0 || py < 0 || px >= w || py >= h ? Wall : cls[px, py];
                        if (c == Wall) { objects[x, y] = ZXMapLayerObjectType.Mountain; walls++; }
                        else if (c == Room) { terrain[x, y] = ZXMapLayerTerrainType.Grass; roomCells++; cellRoom[x, y] = comp[px, py]; }
                    }
                var cut = UnreachableRooms(level, objects, cellRoom, rooms.Count);
                if (cut.Count == 0) { Log.Write($"  every room can be reached from the middle (pass {pass + 1})"); break; }
                if (pass == 3) { Log.Write("  WARNING: rooms still cut off: " + string.Join(", ", cut.Select(id => Mid(rooms[id - 1])))); break; }
                foreach (int id in cut) ForceDoor(cls, rooms[id - 1], w, h);
                FindRooms(cls, w, h, out comp, out rooms);
            }
            dist = DistanceToNonRoom(cls, w, h);

            // Resources in each room, as far from its door(s) and from each other as the room allows.
            int placed = 0;
            for (int i = 0; i < rooms.Count; i++)
            {
                List<Point> room = rooms[i];
                var doors = room.Where(p => Neighbours4(p).Any(q => In(q, w, h) && cls[q.X, q.Y] == Corridor)).ToList();
                var taken = new List<PointF>(doors.Select(d => new PointF(d.X, d.Y)));
                // The same small deposits in every room (economy A makes each cell worth more), so no room is richer
                // than another; room size only decides building space.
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
                        if (dist[p.X, p.Y] < want.r + 1.5f) continue;
                        float sc = taken.Count == 0 ? 999f : taken.Min(t => (t.X - p.X) * (t.X - p.X) + (t.Y - p.Y) * (t.Y - p.Y));
                        if (sc > bestScore) { bestScore = sc; best = p; }
                    }
                    if (bestScore < 0) continue;
                    taken.Add(new PointF(best.X, best.Y));
                    PointF c = PixelToScreen(best.X + 0.5f, best.Y + 0.5f);
                    float rad = want.r * scale;
                    if (want.t.HasValue) MapBuilder.Disc(level, terrain, null, c, rad, want.t.Value, default);
                    else MapBuilder.Disc(level, null, objects, c, rad, default, want.o.Value);
                    got.Add(want.what);
                    placed++;
                }
                var mid = new PointF((float)room.Average(p => p.X), (float)room.Average(p => p.Y));
                Log.Write($"    room {i + 1}: {room.Count} px (~{room.Count * scale * scale / 0.7071f:0} cells), doors {doors.Count} px, centre px ({mid.X:0},{mid.Y:0}), {string.Join(" ", got)}");
            }

            WriteDebug(path, cls, comp, w, h);
            custom.ProjectName = name;
            md.RemoveCurrentEntities(level);
            proj.SaveToFile(Commands.ProjectPath(name));
            Log.Write($"  built {name}: {rooms.Count} rooms, wall cells={walls}, room cells={roomCells}, resource spots={placed}");
            Commands.Report(name, level);
        }

        /// <summary>Rooms: 4-connected groups of room pixels. Specks (the plaza's decorations) become corridor.</summary>
        private static void FindRooms(char[,] cls, int w, int h, out int[,] comp, out List<List<Point>> rooms)
        {
            comp = new int[w, h];
            rooms = new List<List<Point>>();
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    if (cls[x, y] != Room || comp[x, y] != 0) continue;
                    var list = Flood(cls, comp, x, y, rooms.Count + 1);
                    if (list.Count < 30) { foreach (var p in list) { cls[p.X, p.Y] = Corridor; comp[p.X, p.Y] = -1; } continue; }
                    rooms.Add(list);
                }
        }

        /// <summary>
        /// Rooms smaller than minPx (the whole walled space) are merged into the room on the other side of a shared
        /// wall (the wall between them is opened and the small room's own doors are walled up), or, with no such
        /// neighbour, filled with rock. Smallest first; a room that has absorbed another is never filled.
        /// </summary>
        private static bool FixSmallRooms(char[,] cls, int[,] comp, List<List<Point>> rooms, int w, int h, int minPx, List<Point> filled)
        {
            int[,] toCorridor = DistanceTo(cls, w, h, Corridor);
            var size = new Dictionary<int, int>();
            var grown = new HashSet<int>();
            foreach (var r in rooms) size[comp[r[0].X, r[0].Y]] = r.Count;
            var dirs = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
            bool changed = false;
            foreach (var room in rooms.OrderBy(r => r.Count).ToList())
            {
                int id = comp[room[0].X, room[0].Y];
                if (size[id] >= minPx || grown.Contains(id)) continue;
                var contact = new Dictionary<int, HashSet<Point>>();
                foreach (Point p in room)
                    foreach (Point d in dirs)
                    {
                        var wall = new List<Point>();
                        for (int k = 1; k <= 4; k++)
                        {
                            int qx = p.X + d.X * k, qy = p.Y + d.Y * k;
                            if (qx < 0 || qy < 0 || qx >= w || qy >= h) break;
                            if (cls[qx, qy] == Wall) { wall.Add(new Point(qx, qy)); continue; }
                            int other = comp[qx, qy];
                            if (cls[qx, qy] == Room && other > 0 && other != id && wall.Count > 0)
                            {
                                if (!contact.TryGetValue(other, out var set)) contact[other] = set = new HashSet<Point>();
                                set.UnionWith(wall);
                            }
                            break;
                        }
                    }
                var mid = new Point((int)room.Average(p => p.X), (int)room.Average(p => p.Y));
                var best = contact.Where(c => c.Value.Count >= 6).OrderByDescending(c => c.Value.Count).FirstOrDefault();
                if (best.Value != null)
                {
                    int doors = 0;
                    foreach (Point p in room)
                        if (toCorridor[p.X, p.Y] <= 2) { cls[p.X, p.Y] = Wall; doors++; }
                    foreach (Point q in best.Value) cls[q.X, q.Y] = Room;
                    size[best.Key] += size[id];
                    grown.Add(best.Key);
                    Log.Write($"  small room at px ({mid.X},{mid.Y}), {room.Count} px: merged into the room next to it (opened {best.Value.Count} wall px, closed {doors} door px)");
                }
                else
                {
                    foreach (Point p in room) cls[p.X, p.Y] = Wall;
                    filled.Add(room[0]);
                    Log.Write($"  small room at px ({mid.X},{mid.Y}), {room.Count} px: no room shares a wall with it, filled with rock");
                }
                changed = true;
            }
            return changed;
        }

        /// <summary>
        /// A block filled with rock (a small standalone room and its walls) is joined, across the corridor between
        /// them, to another filled block (making one new room) or else to the nearest room (making that room bigger).
        /// The corridor between them is built over; corridors of the central cross are never built over.
        /// </summary>
        private static void ReuseFilledBlocks(char[,] cls, int w, int h, List<Point> filled)
        {
            var blocks = new List<HashSet<Point>>();
            foreach (Point seed in filled)
            {
                var block = WallComponent(cls, w, h, seed);
                if (block.Count > 4000) { Log.Write($"  filled block at px ({seed.X},{seed.Y}) touches other walls, left as rock"); continue; }
                blocks.Add(block);
            }
            var used = new bool[blocks.Count];
            // Two filled blocks facing each other across a corridor become one new room.
            for (int i = 0; i < blocks.Count; i++)
                for (int j = 0; j < blocks.Count && !used[i]; j++)
                {
                    if (i == j || used[j]) continue;
                    var crossed = Across(cls, w, h, blocks[i], q => blocks[j].Contains(q), out int lines);
                    if (lines < 10 || !OffCross(crossed, w, h)) continue;
                    var u = new HashSet<Point>(blocks[i]); u.UnionWith(blocks[j]); AddCorridor(cls, u, Bounds(crossed));
                    Rebuild(cls, w, h, u, null);
                    used[i] = used[j] = true;
                    Log.Write($"  filled blocks at {Mid(blocks[i])} and {Mid(blocks[j])} joined into a new room (corridor built over: {Bounds(crossed)})");
                }
            // Any other filled block joins the room it faces along the longest stretch.
            for (int i = 0; i < blocks.Count; i++)
            {
                if (used[i]) continue;
                FindRooms(cls, w, h, out int[,] comp, out var rooms);
                List<Point> best = null; HashSet<Point> bestCrossed = null; int bestLines = 0;
                foreach (var room in rooms)
                {
                    int id = comp[room[0].X, room[0].Y];
                    var crossed = Across(cls, w, h, blocks[i], q => comp[q.X, q.Y] == id, out int lines);
                    if (lines > bestLines && OffCross(crossed, w, h)) { bestLines = lines; best = room; bestCrossed = crossed; }
                }
                if (best == null || bestLines < 10) { Log.Write($"  filled block at {Mid(blocks[i])}: no room close enough, left as rock"); continue; }
                var u = new HashSet<Point>(blocks[i]); AddCorridor(cls, u, Bounds(bestCrossed));
                Rebuild(cls, w, h, u, best);
                Log.Write($"  filled block at {Mid(blocks[i])} joined to the room at {Mid(best)} ({bestLines} lines, corridor built over: {Bounds(bestCrossed)})");
            }
        }

        /// <summary>
        /// Scans straight out of the block's edge in 4 directions: across at most 12 px of corridor, then at most
        /// 3 px of wall (or none, at a door), to a pixel the target accepts. Returns the corridor pixels crossed by
        /// the scan lines that reach the target, and how many lines did.
        /// </summary>
        private static HashSet<Point> Across(char[,] cls, int w, int h, HashSet<Point> block, Func<Point, bool> target, out int lines)
        {
            var crossed = new HashSet<Point>();
            var dirs = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
            lines = 0;
            foreach (Point p in block)
                foreach (Point d in dirs)
                {
                    var q = new Point(p.X + d.X, p.Y + d.Y);
                    if (!In(q, w, h) || cls[q.X, q.Y] != Corridor) continue;
                    var cor = new List<Point>();
                    while (In(q, w, h) && cls[q.X, q.Y] == Corridor && cor.Count <= 12) { cor.Add(q); q = new Point(q.X + d.X, q.Y + d.Y); }
                    if (cor.Count > 12) continue;
                    int walls = 0;
                    while (In(q, w, h) && cls[q.X, q.Y] == Wall && walls <= 3 && !target(q)) { walls++; q = new Point(q.X + d.X, q.Y + d.Y); }
                    if (walls > 3 || !In(q, w, h) || !target(q)) continue;
                    crossed.UnionWith(cor);
                    lines++;
                }
            return crossed;
        }

        private static bool OffCross(HashSet<Point> crossed, int w, int h)
        {
            if (crossed.Count == 0) return false;
            Rectangle r = Bounds(crossed);
            return !r.IntersectsWith(new Rectangle(w / 2 - 8, 0, 16, h)) && !r.IntersectsWith(new Rectangle(0, h / 2 - 8, w, 16));
        }

        /// <summary>Adds the corridor pixels inside the box (never other rooms or their walls).</summary>
        private static void AddCorridor(char[,] cls, HashSet<Point> set, Rectangle r)
        {
            for (int x = r.Left; x < r.Right; x++)
                for (int y = r.Top; y < r.Bottom; y++)
                    if (cls[x, y] == Corridor) set.Add(new Point(x, y));
        }
        /// <summary>
        /// Turns the region into room, walls its outside (2 px wherever it meets corridor) and, for a room it grows,
        /// opens that room's wall where the region touches it.
        /// </summary>
        private static void Rebuild(char[,] cls, int w, int h, HashSet<Point> region, List<Point> grows)
        {
            foreach (Point p in region) cls[p.X, p.Y] = Room;
            if (grows != null)
            {
                var roomSet = new HashSet<Point>(grows);
                var dirs = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
                foreach (Point p in region)
                    foreach (Point d in dirs)
                    {
                        var wall = new List<Point>();
                        for (int k = 1; k <= 3; k++)
                        {
                            var q = new Point(p.X + d.X * k, p.Y + d.Y * k);
                            if (!In(q, w, h) || region.Contains(q)) break;
                            if (cls[q.X, q.Y] == Wall) { wall.Add(q); continue; }
                            if (roomSet.Contains(q)) foreach (Point x in wall) cls[x.X, x.Y] = Room;
                            break;
                        }
                    }
            }
            int[,] toCorridor = DistanceTo(cls, w, h, Corridor);
            foreach (Point p in region)
                if (toCorridor[p.X, p.Y] <= 2) cls[p.X, p.Y] = Wall;
        }

        /// <summary>Rooms (ids in cellRoom) that no 4-connected walk over non-mountain cells from the map centre reaches.</summary>
        private static List<int> UnreachableRooms(DXLevel level, ZXMapLayerObjectType[,] objects, int[,] cellRoom, int roomCount)
        {
            int n = level.NCells;
            var seen = new bool[n, n];
            var queue = new Queue<Point>();
            var start = new Point(n / 2, n / 2);
            seen[start.X, start.Y] = true; queue.Enqueue(start);
            var reached = new bool[roomCount + 1];
            while (queue.Count > 0)
            {
                Point p = queue.Dequeue();
                if (cellRoom[p.X, p.Y] > 0) reached[cellRoom[p.X, p.Y]] = true;
                foreach (Point q in Neighbours4(p))
                {
                    if (q.X < 0 || q.Y < 0 || q.X >= n || q.Y >= n || seen[q.X, q.Y]) continue;
                    if (!level.IsCellInPlayableArea(q.X, q.Y) || objects[q.X, q.Y] == ZXMapLayerObjectType.Mountain) continue;
                    seen[q.X, q.Y] = true; queue.Enqueue(q);
                }
            }
            var cut = new List<int>();
            for (int id = 1; id <= roomCount; id++) if (!reached[id]) cut.Add(id);
            return cut;
        }

        /// <summary>Cuts a 5 px door through the room's wall (up to 4 px thick) on the side nearest the middle.</summary>
        private static void ForceDoor(char[,] cls, List<Point> room, int w, int h)
        {
            var dirs = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
            Point bestP = Point.Empty, bestD = Point.Empty; int bestK = 0; double bestScore = double.MaxValue;
            foreach (Point p in room)
                foreach (Point d in dirs)
                {
                    var side = new Point(d.Y, d.X);
                    int depth = -1;
                    bool ok = true;
                    for (int s = -2; s <= 2 && ok; s++)
                    {
                        int x0 = p.X + side.X * s, y0 = p.Y + side.Y * s;
                        if (!In(new Point(x0, y0), w, h) || cls[x0, y0] != Room) { ok = false; break; }
                        int k = 1;
                        while (k <= 4 && In(new Point(x0 + d.X * k, y0 + d.Y * k), w, h) && cls[x0 + d.X * k, y0 + d.Y * k] == Wall) k++;
                        ok = k > 1 && k <= 4 && In(new Point(x0 + d.X * k, y0 + d.Y * k), w, h) && cls[x0 + d.X * k, y0 + d.Y * k] == Corridor;
                        if (ok) depth = Math.Max(depth, k);
                    }
                    if (!ok) continue;
                    double cx = p.X + d.X * depth - w / 2.0, cy = p.Y + d.Y * depth - h / 2.0, score = cx * cx + cy * cy;
                    if (score < bestScore) { bestScore = score; bestP = p; bestD = d; bestK = depth; }
                }
            if (bestScore == double.MaxValue) { Log.Write($"  room at {Mid(room)} is cut off and no wall can take a door"); return; }
            var sd = new Point(bestD.Y, bestD.X);
            for (int s = -2; s <= 2; s++)
                for (int k = 1; k < bestK; k++)
                {
                    int x = bestP.X + sd.X * s + bestD.X * k, y = bestP.Y + sd.Y * s + bestD.Y * k;
                    if (cls[x, y] == Wall) cls[x, y] = Room;
                }
            Log.Write($"  room at {Mid(room)} was cut off: door cut at px ({bestP.X + bestD.X * bestK},{bestP.Y + bestD.Y * bestK})");
        }

        /// <summary>
        /// Every room needs a real way in. Openings narrower than 3 px (cracks left over from merging) do not count:
        /// they are walled up, and a room without a real door gets a 5 px one on the side nearest the middle.
        /// </summary>
        private static bool EnsureDoors(char[,] cls, List<List<Point>> rooms, int w, int h)
        {
            bool changed = false;
            foreach (var room in rooms)
            {
                var doorPx = room.Where(p => Neighbours4(p).Any(q => In(q, w, h) && cls[q.X, q.Y] == Corridor)).ToList();
                if (doorPx.Count >= 3) continue;
                foreach (Point p in doorPx) cls[p.X, p.Y] = Wall;
                Log.Write($"  room at {Mid(room)} has no real door ({doorPx.Count} px opening walled up)");
                ForceDoor(cls, room.Except(doorPx).ToList(), w, h);
                changed = true;
            }
            return changed;
        }
        private static HashSet<Point> WallComponent(char[,] cls, int w, int h, Point seed)
        {
            var set = new HashSet<Point> { seed };
            var stack = new Stack<Point>(); stack.Push(seed);
            while (stack.Count > 0 && set.Count <= 4000)
                foreach (Point q in Neighbours4(stack.Pop()))
                    if (In(q, w, h) && cls[q.X, q.Y] == Wall && set.Add(q)) stack.Push(q);
            return set;
        }

        private static Rectangle Bounds(IEnumerable<Point> pts)
        {
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            foreach (Point p in pts) { x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); }
            return Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1);
        }

        private static string Mid(IEnumerable<Point> pts) => $"px ({(int)pts.Average(p => p.X)},{(int)pts.Average(p => p.Y)})";

        /// <summary>Chessboard distance from each pixel to the nearest pixel of the given class.</summary>
        private static int[,] DistanceTo(char[,] cls, int w, int h, char target)
        {
            var d = new int[w, h];
            var queue = new Queue<Point>();
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (cls[x, y] == target) { d[x, y] = 0; queue.Enqueue(new Point(x, y)); } else d[x, y] = int.MaxValue;
            while (queue.Count > 0)
            {
                Point p = queue.Dequeue();
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int qx = p.X + dx, qy = p.Y + dy;
                        if (qx < 0 || qy < 0 || qx >= w || qy >= h || d[qx, qy] <= d[p.X, p.Y] + 1) continue;
                        d[qx, qy] = d[p.X, p.Y] + 1; queue.Enqueue(new Point(qx, qy));
                    }
            }
            return d;
        }

        /// <summary>
        /// Hand edits for a layout picture, in PICTURE.edits.txt (picture pixels, corners inclusive):
        ///   open X1 Y1 X2 Y2    walls in the box become room (take a wall down)
        ///   close X1 Y1 X2 Y2   room in the box becomes wall (wall a door up)
        /// </summary>
        private static void ApplyEdits(string file, char[,] cls, int w, int h)
        {
            if (!File.Exists(file)) return;
            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] a = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (a.Length < 5) { Log.Write("  edit ignored: " + line); continue; }
                int x1 = int.Parse(a[1]), y1 = int.Parse(a[2]), x2 = int.Parse(a[3]), y2 = int.Parse(a[4]);
                char from = a[0] == "open" ? Wall : Room, to = a[0] == "open" ? Room : Wall;
                if (a[0] != "open" && a[0] != "close") { Log.Write("  edit ignored: " + line); continue; }
                int n = 0;
                for (int x = Math.Max(0, x1); x <= Math.Min(w - 1, x2); x++)
                    for (int y = Math.Max(0, y1); y <= Math.Min(h - 1, y2); y++)
                        if (cls[x, y] == from) { cls[x, y] = to; n++; }
                Log.Write($"  edit '{line}': {n} px");
            }
        }

        private static char Classify(Color c)
        {
            int lum = (c.R + c.G + c.B) / 3;
            if (lum > 90) return Wall;
            if (c.G > c.R + 40 && c.G > c.B + 30) return Corridor; // green markers
            if (c.B >= c.R + 8) return Corridor;
            return Room;
        }

        private static List<Point> Flood(char[,] cls, int[,] comp, int sx, int sy, int id)
        {
            int w = cls.GetLength(0), h = cls.GetLength(1);
            var list = new List<Point>();
            var stack = new Stack<Point>();
            stack.Push(new Point(sx, sy)); comp[sx, sy] = id;
            while (stack.Count > 0)
            {
                Point p = stack.Pop(); list.Add(p);
                foreach (Point q in Neighbours4(p))
                {
                    if (!In(q, w, h) || cls[q.X, q.Y] != Room || comp[q.X, q.Y] != 0) continue;
                    comp[q.X, q.Y] = id; stack.Push(q);
                }
            }
            return list;
        }

        /// <summary>Chessboard distance from each room pixel to the nearest pixel that is not room.</summary>
        private static int[,] DistanceToNonRoom(char[,] cls, int w, int h)
        {
            var d = new int[w, h];
            var queue = new Queue<Point>();
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (cls[x, y] != Room) { d[x, y] = 0; queue.Enqueue(new Point(x, y)); } else d[x, y] = int.MaxValue;
            while (queue.Count > 0)
            {
                Point p = queue.Dequeue();
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int qx = p.X + dx, qy = p.Y + dy;
                        if (qx < 0 || qy < 0 || qx >= w || qy >= h || d[qx, qy] <= d[p.X, p.Y] + 1) continue;
                        d[qx, qy] = d[p.X, p.Y] + 1; queue.Enqueue(new Point(qx, qy));
                    }
            }
            return d;
        }

        private static void WriteDebug(string path, char[,] cls, int[,] comp, int w, int h)
        {
            try
            {
                using (var bmp = new Bitmap(w, h))
                {
                    for (int x = 0; x < w; x++)
                        for (int y = 0; y < h; y++)
                        {
                            Color c = cls[x, y] == Wall ? Color.FromArgb(150, 140, 120) : cls[x, y] == Corridor ? Color.FromArgb(30, 40, 80)
                                : Color.FromArgb(40 + comp[x, y] * 47 % 200, 60 + comp[x, y] * 89 % 180, 40 + comp[x, y] * 131 % 200);
                            bmp.SetPixel(x, y, c);
                        }
                    bmp.Save(Path.ChangeExtension(path, ".debug.png"), ImageFormat.Png);
                }
            }
            catch (Exception ex) { Log.Write("  debug picture: " + ex.Message); }
        }

        private static IEnumerable<Point> Neighbours4(Point p)
        {
            yield return new Point(p.X + 1, p.Y); yield return new Point(p.X - 1, p.Y);
            yield return new Point(p.X, p.Y + 1); yield return new Point(p.X, p.Y - 1);
        }

        private static bool In(Point p, int w, int h) => p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h;
        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;
    }
}
