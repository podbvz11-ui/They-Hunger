using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using ZX;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// What the host's "Load game" list shows per multiplayer save (user, 2026-12-03: "a Load game button listing the
    /// recent games, how many players and who"). Every save of a session game gets a small text file next to it
    /// (&lt;save&gt;.zxmp: time, mode, colony day, resources, players). Older saves fall back to the settlements sidecar and to
    /// the newest replay of that save. UI only: nothing here reaches the simulation.
    /// </summary>
    internal static class SavedGameInfo
    {
        public const string Extension = ".zxmp";

        public sealed class Info
        {
            public DateTime Saved;
            public string Mode = "";
            public int Day;
            public float Resources = 1f;
            public readonly List<(int Player, int Color, string Name)> Players = new List<(int, int, string)>();

            public string PlayersText => Players.Count == 0 ? "?" : Players.Count + ": " + string.Join(", ", Players.Select(p => p.Name.Length > 0 ? p.Name : "플레이어 " + p.Player));
        }

        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.SaveGame))]
        private static class SavePatch
        {
            [HarmonyPostfix]
            private static void Postfix(string name)
            {
                if (Session.Current != Session.Phase.InGame || string.IsNullOrEmpty(name)) return;
                try
                {
                    string file = DXVision.DXHelper_Path.FixFileName(name) ?? "Game";
                    string path = Path.IsPathRooted(file) ? file : Path.Combine(ZXGame.get_SaveGameFolder(), file);
                    Write(Path.ChangeExtension(path, null) + Extension);
                }
                catch (Exception ex) { Log.Error("SavedGameInfo: could not write the game's info file", ex); }
            }
        }

        private static void Write(string path)
        {
            int day = 0;
            try { day = ZXLevelState.get_Current()?.ColonyDays ?? 0; } catch { }
            var lines = new List<string>
            {
                "saved " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                "mode " + Session.GameModeNames[(int)Session.Kind],
                "day " + day.ToString(CultureInfo.InvariantCulture),
                "resources " + Session.ResourceFactor.ToString("0.##", CultureInfo.InvariantCulture),
            };
            foreach (int p in Session.GamePlayers)
            {
                if (p < 1 || p > Session.Slots.Length) continue;
                Session.Slot s = Session.Slots[p - 1];
                lines.Add("player " + p + " " + s.Color + " " + s.Name);
            }
            File.WriteAllLines(path, lines);
        }

        /// <summary>The info of a save in this folder (never null; fields stay empty when nothing is known).</summary>
        public static Info Read(string folder, string save)
        {
            var info = new Info();
            try
            {
                string zxsav = Path.Combine(folder, save + ".zxsav");
                if (File.Exists(zxsav)) info.Saved = File.GetLastWriteTime(zxsav);
                string own = Path.Combine(folder, save + Extension);
                if (File.Exists(own))
                {
                    foreach (string line in File.ReadAllLines(own))
                    {
                        string[] f = line.Split(new[] { ' ' }, 2);
                        if (f.Length < 2) continue;
                        switch (f[0])
                        {
                            case "mode": info.Mode = f[1]; break;
                            case "day": int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out info.Day); break;
                            case "resources": float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out info.Resources); break;
                            case "player":
                                string[] pf = f[1].Split(new[] { ' ' }, 3);
                                if (pf.Length >= 2 && int.TryParse(pf[0], out int pn) && int.TryParse(pf[1], out int pc))
                                    info.Players.Add((pn, pc, pf.Length > 2 ? pf[2] : ""));
                                break;
                        }
                    }
                    return info;
                }
                FromReplay(save, info); // older saves: the newest recorded game of this save
            }
            catch (Exception ex) { Log.Error("SavedGameInfo: could not read the info of " + save, ex); }
            return info;
        }

        private static void FromReplay(string save, Info info)
        {
            if (!Directory.Exists(Replay.RootFolder)) return;
            foreach (DirectoryInfo dir in new DirectoryInfo(Replay.RootFolder).GetDirectories().OrderByDescending(d => d.Name))
            {
                string file = Path.Combine(dir.FullName, Replay.FileName);
                if (!File.Exists(file)) continue;
                bool match = false;
                string settlements = "";
                var players = new List<(int, int, string)>();
                using (var reader = new StreamReader(file))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null && line != "orders:")
                    {
                        if (line == "save=" + save) match = true;
                        else if (line.StartsWith("settlements=", StringComparison.Ordinal)) settlements = line.Substring(12);
                        else if (line.StartsWith("slot=", StringComparison.Ordinal))
                        {
                            string[] f = line.Substring(5).Split(new[] { ',' }, 3);
                            if (f.Length >= 2 && int.TryParse(f[0], out int p) && int.TryParse(f[1], out int c)) players.Add((p, c, f.Length > 2 ? f[2] : ""));
                        }
                    }
                }
                if (!match) continue;
                info.Players.AddRange(players);
                info.Mode = settlements.StartsWith("versus", StringComparison.Ordinal) ? "Versus" : settlements.StartsWith("coop", StringComparison.Ordinal) ? "Co-op" : "One settlement";
                return;
            }
        }
    }
}
