using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using TABMultiplayer.Determinism;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Replays (phase E). Every session game is recorded on every PC into Mods\TABMultiplayer\replays\&lt;date&gt;-&lt;name&gt;:
    /// replay.txt holds the start (the new map's settings with its seed, or the save, copied next to it), the players
    /// and their settlements, and every order as lockstep applied it (boundary tick, player, sequence, order). Lockstep
    /// makes the game a function of its start and its orders, so playing them back gives the same game.
    ///
    /// Playback: ini PlayReplay = the replay's folder name (or full path). From the main menu the game loads the same
    /// start as a one-PC session, as a spectator (the whole map visible), and lockstep applies the recorded orders at
    /// their ticks; own orders are ignored. Same mod build needed (the header says which one recorded it).
    /// </summary>
    internal static class Replay
    {
        public const string FileName = "replay.txt";
        private const int KeepReplays = 30;
        private static readonly object Gate = new object();
        private static StreamWriter _writer;
        private static string _dir;
        /// <summary>The folder of the last game recorded (also after it ended): for the game zip.</summary>
        public static string LastDir { get; private set; }
        private static int _orders;

        public static string RootFolder => Path.Combine(ModEntry.DataPath, "replays");

        // ================= recording =================

        /// <summary>A session game started (also after a resync): a new replay.</summary>
        public static void BeginRecording(string start, string saveName, IReadOnlyList<int> players, string settlements, string saveFolder)
        {
            if (Playing) return;
            EndRecording();
            try
            {
                string label = new string((saveName ?? "game").Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
                string dir = Path.Combine(RootFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + label
                                                       + (Instance.Id > 1 ? "-i" + Instance.Id : "")); // test windows share the folder
                Directory.CreateDirectory(dir);
                if (!start.StartsWith("NEW:", StringComparison.Ordinal))
                    foreach (string ext in new[] { ".zxsav", ".zxcheck", Settlements.Settlements.SidecarExtension })
                    {
                        string from = Path.Combine(saveFolder, saveName + ext);
                        if (File.Exists(from)) File.Copy(from, Path.Combine(dir, saveName + ext), true);
                    }
                var w = new StreamWriter(Path.Combine(dir, FileName), false) { AutoFlush = true };
                // Format 2 (2026-12-04): orders run after the start-frame queue. Format 1: before it (old builds, TestOldOrderPlacement).
                w.WriteLine("format=" + (Determinism.DeterministicClock.OldOrderPlacement ? "1" : "2"));
                w.WriteLine("build=" + BuildInfo.Id);
                w.WriteLine("start=" + start);
                w.WriteLine("save=" + (saveName ?? ""));
                w.WriteLine("players=" + string.Join(",", players));
                w.WriteLine("settlements=" + (settlements ?? ""));
                w.WriteLine("options=" + Session.OptionsText()); // debug logs, resource multiplier (simulation)
                foreach (int p in players)
                {
                    Session.Slot s = Session.Slots[p - 1];
                    w.WriteLine("slot=" + p + "," + s.Color + "," + (s.Name ?? "").Replace(",", " "));
                }
                w.WriteLine("orders:");
                lock (Gate) { _writer = w; _dir = dir; _orders = 0; }
                LastDir = dir;
                Log.Info("Replay: recording this game into " + dir);
                if (Instance.Id <= 1) Prune(); // test windows share the folder: one of them tidies up
            }
            catch (Exception ex) { Log.Error("Replay: could not start recording", ex); }
        }

        /// <summary>Lockstep applies an order (every PC, the same list): one line of the replay.</summary>
        public static void RecordOrder(long boundary, int player, int seq, InputCapture.InputEvent ev)
        {
            if (Playing) return;
            lock (Gate)
            {
                if (_writer == null) return;
                try
                {
                    _writer.WriteLine(boundary.ToString(CultureInfo.InvariantCulture) + "\t" + player + "\t" + seq + "\t" + ev.Serialize());
                    _orders++;
                }
                catch (Exception ex) { Log.Error("Replay: write failed", ex); _writer = null; }
            }
        }

        public static void EndRecording()
        {
            lock (Gate)
            {
                if (_writer == null) return;
                try { _writer.Dispose(); } catch { }
                Log.Info("Replay: " + _orders + " order(s) recorded in " + _dir);
                _writer = null;
            }
        }

        private static void Prune()
        {
            try
            {
                foreach (DirectoryInfo d in new DirectoryInfo(RootFolder).GetDirectories().OrderByDescending(d => d.Name).Skip(KeepReplays))
                    d.Delete(true);
            }
            catch (Exception ex) { Log.Error("Replay: could not remove old replays", ex); }
        }

        // ================= playback =================

        public static bool Playing { get; private set; }

        /// <summary>
        /// The replay being played was recorded with the old frame order (format 1: orders before the start-frame queue,
        /// see DeterministicClock.OldOrderPlacement), so it plays with that order too.
        /// </summary>
        public static bool OldFrameOrder { get; private set; }

        /// <summary>The ini asks for a replay (tests: AutoRun waits for it instead of loading its own save).</summary>
        public static bool Wanted
        {
            get { try { return !string.IsNullOrWhiteSpace(Config.Load(ModEntry.DataPath).PlayReplay); } catch { return false; } }
        }
        private static bool _tried;
        private static readonly Stopwatch OnMenu = new Stopwatch();
        private static List<(long Boundary, int Player, int Seq, InputCapture.InputEvent Event)> _toPlay;

        /// <summary>Main thread, every frame: start the ini's PlayReplay once the main menu is up.</summary>
        public static void Frame()
        {
            if (_tried) return;
            string want = "";
            try { want = Config.Load(ModEntry.DataPath).PlayReplay; } catch { }
            if (string.IsNullOrWhiteSpace(want)) { _tried = true; return; }
            ZXGame zx = ZXGame.get_Current();
            bool menu = zx?.CurrentGameSystem is ZXSystem_StartScreen && !zx.ChangingScene && !zx.IsLoading;
            if (!menu) { OnMenu.Reset(); return; }
            if (!OnMenu.IsRunning) OnMenu.Start();
            if (OnMenu.Elapsed.TotalSeconds < 2) return;
            _tried = true;
            string dir = FromZip(want.Trim()) ?? (Path.IsPathRooted(want) ? want : Path.Combine(RootFolder, want.Trim()));
            try { Start(dir); }
            catch (Exception ex) { Log.Error("Replay: could not play " + dir, ex); Playing = false; }
        }

        /// <summary>
        /// PlayReplay may also name a game zip (GameZip; user, 2026-12-02: play a friend's game again): a full path, or a file in
        /// game-zips, with or without ".zip". Its replay is unpacked to replays\zip-&lt;name&gt; and played from there. Null: no zip.
        /// </summary>
        private static string FromZip(string want)
        {
            string zip = null;
            foreach (string candidate in new[] { want, want + ".zip", Path.Combine(GameZip.Folder, want), Path.Combine(GameZip.Folder, want + ".zip") })
            {
                if (candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate)) { zip = candidate; break; }
            }
            if (zip == null) return null;
            string dir = Path.Combine(RootFolder, "zip-" + Path.GetFileNameWithoutExtension(zip));
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.OpenRead(zip))
            {
                foreach (System.IO.Compression.ZipArchiveEntry entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith("replay/", StringComparison.Ordinal) || entry.Name.Length == 0) continue;
                    string target = Path.Combine(dir, entry.FullName.Substring("replay/".Length).Replace('/', Path.DirectorySeparatorChar));
                    if (!Path.GetFullPath(target).StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) continue; // no paths outside
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (Stream from = entry.Open())
                    using (Stream to = File.Create(target)) from.CopyTo(to);
                }
            }
            Log.Info("Replay: unpacked the replay of " + zip + " into " + dir);
            return dir;
        }

        private static void Start(string dir)
        {
            string file = Path.Combine(dir, FileName);
            if (!File.Exists(file)) { Log.Error("Replay: " + file + " not found"); return; }
            var header = new Dictionary<string, string>();
            var slots = new List<(int Player, int Color, string Name)>();
            var orders = new List<(long, int, int, InputCapture.InputEvent)>();
            var hashes = new Dictionary<long, (string, string, string)>();
            bool inOrders = false;
            foreach (string line in File.ReadAllLines(file))
            {
                if (inOrders)
                {
                    if (line.StartsWith("H	", StringComparison.Ordinal))
                    {
                        string[] hf = line.Split(new[] { '	' }, 5);
                        if (hf.Length >= 3) hashes[long.Parse(hf[1], CultureInfo.InvariantCulture)] = (hf[2], hf.Length > 3 ? hf[3] : "", hf.Length > 4 ? hf[4] : "");
                        continue;
                    }
                    string[] f = line.Split(new[] { '\t' }, 4);
                    if (f.Length < 4) continue;
                    orders.Add((long.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[1], CultureInfo.InvariantCulture),
                                int.Parse(f[2], CultureInfo.InvariantCulture), InputCapture.InputEvent.Parse(f[3])));
                    continue;
                }
                if (line == "orders:") { inOrders = true; continue; }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq), value = line.Substring(eq + 1);
                if (key == "slot")
                {
                    string[] f = value.Split(new[] { ',' }, 3);
                    slots.Add((int.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[1], CultureInfo.InvariantCulture), f.Length > 2 ? f[2] : ""));
                }
                else header[key] = value;
            }
            string start = header.TryGetValue("start", out string st) ? st : "";
            string save = header.TryGetValue("save", out string sv) ? sv : "";
            List<int> players = (header.TryGetValue("players", out string pl) ? pl : "1").Split(',').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToList();
            string settlements = header.TryGetValue("settlements", out string se) ? se : "";
            if (header.TryGetValue("options", out string options)) Session.ApplyOptionsText(options); else Session.ApplyOptionsText("0,1");
            OldFrameOrder = !header.TryGetValue("format", out string format) || format.Trim() == "1";
            if (OldFrameOrder) Log.Info("Replay: recorded with the old frame order (format " + (format ?? "none") + "): orders run before the start-frame queue in this playback");
            if (header.TryGetValue("build", out string build) && build != BuildInfo.Id)
                Log.Info("Replay: recorded with mod build " + build + ", this is " + BuildInfo.Id + "; it may play differently");
            if (!start.StartsWith("NEW:", StringComparison.Ordinal))
            {
                // A save: load it like a client loads the host's save (the session save folder).
                string folder = Session.SessionSaveFolder();
                Directory.CreateDirectory(folder);
                foreach (string ext in new[] { ".zxsav", ".zxcheck", Settlements.Settlements.SidecarExtension })
                {
                    string from = Path.Combine(dir, save + ext);
                    if (File.Exists(from)) File.Copy(from, Path.Combine(folder, save + ext), true);
                }
            }
            Log.Info("Replay: playing " + dir + ": " + orders.Count + " order(s) of players " + string.Join(",", players) + (settlements.Length > 0 ? " (" + settlements + ")" : "")
                     + ", up to tick " + (orders.Count > 0 ? orders.Max(o => o.Item1) : 0));
            Session.BeginReplay(start, players, settlements, slots); // leaves any lobby first (that ends a playback)
            _toPlay = orders;
            Config cfg = Config.Load(ModEntry.DataPath);
            _hashes = hashes;
            _lastHashTick = hashes.Count > 0 ? hashes.Keys.Max() : 0;
            _checked = _desyncs = 0;
            _verified = false;
            _verify = cfg.VerifyDeterminism;
            _fastForward = cfg.FastForwardSpeed;
            Log.Info("Replay: " + hashes.Count + " recorded state hash(es) up to tick " + _lastHashTick + (_verify && hashes.Count > 0 ? ", verifying" : ", not verifying") + ", fast forward x" + _fastForward);
            Playing = true; // before the level loads: the save comes from the session folder, lockstep runs alone
        }

        /// <summary>The replay's lockstep started (level loaded): hand it every order at its boundary.</summary>
        public static void Inject()
        {
            if (!Playing || _toPlay == null) return;
            foreach (var o in _toPlay) Lockstep.AddReplayOrder(o.Boundary, o.Player, o.Seq, o.Event);
            Log.Info("Replay: " + _toPlay.Count + " order(s) scheduled");
        }


        // ================= state hashes: recording and verifying (fast regression tests on one PC) =================

        /// <summary>Lockstep should compute its state hash: this game is recorded, or a playback verifies it.</summary>
        public static bool WantsHashes
        {
            get { lock (Gate) return _writer != null || (Playing && _verify && _hashes != null && _hashes.Count > 0); }
        }

        /// <summary>Playback: ticks per drawn frame (ini FastForwardSpeed; 1 when not playing).</summary>
        public static int FastForward => Playing ? _fastForward : 1;

        private static Dictionary<long, (string Hash, string Header, string Templates)> _hashes;
        private static long _lastHashTick;
        private static int _checked, _desyncs;
        private static bool _verify = true, _verified;
        private static int _fastForward = 1;

        /// <summary>
        /// Every state hash (every 30 ticks, logic thread): recording writes it into replay.txt, also with debug logs off,
        /// with the seeded draw counters, the stocks and a hash per entity type; playback compares it.
        /// </summary>
        public static void OnHash(long tick, ulong hash, string header, string templates)
        {
            string h = hash.ToString("x16");
            if (!Playing)
            {
                lock (Gate)
                {
                    if (_writer == null) return;
                    try { _writer.WriteLine("H\t" + tick.ToString(CultureInfo.InvariantCulture) + "\t" + h + "\t" + header + "\t" + templates); }
                    catch (Exception ex) { Log.Error("Replay: write failed", ex); _writer = null; }
                }
                return;
            }
            if (!_verify || _hashes == null || _desyncs > 0 || !_hashes.TryGetValue(tick, out var want)) return;
            _checked++;
            if (want.Hash == h)
            {
                if (tick >= _lastHashTick && !_verified)
                {
                    _verified = true;
                    Log.Info("REPLAY VERIFIED: 0 DESYNCS (" + _checked + " state hashes compared, up to tick " + tick + ")");
                    Session.Post(() => ShowOnScreen("Replay verified: 0 desyncs (" + _checked + " hashes, tick " + tick + ")", System.Drawing.Color.LightGreen));
                }
                return;
            }
            _desyncs++;
            var sb = new System.Text.StringBuilder();
            sb.Append("REPLAY DESYNC AT TICK ").Append(tick).Append(" (hash ").Append(h).Append(", recorded ").Append(want.Hash).Append(')');
            if (want.Header != header) sb.Append("\n  draws/stocks now:      ").Append(header).Append("\n  draws/stocks recorded: ").Append(want.Header);
            Dictionary<string, string> Parse(string s) => (s ?? "").Split(';').Where(x => x.Contains("=")).ToDictionary(x => x.Substring(0, x.IndexOf('=')), x => x.Substring(x.IndexOf('=') + 1));
            var now = Parse(templates);
            var rec = Parse(want.Templates);
            foreach (string t in now.Keys.Union(rec.Keys).OrderBy(x => x, StringComparer.Ordinal))
            {
                now.TryGetValue(t, out string a);
                rec.TryGetValue(t, out string b);
                if (a != b) sb.Append("\n  entity type ").Append(t).Append(": now ").Append(a ?? "none").Append(", recorded ").Append(b ?? "none").Append(" (count:hash)");
            }
            sb.Append("\n  this playback's rows of that tick: runs/desync-...-tick").Append(tick).Append("-p1.txt (diff with the original game's desync files to find the object)");
            Log.Error(sb.ToString());
            Lockstep.WriteDetailNow(tick);
            Session.Post(() =>
            {
                try { PauseVote.SetPausedDirect(DXGame.Current, true); } catch { }
                ShowOnScreen("REPLAY DESYNC AT TICK " + tick + " (details in TheyHunger.log)", System.Drawing.Color.OrangeRed);
            });
        }

        private static void ShowOnScreen(string text, System.Drawing.Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 30000); } catch { }
        }

        /// <summary>The replay's game ended (back to the menu).</summary>
        public static void Stop()
        {
            if (!Playing) return;
            if (_verify && _hashes != null && _hashes.Count > 0 && !_verified && _desyncs == 0)
                Log.Info("REPLAY ENDED EARLY: " + _checked + " state hashes compared, 0 desyncs; the recording goes on to tick " + _lastHashTick);
            Playing = false;
            _toPlay = null;
            Log.Info("Replay: playback ended");
        }
    }
}
