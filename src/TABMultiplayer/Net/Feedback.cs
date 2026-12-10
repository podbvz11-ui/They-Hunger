using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Feedback from the multiplayer screen (user, 2026-12-09: "a feedback button, visible after clicking multiplayer; the
    /// feedback and logs go to Discord"). The player's text goes to the developer's Discord channel through a webhook, with
    /// feedback.zip attached: info.txt, the text, the end of this PC's mod log and of the game's ZXLog.txt, and the newest
    /// game zip (GameZip) when it fits. Sent on a background thread; the UI reads <see cref="Status"/>.
    ///
    /// The webhook address ships inside the DLL, so anyone can dig it out. Limits against misuse from this client: at most one
    /// send per minute and five per game start, a text of at most 1000 characters, an attachment of at most 8 MB, and no
    /// mentions (@everyone) in the message. If the webhook is abused anyway, delete it in Discord, make a new one, put it
    /// here and release. It is stored scrambled, so bots that scan GitHub for webhook addresses do not find it.
    /// Never touches simulation state.
    /// </summary>
    internal static class Feedback
    {
        public const int MaxTextChars = 1000;
        private const int CooldownSec = 60;
        private const int MaxPerRun = 5;
        private const long MaxAttachmentBytes = 8L * 1024 * 1024; // Discord allows 10 MB per message without a boost
        private const int ModLogTailBytes = 3 * 1024 * 1024;
        private const int ZxLogTailBytes = 1024 * 1024;
        private const long GameZipMaxBytes = 4L * 1024 * 1024;

        private const string Key = "TABMP-feedback";
        // They Hunger: the upstream webhook (the original developer's Discord) is removed, so our players' reports never go
        // there. Empty = in-game feedback is off; Send tells the player where to report instead. Put our own scrambled
        // webhook here (XOR with Key, base64) to turn it on again.
        private const string Scrambled = "";
        private const string IssuesUrl = "github.com/podbvz11-ui/They-Hunger/issues";

        private static readonly Stopwatch SinceLast = new Stopwatch();
        private static int _sent;
        private static volatile bool _busy;
        private static volatile string _status = "";
        private static volatile bool _lastOk;

        /// <summary>What the UI shows under the Send button.</summary>
        public static string Status => _status;
        public static bool Busy => _busy;
        /// <summary>True after a send that Discord accepted (the UI then empties the text field once).</summary>
        public static bool TakeSentOk() { bool ok = _lastOk; _lastOk = false; return ok; }

        private static string Webhook()
        {
            byte[] b = Convert.FromBase64String(Scrambled);
            for (int i = 0; i < b.Length; i++) b[i] ^= (byte)Key[i % Key.Length];
            return Encoding.ASCII.GetString(b);
        }

        /// <summary>Main thread (the Send button). Returns false with a reason in Status when nothing is sent.</summary>
        public static bool Send(string text, string player, bool attachLogs)
        {
            text = (text ?? "").Trim();
            if (Scrambled.Length == 0) { _status = "In-game feedback is off in this build. Please report problems at " + IssuesUrl; return false; }
            if (_busy) { _status = "Still sending the last feedback..."; return false; }
            if (SinceLast.IsRunning && SinceLast.Elapsed.TotalSeconds < CooldownSec)
            {
                _status = "Please wait " + (int)Math.Ceiling(CooldownSec - SinceLast.Elapsed.TotalSeconds) + " s before sending again.";
                return false;
            }
            if (text.Length < 3) { _status = "Type your feedback first."; return false; }
            if (text.Length > MaxTextChars) text = text.Substring(0, MaxTextChars);
            if (_sent >= MaxPerRun) { _status = "You sent " + MaxPerRun + " messages already. Restart the game to send more."; return false; }
            _busy = true;
            _status = attachLogs ? "Packing the logs and sending..." : "Sending...";
            string build = BuildInfo.Display();
            string phase = Session.Current.ToString();
            Task.Run(() =>
            {
                try
                {
                    byte[] zip = attachLogs ? BuildZip(text, player, build, phase) : null;
                    string result = Post(text, player, build, zip);
                    if (result == null)
                    {
                        _sent++;
                        SinceLast.Restart();
                        _lastOk = true;
                        _status = "Thank you! Your feedback was sent" + (zip != null ? " with your logs (" + (zip.Length / 1024) + " KB)." : ".");
                        Log.Info("Feedback: sent (" + text.Length + " characters, attachment " + (zip?.Length ?? 0) / 1024 + " KB)");
                    }
                    else
                    {
                        _status = result;
                        Log.Info("Feedback: not sent: " + result);
                    }
                }
                catch (Exception ex)
                {
                    _status = "Could not send the feedback (" + ex.Message + "). Check your internet connection and try again.";
                    Log.Error("Feedback: sending failed", ex);
                }
                finally { _busy = false; }
            });
            return true;
        }

        private static byte[] BuildZip(string text, string player, string build, string phase)
        {
            string newestGameZip = null;
            try
            {
                if (Directory.Exists(GameZip.Folder))
                    newestGameZip = new DirectoryInfo(GameZip.Folder).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
            }
            catch { }
            byte[] zip = Pack(text, player, build, phase, newestGameZip);
            if (zip.Length > MaxAttachmentBytes && newestGameZip != null) zip = Pack(text, player, build, phase, null);
            if (zip.Length > MaxAttachmentBytes) zip = Pack(text, player, build, phase, null, smallLogs: true);
            return zip;
        }

        private static byte[] Pack(string text, string player, string build, string phase, string gameZip, bool smallLogs = false)
        {
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var info = new StringBuilder();
                info.AppendLine("Mod: " + build);
                info.AppendLine("Sent: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " (UTC " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + ")");
                info.AppendLine("Player: " + player);
                info.AppendLine("Multiplayer: " + phase);
                info.AppendLine("Windows: " + Environment.OSVersion + ", " + Environment.ProcessorCount + " cores, " + (Environment.Is64BitProcess ? "64" : "32") + "-bit");
                AddBytes(zip, "info.txt", Encoding.UTF8.GetBytes(info.ToString()));
                AddBytes(zip, "feedback.txt", Encoding.UTF8.GetBytes(text));
                byte[] log = Tail(Log.FilePath, smallLogs ? ModLogTailBytes / 4 : ModLogTailBytes);
                if (log != null) AddBytes(zip, "TheyHunger.log", log);
                // The previous run's log: how it ended (the "Exit:" lines of a hang on Exit to desktop, 2026-12-10).
                byte[] prev = Tail(Log.PreviousPath, ModLogTailBytes / 8);
                if (prev != null) AddBytes(zip, "TheyHunger.previous.log", prev);
                string zxLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "They Are Billions", "ZXLog.txt");
                byte[] zx = Tail(zxLog, smallLogs ? ZxLogTailBytes / 4 : ZxLogTailBytes);
                if (zx != null) AddBytes(zip, "ZXLog.txt", zx);
                if (gameZip != null)
                {
                    try
                    {
                        if (new FileInfo(gameZip).Length <= GameZipMaxBytes)
                        {
                            byte[] g = Tail(gameZip, (int)GameZipMaxBytes);
                            if (g != null) AddBytes(zip, "last-game/" + Path.GetFileName(gameZip), g, CompressionLevel.NoCompression);
                        }
                    }
                    catch { }
                }
            }
            return ms.ToArray();
        }

        /// <summary>The last <paramref name="max"/> bytes of a file that may still be open for writing.</summary>
        private static byte[] Tail(string path, int max)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, fs.Length - max);
                    fs.Seek(start, SeekOrigin.Begin);
                    var m = new MemoryStream();
                    fs.CopyTo(m);
                    return m.ToArray();
                }
            }
            catch { return null; }
        }

        private static void AddBytes(ZipArchive zip, string name, byte[] data, CompressionLevel level = CompressionLevel.Optimal)
        {
            using (Stream s = zip.CreateEntry(name, level).Open()) s.Write(data, 0, data.Length);
        }

        /// <summary>Posts the message (and the zip). Returns null when Discord accepted it, else what to tell the player.</summary>
        private static string Post(string text, string player, string build, byte[] zip)
        {
            string content = "**Feedback** from **" + Clean(player, 64) + "** (" + Clean(build, 80) + ")\n" + Clean(text, MaxTextChars);
            if (content.Length > 1990) content = content.Substring(0, 1990);
            string json = "{\"username\":\"TAB Multiplayer feedback\",\"content\":" + Json(content) + ",\"allowed_mentions\":{\"parse\":[]}}";

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string boundary = "----tabmp" + DateTime.UtcNow.Ticks.ToString("x");
            var body = new MemoryStream();
            void Write(string s) { byte[] b = Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); }
            Write("--" + boundary + "\r\nContent-Disposition: form-data; name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n" + json + "\r\n");
            if (zip != null)
            {
                string file = "feedback-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip";
                Write("--" + boundary + "\r\nContent-Disposition: form-data; name=\"files[0]\"; filename=\"" + file + "\"\r\nContent-Type: application/zip\r\n\r\n");
                body.Write(zip, 0, zip.Length);
                Write("\r\n");
            }
            Write("--" + boundary + "--\r\n");

            var request = (HttpWebRequest)WebRequest.Create(Webhook() + "?wait=true");
            request.Method = "POST";
            request.ContentType = "multipart/form-data; boundary=" + boundary;
            request.UserAgent = "TABMultiplayer-feedback";
            request.Timeout = 60000;
            request.ReadWriteTimeout = 60000;
            request.ContentLength = body.Length;
            using (Stream s = request.GetRequestStream()) body.WriteTo(s);
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse()) return null;
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse r)
            {
                int code = (int)r.StatusCode;
                string detail = "";
                try { using (var sr = new StreamReader(r.GetResponseStream())) detail = sr.ReadToEnd(); } catch { }
                Log.Info("Feedback: Discord answered " + code + ": " + (detail.Length > 300 ? detail.Substring(0, 300) : detail));
                if (code == 429) return "Discord is busy right now. Please try again in a minute.";
                if (code == 413) return "The logs are too big to send. Try again without the logs.";
                if (code == 404 || code == 401) return "The feedback channel is not available. Please tell the developer another way.";
                return "Discord refused the feedback (" + code + "). Please try again later.";
            }
        }

        /// <summary>Plain text for the Discord message: no mentions, no line noise, at most <paramref name="max"/> characters.</summary>
        private static string Clean(string s, int max)
        {
            s = (s ?? "").Replace("@", "@​");
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static string Json(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
