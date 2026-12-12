using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Host: writes what the clients send (LogShipper) to disk as it arrives, one folder per game (user, 2026-12-06: "de andere
    /// PC moet realtime loggen naar de host; logs samenvoegen per game; host schrijft ze weg naar W:", and live, because after
    /// a crash nothing is written at the end of the game).
    ///
    /// Per game, in Mods\TABMultiplayer\client-logs\&lt;date&gt;-game&lt;id&gt;\ (GameZip zips this folder):
    ///  - player&lt;N&gt;-&lt;name&gt;\TABMultiplayer.log and the recording / desync files of each client;
    ///  - merged.log: every client's lines and the host's own lines, in arrival order, each line prefixed with
    ///    "[P&lt;N&gt; &lt;name&gt; t&lt;tick&gt;]", with a header per client batch (host time, client time, clock offset).
    /// The same files also go live to ini LiveLogFolder (empty: &lt;GameZipFolder&gt;\TABMultiplayer-logs, else
    /// W:\TABMultiplayer-logs when W: exists, else no second copy; "off": no second copy). If that folder cannot be written,
    /// the rest of the game stays in the local folder only (one log line).
    ///
    /// Threads: the handlers run on the main thread and only check and queue; all file I/O runs on two background writers
    /// (local disk, and the live folder, which may be a slow network drive), so a frame never waits for W:. Nothing here
    /// reads or writes simulation state (the tick is a label only).
    ///
    /// Security: clients never choose a path. Folder names come from host data (player number, sanitized name); file names
    /// must match a whitelist; every player has byte limits per game, and gzip is unpacked with a byte limit.
    /// </summary>
    internal static class LiveLog
    {
        // Limits per player per game (2026-12-06, Claude's defaults).
        private const long MaxLogBytesPerPlayer = 32L * 1024 * 1024;   // unpacked log text
        private const long MaxFileBytesPerPlayer = 256L * 1024 * 1024; // unpacked recording / desync files (debug recordings are big)
        private const long MaxFileWireCharsPerPlayer = 128L * 1024 * 1024; // base64 of those files, as received
        private const int MaxLogBatchBytes = 1024 * 1024;   // one S.LOG2 batch, unpacked (clients send at most 64 KB)
        private const int MaxMessageB64 = 300 * 1024;       // one S.LOG / S.LOG2 / S.FILE chunk (192 KB raw = 256 KB base64)
        private const int MaxFileChunks = 512;
        private const int MaxPendingFilesPerPlayer = 8;
        private const long MaxRemoteQueuedBytes = 64L * 1024 * 1024;
        private const int HostLinesIntervalMs = 5000;
        private const int MaxHostReadBytes = 4 * 1024 * 1024;

        private static readonly Regex DesyncName = new Regex(@"^desync-[0-9A-Za-z_-]{1,80}\.txt$", RegexOptions.CultureInvariant);
        private static readonly string[] RecordingNames = { "ticks.csv", "inputs.csv", "dumps.csv" };

        private static readonly Worker Local = new Worker("LiveLog local");
        private static readonly Worker Remote = new Worker("LiveLog live folder");
        private static readonly Stopwatch HostTimer = new Stopwatch();
        private static Game _game; // main thread

        private static string LocalRoot => Path.Combine(ModEntry.DataPath, "client-logs");

        /// <summary>One game's state. Each field belongs to one thread, as marked.</summary>
        private sealed class Game
        {
            // Set on the main thread in Begin, read-only afterwards.
            public string Folder;     // "<yyyyMMdd-HHmmss>-game<id>": host data only
            public string HostLabel;  // "P1 <name>"
            // Main thread only.
            public bool Ended;
            public readonly Dictionary<string, string[]> Incoming = new Dictionary<string, string[]>();
            public readonly Dictionary<int, long> WireChars = new Dictionary<int, long>();
            public readonly HashSet<string> MainLogged = new HashSet<string>();
            // Local writer only.
            public long HostOffset = -1;
            public readonly Dictionary<int, long> LogBytes = new Dictionary<int, long>();
            public readonly Dictionary<int, long> FileBytes = new Dictionary<int, long>();
            public readonly Dictionary<int, Source> Sources = new Dictionary<int, Source>();
            public readonly HashSet<string> LocalLogged = new HashSet<string>();
            // Remote writer only.
            public string RemoteRoot; // null: no live copy (yet, or any more)
            // Any thread.
            public volatile bool RemoteOff;
            public long RemoteQueued; // Interlocked
        }

        /// <summary>A text stream that becomes merged.log lines (local writer only): decoder state and an unfinished line.</summary>
        private sealed class Source
        {
            public readonly Decoder Decoder = new UTF8Encoding(false).GetDecoder();
            public readonly StringBuilder Carry = new StringBuilder();
        }

        // ================= main thread =================

        /// <summary>Host: a session game starts (not for a replay).</summary>
        public static void Begin(int gameId, DateTime start, string hostName)
        {
            End();
            var g = new Game
            {
                Folder = start.ToString("yyyyMMdd-HHmmss") + "-game" + gameId,
                HostLabel = "P1 " + SafeName(hostName),
            };
            string live = "", zipFolder = "";
            bool test = false;
            try
            {
                Config config = Config.Load(ModEntry.DataPath);
                live = (config.LiveLogFolder ?? "").Trim();
                zipFolder = (config.GameZipFolder ?? "").Trim();
                test = !string.IsNullOrEmpty(config.AutoRun) || Instance.Id > 1;
            }
            catch (Exception ex) { Log.Error("LiveLog: could not read the ini", ex); }
            _game = g;
            HostTimer.Restart();
            Local.Post(() =>
            {
                try { g.HostOffset = File.Exists(Log.FilePath) ? new FileInfo(Log.FilePath).Length : 0; } catch { g.HostOffset = 0; }
                Directory.CreateDirectory(Path.Combine(LocalRoot, g.Folder));
            });
            Remote.Post(() => ResolveRemote(g, live, zipFolder, test));
        }

        /// <summary>Host, main thread, every frame: the host's own new log lines into merged.log every few seconds.</summary>
        public static void Frame()
        {
            Game g = _game;
            if (g == null || g.Ended || HostTimer.ElapsedMilliseconds < HostLinesIntervalMs) return;
            HostTimer.Restart();
            long tick = Determinism.DeterministicClock.Ticks; // a label only
            Local.Post(() => HostLines(g, tick, final: false));
        }

        /// <summary>The game ends on the host (GameZip.Finish): the rest of the host's lines go into merged.log.</summary>
        public static void End()
        {
            Game g = _game;
            if (g == null || g.Ended) return;
            g.Ended = true; // late batches of the clients (their last upload) are still written
            long tick = Determinism.DeterministicClock.Ticks;
            Local.Post(() => HostLines(g, tick, final: true));
        }

        /// <summary>Any thread (GameZip's writer): wait until the local files hold everything queued so far.</summary>
        public static bool WaitLocalIdle(int ms) => Local.WaitIdle(ms);

        /// <summary>
        /// Host: a client's log batch. S.LOG (older clients): raw bytes, no tick or time. S.LOG2: gzipped, with the client's tick
        /// and clock (unix ms) at sending.
        /// </summary>
        public static void ClientLog(int player, string name, string b64, bool gzipped, long clientTick, long clientUnixMs)
        {
            Game g = _game;
            if (g == null || b64 == null) return;
            if (b64.Length > MaxMessageB64) { MainOnce(g, "logsize" + player, "LiveLog: player " + player + " sent a log batch that is too big (" + b64.Length + " chars); dropped"); return; }
            long hostUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long hostTick = Determinism.DeterministicClock.Ticks; // a label only
            string safe = SafeName(name);
            Local.Post(() => DoClientLog(g, player, safe, b64, gzipped, clientTick, clientUnixMs, hostTick, hostUnixMs));
        }

        /// <summary>Host: one chunk of a client's gzipped file (S.FILE|name|index|count|base64).</summary>
        public static void FileChunk(int player, string name, string fileName, string indexText, string countText, string b64)
        {
            Game g = _game;
            if (g == null || b64 == null) return;
            if (!AllowedFileName(fileName)) { MainOnce(g, "name" + player, "LiveLog: player " + player + " sent a file with a name that is not allowed ('" + SafeName(fileName) + "'); refused"); return; }
            int index, count;
            if (!int.TryParse(indexText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out index)
                || !int.TryParse(countText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out count)
                || count < 1 || count > MaxFileChunks || index < 0 || index >= count)
            {
                MainOnce(g, "chunks" + player, "LiveLog: player " + player + " sent " + fileName + " with a bad chunk number (" + SafeName(indexText) + "/" + SafeName(countText) + "); refused");
                return;
            }
            if (b64.Length > MaxMessageB64) { MainOnce(g, "chunksize" + player, "LiveLog: player " + player + " sent a chunk of " + fileName + " that is too big; refused"); return; }
            long wire;
            g.WireChars.TryGetValue(player, out wire);
            if (wire + b64.Length > MaxFileWireCharsPerPlayer) { MainOnce(g, "wire" + player, "LiveLog: player " + player + " reached the limit for files in this game (" + (MaxFileWireCharsPerPlayer >> 20) + " MB sent); the rest is dropped"); return; }
            g.WireChars[player] = wire + b64.Length;

            string key = player + "/" + fileName;
            string[] chunks;
            if (!g.Incoming.TryGetValue(key, out chunks) || chunks.Length != count)
            {
                string prefix = player + "/";
                if (chunks == null && g.Incoming.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal)) >= MaxPendingFilesPerPlayer)
                {
                    MainOnce(g, "pending" + player, "LiveLog: player " + player + " sends too many files at once; " + fileName + " refused");
                    return;
                }
                g.Incoming[key] = chunks = new string[count];
            }
            chunks[index] = b64;
            if (Array.IndexOf(chunks, null) >= 0) return;
            g.Incoming.Remove(key);
            string safe = SafeName(name);
            Local.Post(() => DoClientFile(g, player, safe, fileName, chunks));
        }

        /// <summary>The only file names a client may send: its recording, and its desync files.</summary>
        public static bool AllowedFileName(string name) =>
            name != null && (Array.IndexOf(RecordingNames, name) >= 0 || DesyncName.IsMatch(name));

        /// <summary>A player's name as a folder or label part: letters, digits, space, '-', '_'; at most 24 characters.</summary>
        public static string SafeName(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in name ?? "")
            {
                if (sb.Length >= 24) break;
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_') sb.Append(c);
            }
            string s = sb.ToString().Trim();
            return s.Length > 0 ? s : "player";
        }

        private static void MainOnce(Game g, string key, string message)
        {
            if (g.MainLogged.Add(key)) Log.Info(message);
        }

        // ================= local writer =================

        private static void LocalOnce(Game g, string key, string message)
        {
            if (g.LocalLogged.Add(key)) Log.Info(message);
        }

        private static string PlayerFolder(Game g, int player, string safeName) =>
            Path.Combine(g.Folder, "player" + player + "-" + safeName);

        private static Source SourceFor(Game g, int player)
        {
            Source s;
            if (!g.Sources.TryGetValue(player, out s)) g.Sources[player] = s = new Source();
            return s;
        }

        private static void DoClientLog(Game g, int player, string safeName, string b64, bool gzipped, long clientTick, long clientUnixMs, long hostTick, long hostUnixMs)
        {
            byte[] data;
            try
            {
                byte[] raw = Convert.FromBase64String(b64);
                data = gzipped ? Gunzip(raw, MaxLogBatchBytes) : raw;
            }
            catch (Exception ex)
            {
                LocalOnce(g, "badlog" + player, "LiveLog: a log batch of player " + player + " could not be read (" + ex.GetType().Name + "); dropped");
                return;
            }
            if (data == null) { LocalOnce(g, "bomb" + player, "LiveLog: a log batch of player " + player + " is too big unpacked; dropped"); return; }
            long used;
            g.LogBytes.TryGetValue(player, out used);
            if (used + data.Length > MaxLogBytesPerPlayer)
            {
                LocalOnce(g, "logcap" + player, "LiveLog: player " + player + " reached the limit of " + (MaxLogBytesPerPlayer >> 20) + " MB of log for this game; the rest is dropped");
                return;
            }
            g.LogBytes[player] = used + data.Length;
            Append(g, Path.Combine(PlayerFolder(g, player, safeName), "TheyHunger.log"), data);

            string label = "P" + player + " " + safeName;
            var sb = new StringBuilder();
            string hostTime = DateTimeOffset.FromUnixTimeMilliseconds(hostUnixMs).LocalDateTime.ToString("HH:mm:ss.fff");
            sb.Append("=== ").Append(label).Append(" batch (").Append(data.Length).Append(" bytes): host ").Append(hostTime).Append(" t").Append(hostTick);
            if (clientUnixMs > 0 && clientUnixMs < 32503680000000L) // a sane time (before the year 3000), from the client
            {
                string clientTime = DateTimeOffset.FromUnixTimeMilliseconds(clientUnixMs).LocalDateTime.ToString("HH:mm:ss.fff");
                long offset = clientUnixMs - hostUnixMs;
                sb.Append(" | client ").Append(clientTime).Append(" t").Append(clientTick)
                  .Append(" | client clock ").Append(offset >= 0 ? "+" : "").Append(offset).Append(" ms vs host (sent minus received; includes transit)");
            }
            else sb.Append(" | client time unknown (older client)");
            sb.Append(" ===\r\n");
            string tickLabel = clientUnixMs > 0 ? " t" + clientTick : " t~" + hostTick; // t~: the host's tick (older client)
            AddLines(sb, SourceFor(g, player), data, label + tickLabel, flushAll: false);
            Append(g, Path.Combine(g.Folder, "merged.log"), Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private static void HostLines(Game g, long tick, bool final)
        {
            string path = Log.FilePath;
            if (path == null || !File.Exists(path)) return;
            byte[] data;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (g.HostOffset < 0 || g.HostOffset > fs.Length) g.HostOffset = fs.Length;
                long available = fs.Length - g.HostOffset;
                if (available <= 0 && !final) return;
                // The remainder after a long pause comes in the next rounds; at the end, all of it.
                int take = (int)Math.Min(available, final ? int.MaxValue / 2 : MaxHostReadBytes);
                fs.Seek(g.HostOffset, SeekOrigin.Begin);
                data = new byte[take];
                int read = 0;
                while (read < take) { int n = fs.Read(data, read, take - read); if (n <= 0) break; read += n; }
                if (read < take) Array.Resize(ref data, read);
                g.HostOffset += read;
            }
            var sb = new StringBuilder();
            AddLines(sb, SourceFor(g, 1), data, g.HostLabel + " t" + tick, flushAll: final);
            if (sb.Length > 0) Append(g, Path.Combine(g.Folder, "merged.log"), Encoding.UTF8.GetBytes(sb.ToString()));
        }

        /// <summary>Whole lines of <paramref name="data"/> (with what was left of the last batch), each with a prefix.</summary>
        private static void AddLines(StringBuilder sb, Source src, byte[] data, string prefix, bool flushAll)
        {
            var chars = new char[data.Length + 8];
            int n = src.Decoder.GetChars(data, 0, data.Length, chars, 0, flushAll);
            src.Carry.Append(chars, 0, n);
            string text = src.Carry.ToString();
            int last = text.LastIndexOf('\n');
            string complete;
            if (flushAll) { complete = text; src.Carry.Clear(); }
            else if (last < 0) return;
            else { complete = text.Substring(0, last + 1); src.Carry.Clear(); src.Carry.Append(text, last + 1, text.Length - last - 1); }
            foreach (string raw in complete.Split('\n'))
            {
                string line = raw.TrimEnd('\r').TrimStart('\uFEFF');
                if (line.Length == 0) continue;
                sb.Append('[').Append(prefix).Append("] ").Append(line).Append("\r\n");
            }
        }

        private static void DoClientFile(Game g, int player, string safeName, string fileName, string[] chunks)
        {
            if (!AllowedFileName(fileName)) return; // checked on receipt already; paths are built from it below
            var gz = new MemoryStream();
            try
            {
                foreach (string chunk in chunks) { byte[] bytes = Convert.FromBase64String(chunk); gz.Write(bytes, 0, bytes.Length); }
            }
            catch (Exception ex)
            {
                LocalOnce(g, "badfile" + player, "LiveLog: " + fileName + " of player " + player + " could not be read (" + ex.GetType().Name + "); dropped");
                return;
            }
            long used;
            g.FileBytes.TryGetValue(player, out used);
            long room = MaxFileBytesPerPlayer - used;
            string rel = Path.Combine(PlayerFolder(g, player, safeName), fileName);
            string path = Path.Combine(LocalRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string part = path + ".part";
            long written = -1;
            try
            {
                gz.Position = 0;
                using (var input = new GZipStream(gz, CompressionMode.Decompress))
                using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read))
                    written = CopyLimited(input, output, room);
            }
            catch (Exception ex)
            {
                LocalOnce(g, "badgz" + player, "LiveLog: " + fileName + " of player " + player + " could not be unpacked (" + ex.GetType().Name + "); dropped");
                written = -2;
            }
            if (written < 0)
            {
                try { File.Delete(part); } catch { }
                if (written == -1) LocalOnce(g, "filecap" + player, "LiveLog: player " + player + " reached the limit of " + (MaxFileBytesPerPlayer >> 20) + " MB of files for this game; " + fileName + " and later files are dropped");
                return;
            }
            g.FileBytes[player] = used + written;
            if (File.Exists(path)) File.Delete(path);
            File.Move(part, path);
            Log.Info("LiveLog: received " + fileName + " of player " + player + " (" + written + " bytes) into " + Path.GetDirectoryName(path));
            CopyFileToRemote(g, rel, path);
        }

        /// <summary>Copy at most <paramref name="limit"/> bytes; -1 when there is more.</summary>
        private static long CopyLimited(Stream input, Stream output, long limit)
        {
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += n;
                if (total > limit) return -1;
                output.Write(buffer, 0, n);
            }
            return total;
        }

        /// <summary>Unpack gzip, or null when it holds more than <paramref name="limit"/> bytes (a gzip bomb).</summary>
        private static byte[] Gunzip(byte[] gz, int limit)
        {
            using (var input = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
            using (var output = new MemoryStream())
                return CopyLimited(input, output, limit) < 0 ? null : output.ToArray();
        }

        /// <summary>Local writer: append to a file of this game (written through at once), and queue it for the live folder.</summary>
        private static void Append(Game g, string rel, byte[] data)
        {
            if (data.Length == 0) return;
            string path = Path.Combine(LocalRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
            if (g.RemoteOff) return;
            if (Interlocked.Add(ref g.RemoteQueued, data.Length) > MaxRemoteQueuedBytes)
            {
                g.RemoteOff = true;
                Log.Info("LiveLog: the live folder falls too far behind; the rest of this game stays in the local client-logs folder only");
                return;
            }
            Remote.Post(() =>
            {
                Interlocked.Add(ref g.RemoteQueued, -data.Length);
                RemoteDo(g, root =>
                {
                    string to = Path.Combine(root, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    using (var fs = new FileStream(to, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(data, 0, data.Length);
                        fs.Flush();
                    }
                });
            });
        }

        /// <summary>Local writer: a received file to the live folder, through a private copy (the original may be replaced meanwhile).</summary>
        private static void CopyFileToRemote(Game g, string rel, string localPath)
        {
            if (g.RemoteOff) return;
            string outbox = Path.Combine(LocalRoot, "_outbox");
            string copy = Path.Combine(outbox, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Directory.CreateDirectory(outbox);
                File.Copy(localPath, copy, true);
            }
            catch (Exception ex) { Log.Info("LiveLog: could not queue " + rel + " for the live folder (" + ex.Message + ")"); return; }
            Remote.Post(() =>
            {
                try
                {
                    RemoteDo(g, root =>
                    {
                        string to = Path.Combine(root, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(copy, to + ".tmp", true);
                        if (File.Exists(to)) File.Delete(to);
                        File.Move(to + ".tmp", to);
                    });
                }
                finally { try { File.Delete(copy); } catch { } }
            });
        }

        // ================= remote (live folder) writer =================

        private static void ResolveRemote(Game g, string live, string zipFolder, bool test)
        {
            string root = null;
            try
            {
                if (live.Equals("off", StringComparison.OrdinalIgnoreCase)) root = null;
                else if (live.Length > 0) root = live;
                else if (test) root = null; // test windows never write to the share by themselves
                else if (zipFolder.Length > 0) root = Path.Combine(zipFolder, "TheyHunger-logs");
                else if (Directory.Exists(@"W:\")) root = @"W:\TheyHunger-logs";
                if (root != null && string.Equals(Path.GetFullPath(root).TrimEnd('\\', '/'), Path.GetFullPath(LocalRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    root = null; // already the local folder
                if (root == null) { g.RemoteOff = true; return; }
                Directory.CreateDirectory(Path.Combine(root, g.Folder));
                g.RemoteRoot = root;
                Log.Info("LiveLog: the logs of this game are also written live to " + Path.Combine(root, g.Folder));
            }
            catch (Exception ex)
            {
                g.RemoteOff = true;
                Log.Info("LiveLog: cannot write to " + root + " (" + ex.Message + "); this game's logs stay in the local client-logs folder only");
            }
        }

        private static void RemoteDo(Game g, Action<string> write)
        {
            string root = g.RemoteRoot;
            if (root == null || g.RemoteOff) return;
            try { write(root); }
            catch (Exception ex)
            {
                g.RemoteRoot = null;
                g.RemoteOff = true;
                Log.Info("LiveLog: writing to " + root + " failed (" + ex.Message + "); the rest of this game stays in the local client-logs folder only");
            }
        }

        // ================= background writer =================

        /// <summary>One background thread that runs queued jobs in order.</summary>
        private sealed class Worker
        {
            private readonly BlockingCollection<Action> _jobs = new BlockingCollection<Action>();
            private readonly string _name;
            private readonly object _gate = new object();
            private Thread _thread;

            public Worker(string name) { _name = name; }

            public void Post(Action job)
            {
                lock (_gate)
                {
                    if (_thread == null)
                    {
                        _thread = new Thread(Run) { IsBackground = true, Name = _name, Priority = ThreadPriority.BelowNormal };
                        _thread.Start();
                    }
                }
                _jobs.Add(job);
            }

            private void Run()
            {
                foreach (Action job in _jobs.GetConsumingEnumerable())
                {
                    try { job(); }
                    catch (Exception ex) { Log.Error("LiveLog: " + _name + " job failed", ex); }
                }
            }

            public bool WaitIdle(int ms)
            {
                lock (_gate) if (_thread == null) return true;
                var done = new ManualResetEventSlim(false); // not disposed: the job may still run after a timeout
                Post(() => done.Set());
                return done.Wait(ms);
            }
        }
    }
}
