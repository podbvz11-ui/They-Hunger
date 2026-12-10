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

            FindRooms(cls, w, h, out int[,] comp, out List<List<Point>> rooms);
            if (minRoom > 0 && FixSmallRooms(cls, comp, rooms, w, h, minRoom))
                FindRooms(cls, w, h, out comp, out rooms);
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
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                {
                    if (!level.IsCellInPlayableArea(x, y)) continue;
                    PointF s = DXWorldGrid.ScenePointFromWorldCell(x, y, n);
                    int px = (int)Math.Floor(border + (s.X - bx) / scale), py = (int)Math.Floor(border + (s.Y - by) / scale);
                    char c = px < 0 || py < 0 || px >= w || py >= h ? Wall : cls[px, py];
                    if (c == Wall) { objects[x, y] = ZXMapLayerObjectType.Mountain; walls++; }
                    else if (c == Room) { terrain[x, y] = ZXMapLayerTerrainType.Grass; roomCells++; }
                }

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
        private static bool FixSmallRooms(char[,] cls, int[,] comp, List<List<Point>> rooms, int w, int h, int minPx)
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
                    Log.Write($"  small room at px ({mid.X},{mid.Y}), {room.Count} px: no room shares a wall with it, filled with rock");
                }
                changed = true;
            }
            return changed;
        }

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
