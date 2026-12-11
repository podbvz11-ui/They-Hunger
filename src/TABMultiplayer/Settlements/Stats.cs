using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Statistics per settlement for the end screen (phase D, "win conditions and an end screen"). Counted from the
    /// simulation, so every PC shows the same numbers; display only (not part of the checksum):
    /// - zombies killed: a zombie's death counts for the settlement whose start is nearest (where it fell);
    /// - units lost, buildings lost: by owner;
    /// - most colonists: the settlement's own _MaxColonists (swapped per settlement by Economy);
    /// - resources sent to allies (Gifts), the day a settlement fell.
    /// The game's own end window (GAME WON / GAME LOST) gets a table with a row per player below its content.
    /// </summary>
    internal static class Stats
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<int, int> ZombiesKilled = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> UnitsLost = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> BuildingsLost = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> Sent = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> FellOnDay = new Dictionary<int, int>();

        /// <summary>The last table (tests and the log).</summary>
        public static string Last { get; private set; } = "";

        public static void Reset()
        {
            lock (Gate)
            {
                ZombiesKilled.Clear(); UnitsLost.Clear(); BuildingsLost.Clear(); Sent.Clear(); FellOnDay.Clear();
                Last = "";
            }
        }

        private static void Add(Dictionary<int, int> d, int s, int n)
        {
            if (s <= 0) return;
            lock (Gate) d[s] = (d.TryGetValue(s, out int v) ? v : 0) + n;
        }

        private static int Get(Dictionary<int, int> d, int s) { lock (Gate) return d.TryGetValue(s, out int v) ? v : 0; }

        public static void OnGift(int from, int amount) => Add(Sent, from, amount);

        public static void OnFallen(int s)
        {
            int day = 0;
            try { day = ZXLevelState.get_Current()?.ColonyDays ?? 0; } catch { }
            lock (Gate) if (!FellOnDay.ContainsKey(s)) FellOnDay[s] = day;
        }

        private static int NearestStart(Point cell)
        {
            int best = 0;
            long bestD = long.MaxValue;
            for (int i = 0; i < Settlements.StartCells.Count; i++)
            {
                Point c = Settlements.StartCells[i];
                long dx = cell.X - c.X, dy = cell.Y - c.Y, d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = i + 1; }
            }
            return best;
        }

        [HarmonyPatch(typeof(ZXLevelState), nameof(ZXLevelState.AddEntityDead))]
        private static class DeadPatch
        {
            [HarmonyPostfix]
            private static void Postfix(DXEntity entity)
            {
                if (!Settlements.Active || entity == null) return;
                try
                {
                    if (entity is Zombie) Add(ZombiesKilled, NearestStart(entity.Cell), 1);
                    else if (entity is Human) Add(UnitsLost, Settlements.OwnerOf(entity), 1);
                    else if (entity is Building) Add(BuildingsLost, Settlements.OwnerOf(entity), 1);
                }
                catch { }
            }
        }

        /// <summary>The table: a row per player (name, settlement, result and the settlement's numbers).</summary>
        private static readonly string[] Headers = { "플레이어", "결과", "처치", "최대 주민", "잃은 유닛", "잃은 건물", "보낸 자원" };
        private static readonly float[] ColumnWidths = { 0.25f, 0.17f, 0.09f, 0.14f, 0.11f, 0.13f, 0.08f }; // of the content width

        /// <summary>A row per player (name and settlement, result, the settlement's numbers); the first row is the header.</summary>
        public static List<string[]> Rows(bool won)
        {
            // They Hunger sends no resources (Gifts is off): its last column is the wall level instead.
            string[] headers = (string[])Headers.Clone();
            if (Founding.Enabled) headers[headers.Length - 1] = "벽 단계";
            var rows = new List<string[]> { headers };
            foreach (Net.Session.Slot slot in Net.Session.Slots.Where(x => x.Taken))
            {
                int s = Settlements.SettlementOfPlayer(slot.Player);
                string result;
                // Versus: the one settlement still standing at the end has won. Co-op: everyone shares the game's result.
                lock (Gate) result = FellOnDay.TryGetValue(s, out int d) ? d + "일째 함락" : Defeat.HasFallen(s) ? "함락" : Settlements.Versus ? "승리" : won ? "생존" : "함락";
                string name = string.IsNullOrWhiteSpace(slot.Name) ? "플레이어 " + slot.Player : slot.Name;
                if (name.Length > 16) name = name.Substring(0, 15) + ".";
                rows.Add(new[]
                {
                    name + " (" + s + ")", result, Get(ZombiesKilled, s).ToString(), Economy.Value(s, "_MaxColonists").ToString(),
                    Get(UnitsLost, s).ToString(), Get(BuildingsLost, s).ToString(), Founding.Enabled ? WallLevels.LevelOf(s).ToString() : Get(Sent, s).ToString(),
                });
            }
            return rows;
        }

        public static string Table(bool won)
        {
            int days = 0;
            try { days = ZXLevelState.get_Current()?.ColonyDays ?? 0; } catch { }
            return (Settlements.Versus ? "Versus" : "Co-op") + ", day " + days + "\n" + string.Join("\n", Rows(won).Select(r => string.Join(" | ", r)));
        }

        private static bool _inEnd;
        private static ZXWindow _window;

        // The game's own numbers in its end window: in a settlement game they mix the local settlement and the whole map,
        // so our table takes their place.
        private static readonly string[] GameStatIds =
        {
            "@MaxPopulationLabel", "@InfectedKilledLabel", "@SoldiersDeadLabel", "@ColonistsInfectedLabel",
            "@MaxPopulationValue", "@InfectedKilledValue", "@SoldiersDeadValue", "@ColonistsInfectedValue",
            "Blood_Stain_A2", "Blood_Stain_A3", "Blood_Stain_A4", "Blood_Stain_A5",
        };

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.EndGameSurvival))]
        private static class EndWindowPatch
        {
            [HarmonyPrefix]
            private static void Prefix() { _inEnd = true; _window = null; }

            [HarmonyPostfix]
            private static void Postfix(bool won)
            {
                _inEnd = false;
                ZXWindow window = _window;
                _window = null;
                if (window == null || !Settlements.Active) return;
                try
                {
                    Last = Table(won);
                    Log.Info("Stats: end of the game (" + (won ? "won" : "lost") + "):\n" + Last);
                    DXObject clip = window.OContent?.Children.FirstOrDefault();
                    DXObject statsLabel = clip?["@StatsLabel"];
                    if (clip == null || statsLabel == null) { Log.Info("Stats: the end window has no stats area; table only in the log"); return; }
                    foreach (string id in GameStatIds) { DXObject o = clip[id]; if (o != null) o.Visible = false; }
                    if (clip["@StatsLabel"] is DXTextObject title) title.Text = "플레이어";
                    List<string[]> rows = Rows(won);
                    float top = statsLabel.Bottom + 4f, left = clip.Width * 0.04f, width = clip.Width * 0.92f, x = left;
                    for (int c = 0; c < Headers.Length; c++)
                    {
                        var t = new DXTextObject
                        {
                            TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, c == 0 ? ContentAlignment.TopLeft : ContentAlignment.TopCenter),
                            Text = string.Join("\n", rows.Select(r => r[c])),
                            MouseClickInteractionEnabled = false,
                        };
                        t.Width = width * ColumnWidths[c];
                        t.SetHeightAutomatically();
                        clip.AddObject(t);
                        t.Location = new PointF(x, top);
                        x += t.Width;
                    }
                }
                catch (Exception ex) { Log.Error("Stats: end table failed", ex); }
            }
        }

        [HarmonyPatch(typeof(ZXWindow), nameof(ZXWindow.Show))]
        private static class WindowShowPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZXWindow __instance) { if (_inEnd) _window = __instance; }
        }
    }
}
