using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using TABMultiplayer.Net;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Lobby map preview (phase B): the map as the diamond it is on screen, with a dot in each settlement's colour where
    /// it starts. A new map: the start layout of the chosen mode (versus corners, co-op around the middle, one
    /// settlement in the middle); the real map turns it by its seed, so the preview says so. A save of a settlement game:
    /// the starts from its settlement file. Drawing the real terrain would mean generating the map in the menu (seconds,
    /// and the generator's random state), so this shows the layout only. UI only.
    /// </summary>
    internal static class MapPreview
    {
        private static DXObject _parent;
        private static RectangleF _area, _hostArea, _clientArea;
        private static DXTextObject _caption;
        private static readonly List<DXObject> Drawn = new List<DXObject>();
        private static string _key = "";

        /// <summary>The host's area (next to the save list) and a client's (where the host has its buttons and list).</summary>
        public static void Create(DXObject parent, RectangleF hostArea, RectangleF clientArea)
        {
            _parent = parent;
            _hostArea = hostArea;
            _clientArea = clientArea;
            _area = hostArea;
            _key = "";
            Drawn.Clear();
            _caption = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopCenter),
                Text = " ",
            };
            _caption.Width = hostArea.Width;
            _caption.SetHeightAutomatically();
            _caption.Location = hostArea.Location;
            parent.AddObject(_caption);
        }

        /// <summary>Called by the lobby's refresh: redraw when the mode, players or map changed.</summary>
        public static void Update(bool visible, bool host)
        {
            if (_parent == null || _caption == null) return;
            try
            {
                var starts = new List<(Point Cell, Color Color, int Settlement)>();
                int cells = 256;
                string caption = "";
                if (visible) Compute(starts, ref cells, ref caption);
                string key = visible + "|" + host + "|" + cells + "|" + caption + "|" + string.Join(";", starts.Select(s => s.Cell + "," + s.Color.ToArgb() + "," + s.Settlement));
                if (key == _key) return;
                _key = key;
                foreach (DXObject o in Drawn) { try { o.RemoveFromScene(); } catch { } }
                Drawn.Clear();
                _area = host ? _hostArea : _clientArea;
                _caption.Width = _area.Width;
                _caption.Text = visible && caption.Length > 0 ? caption : " ";
                _caption.SetHeightAutomatically();
                _caption.Location = _area.Location;
                if (!visible || caption.Length == 0) return;
                Draw(starts, cells);
            }
            catch (Exception ex) { Log.Error("MapPreview: update failed", ex); }
        }

        private static void Compute(List<(Point, Color, int)> starts, ref int cells, ref string caption)
        {
            // Settlements of the taken slots, renumbered like the game start does (lowest slot first).
            List<Session.Slot> taken = Session.Slots.Where(s => s.Taken).ToList();
            var players = taken.Select(s => s.Player).ToList();
            string spec = Session.SettlementsOn ? Settlements.Settlements.SpecFromLobby(players, p => Session.Slots[p - 1].Team) : "";
            int[] settlementOf = spec.Length == 0 ? players.Select(_ => 1).ToArray() : spec.Split(',').Select(int.Parse).ToArray();
            int n = settlementOf.Length == 0 ? 1 : settlementOf.Max();
            Color ColorOf(int s)
            {
                for (int i = 0; i < players.Count; i++)
                    if (settlementOf[i] == s) return MultiplayerMenu.SlotColor(Session.Slots[players[i] - 1].Color);
                return Color.White;
            }
            bool versus = Session.Kind == Session.GameMode.Versus;
            if (Session.Mode == "newmap")
            {
                int size = Session.MapSettings?.Size ?? -1;
                cells = size >= 0 && size < NewMapGame.Sizes.Length ? NewMapGame.Sizes[size].Cells : n >= 2 ? 512 : 256;
                List<Point> targets = Settlements.ExtraCommandCenters.TargetsFor(n, cells, versus, 0, cells >= 512 ? 72f : cells >= 384 ? 60f : 44f, out _);
                for (int s = 1; s <= n; s++) starts.Add((targets[s - 1], ColorOf(s), s));
                caption = "맵 " + cells + "x" + cells + ": " + (n >= 2 ? (versus ? "모서리에서 시작" : "중앙 주변에서 시작") + "\n(맵 시드에 따라 회전)" : "중앙에서 시작");
                return;
            }
            // A save: its settlement file has the starts (only saves of settlement games have one). Only the host has it.
            if (!Session.IsHost) return;
            string path = Path.Combine(Session.MultiplayerFolder(), (Session.SaveName ?? "") + Settlements.Settlements.SidecarExtension);
            if (string.IsNullOrEmpty(Session.SaveName) || !File.Exists(path))
            {
                caption = string.IsNullOrEmpty(Session.SaveName) ? "" : "정착지 하나를 함께 쓰는 저장:\n보여 줄 시작 배치 없음";
                return;
            }
            foreach (string line in File.ReadAllLines(path))
            {
                string[] f = line.Split(' ');
                if (f.Length != 4 || f[0] != "start" || !int.TryParse(f[1], out int s) || !int.TryParse(f[2], out int x) || !int.TryParse(f[3], out int y)) continue;
                if (x <= 0 && y <= 0) continue;
                starts.Add((new Point(x, y), ColorOf(s), s));
                if (x > 256 || y > 256) cells = 512;
            }
            caption = "저장: 정착지 " + starts.Count + "개";
            if (Session.SaveInfo != null && Session.SaveInfo.Players.Count > 0)
                caption += "\n" + string.Join(", ", Session.SaveInfo.Players.OrderBy(p => p.Settlement).Select(p => p.Settlement + ": " + p.Name));
        }

        private static void Draw(List<(Point Cell, Color Color, int Settlement)> starts, int cells)
        {
            float top = _caption.Bottom + U(10f);
            float h = Math.Min(_area.Bottom - top - U(16f), (_area.Width - U(10f)) / 2f); // the diamond is twice as wide as high
            if (h < U(30f)) return;
            float w = h * 2f, cx = _area.X + _area.Width / 2f;
            // As on screen and on the minimap: the playable map is the rectangle whose corners are the middles of the
            // cell square's sides (isometric: right = +x -y, down = +x +y; the square's own corners are off the map).
            PointF At(float x, float y)
            {
                float across = (x - y) / cells, down = (x + y) / cells - 0.5f; // -0.5..0.5 and 0..1
                return new PointF(cx + across * w, top + down * h);
            }
            Color edge = Color.FromArgb(150, 140, 170, 120);
            int steps = 24;
            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps;
                foreach (PointF p in new[]
                {
                    new PointF(cx - w / 2f + t * w, top), new PointF(cx - w / 2f + t * w, top + h),
                    new PointF(cx - w / 2f, top + t * h), new PointF(cx + w / 2f, top + t * h),
                })
                    Dot(p, U(3f), edge);
            }
            foreach (var (cell, color, settlement) in starts)
            {
                PointF p = At(cell.X, cell.Y);
                Dot(p, U(13f), color);
                var label = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.MiddleCenter),
                    Text = settlement.ToString(),
                };
                label.Width = U(30f);
                label.SetHeightAutomatically();
                label.Location = new PointF(p.X - label.Width / 2f, p.Y + U(8f));
                _parent.AddObject(label);
                Drawn.Add(label);
            }
        }

        private static float U(float v) => v * DXScene.Unit;

        private static void Dot(PointF centre, float size, Color color)
        {
            var o = new DXObject { Image = DXImage.FromColor(color) };
            o.Size = new SizeF(size, size);
            o.Location = new PointF(centre.X - size / 2f, centre.Y - size / 2f);
            _parent.AddObject(o);
            Drawn.Add(o);
        }
    }
}
