using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using ZX;

namespace TABMultiplayer
{
    /// <summary>
    /// Keeps the player's single-player saves and campaign safe (2026-12-05: players lost campaign progress and saves since
    /// using the mod). Campaign progress is the *.zxcampaign files (id.zxcampaign, and id~.zxcampaign with the campaign's
    /// current status) in the game's save folder Documents\My Games\They Are Billions\Saves; saves are *.zxsav with a
    /// *.zxcheck of the same name. Before this fix the mod could send the game to another folder: Saves.i2 when an old game
    /// process still held instance slot 1, or Saves\Multiplayer while a lobby was open.
    ///  - Prevent: SaveFolderPatch never redirects while campaign code runs (CampaignActive); only test windows get an
    ///    instance suffix (SaveRestorer.FolderSuffix); DeleteSaveGames never deletes in Saves while a multiplayer game runs.
    ///  - Recover (Run, at mod start, normal play): single-player saves and campaign files found only in those other folders
    ///    are copied (never moved, never overwriting) back into Saves. A newer copy of a file that Saves also has goes to
    ///    Saves\TABMultiplayer-recovered\&lt;folder&gt; (a save can't be renamed: its password derives from its file name).
    ///    Nothing to recover: nothing changes, only the inventory is logged.
    ///  - Safety net: a snapshot of Saves into TABMultiplayer\save-backups at every start where Saves changed (last 10).
    ///  - Diagnose: an inventory of every save and campaign file at start, a log line when the menu or the campaign screen
    ///    sees a redirected save folder, and a line (with stack) for every DeleteSaveGames.
    /// </summary>
    internal static class CampaignGuard
    {
        public const string RecoveredFolderName = "TheyHunger-recovered";
        private const int KeepSnapshots = 10;
        private const long MaxSnapshotBytes = 300L * 1024 * 1024;
        private static readonly string[] SaveExtensions = { ".zxsav", ".zxcampaign", ".zxcheck" };
        private static readonly string[] CompanionSuffixes = { "", "~", "_Backup", "_Crash" };

        private static string _notice;
        private static bool _noticeShown;
        private static bool _autoRun;

        /// <summary>Documents\My Games\They Are Billions, or the ini's TestDocumentsFolder.</summary>
        private static string GameDocuments(Config config) =>
            !string.IsNullOrWhiteSpace(config.TestDocumentsFolder) ? config.TestDocumentsFolder.Trim()
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "They Are Billions");

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

        /// <summary>
        /// Windows "Saved Games"\My Games\They Are Billions\Saves (Steam Cloud's WinSavedGames root). With TestDocumentsFolder:
        /// &lt;TestDocumentsFolder&gt;\_WinSavedGames\Saves.
        /// </summary>
        private static string WinSavedGamesSaves(Config config)
        {
            if (!string.IsNullOrWhiteSpace(config.TestDocumentsFolder)) return Path.Combine(config.TestDocumentsFolder.Trim(), "_WinSavedGames", "Saves");
            string root = null;
            try
            {
                if (SHGetKnownFolderPath(new Guid("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4"), 0, IntPtr.Zero, out IntPtr p) == 0)
                {
                    root = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                }
            }
            catch { }
            if (string.IsNullOrEmpty(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
            return Path.Combine(root, "My Games", "They Are Billions", "Saves");
        }

        // ================= prevent =================

        /// <summary>
        /// True while campaign code runs (the campaign dashboard, or a game state of a campaign): the save folder then never
        /// follows the session redirect. Called on every get_SaveGameFolder, so cheap and never throwing.
        /// </summary>
        public static bool CampaignActive()
        {
            try
            {
                if (ZXGame.get_Current()?.CurrentGameSystem is ZXSystem_CampaignDashboard) return true;
                return ZXCampaign.get_Current() != null;
            }
            catch { return false; }
        }

        /// <summary>A multiplayer (session, lockstep, replay or test auto-session) game is open.</summary>
        private static bool MultiplayerActive() =>
            Net.Session.Current != Net.Session.Phase.Idle || Net.Lockstep.Active || Net.Replay.Playing || Net.AutoSession.Enabled;

        private static bool SameFolder(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>True when this folder is the player's real save folder (Documents\...\Saves).</summary>
        public static bool IsPlayersSaves(string folder) => SameFolder(folder, Determinism.SaveRestorer.SavesFolder);

        private static string ShortStack(int skip) =>
            string.Join(" < ", new StackTrace(skip, false).GetFrames()?.Take(8)
                .Select(f => f.GetMethod()).Where(m => m != null)
                .Select(m => (m.DeclaringType?.Name ?? "?") + "." + m.Name) ?? Enumerable.Empty<string>());

        /// <summary>
        /// Vanilla deletes name.zxsav, name_Backup/_Crash.zxsav, their .zxcheck and name~.zxcampaign (the campaign status).
        /// Every call is logged; while a multiplayer game is open it may not delete anything in the player's Saves folder.
        /// Single-player behaviour stays as it is.
        /// </summary>
        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.DeleteSaveGames))]
        private static class DeletePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(string name)
            {
                try
                {
                    string folder = ZXGame.get_SaveGameFolder();
                    bool refuse = MultiplayerActive() && IsPlayersSaves(folder);
                    Log.Info("CampaignGuard: DeleteSaveGames('" + name + "') in " + folder + " (session " + Net.Session.Current
                             + (Net.Lockstep.Active ? ", lockstep" : "") + (Net.Replay.Playing ? ", replay" : "") + ")"
                             + (refuse ? ": REFUSED, a multiplayer game may not delete single-player saves" : "") + "; stack: " + ShortStack(2));
                    // Whatever this delete removes was in Saves on purpose: it counts as seen, so it is never restored.
                    if (!refuse && _mirrorFrom != null && SameFolder(folder, _mirrorFrom)) MarkSavesSeen(folder);
                    return !refuse;
                }
                catch (Exception ex)
                {
                    Log.Error("CampaignGuard: DeleteSaveGames check failed", ex);
                    return true;
                }
            }

            /// <summary>The cloud mirror follows the delete (vanilla deletes name~.zxcampaign).</summary>
            [HarmonyPostfix]
            private static void Postfix() => PruneMirror();
        }

        private static int _redirectLogs;
        private static int _lastRedirectLog;

        /// <summary>
        /// get_SaveGameFolder returns a redirected folder: log it (rate-limited, with a short stack) when the main menu or the
        /// campaign screen is up. Expected while a session game starts from the menu; anything else is the bug.
        /// </summary>
        public static void NoteRedirect(string folder)
        {
            try
            {
                ZXSystem system = ZXGame.get_Current()?.CurrentGameSystem;
                if (!(system is ZXSystem_StartScreen) && !(system is ZXSystem_CampaignDashboard)) return;
                int now = Environment.TickCount;
                if (_redirectLogs >= 50 || (_redirectLogs > 0 && unchecked(now - _lastRedirectLog) < 10000)) return;
                _lastRedirectLog = now;
                _redirectLogs++;
                Log.Info("CampaignGuard: save folder on " + system.GetType().Name + " is " + folder + " (session " + Net.Session.Current
                         + (Net.Session.IsHost ? ", host" : "") + (Net.Replay.Playing ? ", replay" : "") + "); stack: " + ShortStack(3));
            }
            catch { }
        }

        // ================= start: inventory, snapshot and recovery =================

        private enum SourceKind { Saves, All, CampaignOnly, Recovered, InventoryOnly }

        /// <summary>Recovery waiting for the game's code (CheckSaveGame) to be usable: run on the first start-screen frame.</summary>
        private static Action _pendingRecovery;

        /// <summary>Vanilla's save check, or null when the game's code can't run it yet.</summary>
        private static bool? Check(string file)
        {
            try { return ZXGame.CheckSaveGame(file); }
            catch (Exception ex) { Log.Info("CampaignGuard: the game's save check is not usable yet (" + ex.GetType().Name + ")"); return null; }
        }

        /// <summary>At mod start, after the config is read and before the main menu lists any save.</summary>
        public static void Run(Config config)
        {
            try
            {
                _autoRun = !string.IsNullOrWhiteSpace(config.AutoRun);
                bool test = config.TestSaveFolder;
                bool fake = !string.IsNullOrWhiteSpace(config.TestDocumentsFolder);
                if (Instance.Id > 1 && !test) WarnOtherProcesses();
                string docs = GameDocuments(config);
                string saves = Path.Combine(docs, "Saves");
                Log.Info("CampaignGuard: instance " + Instance.Id + (test ? " (test window)" : "") + ", the game's save folder is "
                         + Determinism.SaveRestorer.InstanceSavesFolder + (fake ? "; guard works on TestDocumentsFolder " + docs : ""));
                List<(string Label, string Path, SourceKind Kind)> folders = AllFolders(docs, saves, WinSavedGamesSaves(config));
                Inventory(folders);
                if (test && !fake) return; // test windows never touch the player's saves
                _mirrorFrom = saves; _mirrorTo = WinSavedGamesSaves(config); // the campaign cloud mirror (MirrorCampaigns)
                State.Load(docs);
                if (State.FirstRun) Log.Info("CampaignGuard: first run (no state file), everything now in Saves counts as seen");
                MarkSavesSeen(saves);
                using (var gate = new Mutex(false, @"Local\TheyHunger_campaign_guard"))
                {
                    bool owned = false;
                    try
                    {
                        try { owned = gate.WaitOne(15000); } catch (AbandonedMutexException) { owned = true; }
                        if (!owned) { Log.Info("CampaignGuard: another game is checking the saves; skipped"); return; }
                        Snapshot(docs, saves);
                        // The recovery validates every file it puts back with the game's own check; CheckSaveGame catches its
                        // own errors, so a call on a file that does not exist tells whether the game's code can run it now.
                        if (Check(Path.Combine(saves, "TheyHunger-probe.zxsav")) != null) { Recover(docs, saves, folders); MirrorCampaigns(); PruneMirror(); }
                        else
                        {
                            Log.Info("CampaignGuard: recovery postponed to the first main-menu frame");
                            _pendingRecovery = () => RecoverLocked(docs, saves, AllFolders(docs, saves, WinSavedGamesSaves(config)));
                        }
                    }
                    finally { if (owned) gate.ReleaseMutex(); }
                }
            }
            catch (Exception ex)
            {
                Log.Error("CampaignGuard: failed", ex);
            }
        }

        private static void WarnOtherProcesses()
        {
            try
            {
                Process self = Process.GetCurrentProcess();
                var others = Process.GetProcessesByName(self.ProcessName).Where(p => p.Id != self.Id).Select(p => p.Id.ToString()).ToList();
                Log.Info("CampaignGuard: WARNING instance " + Instance.Id + " in normal play: another game process still runs (pid "
                         + (others.Count > 0 ? string.Join(", ", others) : "none found by name " + self.ProcessName)
                         + "). Saves stay in the plain Saves folder.");
            }
            catch (Exception ex) { Log.Error("CampaignGuard: could not list game processes", ex); }
        }

        /// <summary>Saves and every folder saves may have gone to, in a fixed order.</summary>
        private static List<(string Label, string Path, SourceKind Kind)> AllFolders(string docs, string saves, string winSaved)
        {
            var list = new List<(string, string, SourceKind)> { ("Saves", saves, SourceKind.Saves) };
            var tops = new List<(string Label, string Path, bool Tests)> { ("Saves", saves, false) };
            if (Directory.Exists(docs))
                foreach (string d in Directory.GetDirectories(docs, "Saves.*").OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    // Windows matches "Saves.*" against the 8.3 name too, so "Saves" itself comes back here.
                    if (string.Equals(Path.GetFileName(d), "Saves", StringComparison.OrdinalIgnoreCase)) continue;
                    // Test windows' folders (Saves.tests[.iN]): inventory only, test saves never go into the real Saves.
                    bool tests = Path.GetFileName(d).StartsWith("Saves.tests", StringComparison.OrdinalIgnoreCase);
                    tops.Add((Path.GetFileName(d), d, tests));
                    list.Add((Path.GetFileName(d), d, tests ? SourceKind.InventoryOnly : SourceKind.All));
                }
            if (Directory.Exists(winSaved)) list.Add(("SavedGames-Saves", winSaved, SourceKind.All));
            foreach (var (label, path, tests) in tops)
                foreach (string sub in new[] { Net.Session.MultiplayerSaveFolderName, Net.Session.SessionSaveFolderName })
                {
                    string p = Path.Combine(path, sub);
                    if (Directory.Exists(p)) list.Add((label + "\\" + sub, p, tests ? SourceKind.InventoryOnly : SourceKind.CampaignOnly));
                }
            string recovered = Path.Combine(saves, RecoveredFolderName);
            if (Directory.Exists(recovered))
                foreach (string d in Directory.GetDirectories(recovered).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    list.Add(("Saves\\" + RecoveredFolderName + "\\" + Path.GetFileName(d), d, SourceKind.Recovered));
            return list;
        }

        private static IEnumerable<FileInfo> SaveFiles(string folder) =>
            !Directory.Exists(folder) ? Enumerable.Empty<FileInfo>()
                : new DirectoryInfo(folder).GetFiles().Where(f => SaveExtensions.Contains(f.Extension.ToLowerInvariant()))
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

        /// <summary>One block: every save, check and campaign file in every folder (name, size, last write).</summary>
        private static void Inventory(List<(string Label, string Path, SourceKind Kind)> folders)
        {
            var lines = new List<string>();
            foreach (var (label, path, kind) in folders)
            {
                var files = SaveFiles(path).ToList();
                lines.Add("  " + label + " (" + path + "): " + (files.Count == 0 ? "no save files" : files.Count + " file(s)")
                          + (kind == SourceKind.InventoryOnly && files.Count > 0 ? ", " + files.Sum(f => f.Length) / 1024 + " KB (test folder: not listed)" : ""));
                if (kind == SourceKind.InventoryOnly) continue;
                foreach (FileInfo f in files)
                    lines.Add("    " + f.Name + "  " + f.Length + " bytes  " + f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            Log.Info("CampaignGuard: save inventory" + Environment.NewLine + string.Join(Environment.NewLine, lines));
        }

        /// <summary>Campaign id of a file: its name without extension, "~", "_Backup" or "_Crash".</summary>
        private static string BaseId(string file)
        {
            string n = Path.GetFileNameWithoutExtension(file);
            foreach (string s in new[] { "_Backup", "_Crash", "~" })
                if (n.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return n.Substring(0, n.Length - s.Length);
            return n;
        }

        /// <summary>A multiplayer game's save: never copied into the single-player Saves folder.</summary>
        private static bool IsMultiplayerSave(string folder, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            return stem.StartsWith("Co-op ", StringComparison.OrdinalIgnoreCase)
                   || File.Exists(Path.Combine(folder, stem + Settlements.Settlements.SidecarExtension))
                   || File.Exists(Path.Combine(folder, stem + Net.SavedGameInfo.Extension));
        }
        // ================= state: what the guard has seen and handled =================

        /// <summary>
        /// &lt;docs&gt;\TABMultiplayer\save-guard-state.txt. "seen|name": a file that was in Saves at some time (a name that is seen
        /// and gone now was deleted on purpose: never restored, and removed from the cloud mirror). "handled|source|name": a
        /// file of another folder that the recovery already copied, kept aside or skipped (one-time migration).
        /// </summary>
        private static class State
        {
            private static readonly object Gate = new object();
            private static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private static readonly HashSet<string> Handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private static string _path;
            public static bool FirstRun { get; private set; }

            public static void Load(string docs)
            {
                lock (Gate)
                {
                    _path = Path.Combine(docs, "TheyHunger", "save-guard-state.txt");
                    Seen.Clear();
                    Handled.Clear();
                    FirstRun = !File.Exists(_path);
                    if (FirstRun) return;
                    foreach (string line in File.ReadAllLines(_path))
                    {
                        string[] p = line.Split('|');
                        if (p.Length >= 2 && p[0] == "seen") Seen.Add(p[1]);
                        else if (p.Length >= 3 && p[0] == "handled") Handled.Add(p[1] + "|" + p[2]);
                    }
                }
            }

            public static bool IsSeen(string name) { lock (Gate) return Seen.Contains(name); }
            public static bool IsHandled(string label, string name) { lock (Gate) return Handled.Contains(label + "|" + name); }

            public static void MarkSeen(IEnumerable<string> names)
            {
                lock (Gate)
                {
                    if (_path == null) return;
                    bool changed = false;
                    foreach (string n in names) changed |= Seen.Add(n);
                    if (changed) Save();
                }
            }

            public static void MarkHandled(string label, string name)
            {
                lock (Gate)
                {
                    if (_path == null) return;
                    if (Handled.Add(label + "|" + name)) Save();
                }
            }

            private static void Save()
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    var lines = Seen.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).Select(s => "seen|" + s)
                        .Concat(Handled.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).Select(s => "handled|" + s));
                    string tmp = _path + ".tmp";
                    File.WriteAllLines(tmp, lines);
                    if (File.Exists(_path)) File.Replace(tmp, _path, null); else File.Move(tmp, _path);
                }
                catch (Exception ex) { Log.Error("CampaignGuard: could not write the state file " + _path, ex); }
            }
        }

        /// <summary>Every save, check and campaign file now in Saves counts as seen.</summary>
        private static void MarkSavesSeen(string saves) => State.MarkSeen(SaveFiles(saves).Select(f => f.Name));

        private static void Recover(string docs, string saves, List<(string Label, string Path, SourceKind Kind)> folders)
        {
            MarkSavesSeen(saves);

            // Campaign ids anywhere: in multiplayer folders only campaign files are single-player files.
            var campaignIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, path, kind) in folders)
                if (kind != SourceKind.Recovered && kind != SourceKind.InventoryOnly)
                    foreach (FileInfo f in SaveFiles(path).Where(f => f.Extension.Equals(".zxcampaign", StringComparison.OrdinalIgnoreCase)))
                        campaignIds.Add(BaseId(f.Name));

            // Candidates: primary files (.zxsav, .zxcampaign) outside Saves that are single-player files, not handled before.
            var candidates = new List<(string Name, string Label, string Folder, DateTime Time)>();
            int handledBefore = 0;
            foreach (var (label, path, kind) in folders)
            {
                if (kind != SourceKind.All && kind != SourceKind.CampaignOnly) continue; // not Saves itself, earlier recoveries or test folders
                foreach (FileInfo f in SaveFiles(path))
                {
                    bool campaign = f.Extension.Equals(".zxcampaign", StringComparison.OrdinalIgnoreCase);
                    if (!campaign && !f.Extension.Equals(".zxsav", StringComparison.OrdinalIgnoreCase)) continue; // .zxcheck goes with its file
                    if (IsMultiplayerSave(path, f.Name)) continue;
                    if (kind == SourceKind.CampaignOnly && !campaign && !campaignIds.Contains(BaseId(f.Name))) continue;
                    if (State.IsHandled(label, f.Name)) { handledBefore++; continue; } // one-time migration: already copied, kept aside or skipped
                    candidates.Add((f.Name, label, path, f.LastWriteTimeUtc));
                }
            }
            if (handledBefore > 0)
                Log.Info("CampaignGuard: " + handledBefore + " file(s) outside Saves were handled on an earlier start (copied, kept aside, or deleted by the player since); left alone");
            if (candidates.Count == 0) { Log.Info("CampaignGuard: nothing to recover"); return; }

            var restored = new List<(string Name, string Label)>();
            var kept = new List<(string Name, string Label)>();
            _backupDir = null;
            foreach (var group in candidates.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var copies = group.OrderByDescending(c => c.Time).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
                string name = copies[0].Name;
                string inSavesPath = Path.Combine(saves, name);
                if (!File.Exists(inSavesPath))
                {
                    if (State.IsSeen(name))
                    {
                        // It was in Saves and is gone: the game (or the player) deleted it on purpose. Deletes stay deletes.
                        Log.Info("CampaignGuard: " + name + " was in Saves before and was deleted; not restored from " + string.Join(", ", copies.Select(c => c.Label)));
                    }
                    else
                    {
                        // Never in this PC's Saves: the newest copy goes in (same file name: the password derives from it).
                        var c = copies[0];
                        switch (RestoreIntoSaves(c.Folder, c.Label, name, saves, BackupDir(docs, saves)))
                        {
                            case Outcome.Restored: restored.Add((name, c.Label)); break;
                            case Outcome.Kept: kept.Add((name, c.Label)); break;
                        }
                    }
                }
                else
                {
                    DateTime inSaves = File.GetLastWriteTimeUtc(inSavesPath);
                    foreach (var c in copies)
                    {
                        if (c.Time <= inSaves.AddSeconds(2)) continue; // not newer than the player's current file
                        string target = Path.Combine(saves, RecoveredFolderName, c.Label.Replace('\\', '-'));
                        if (File.Exists(Path.Combine(target, c.Name))) continue; // kept on an earlier start
                        BackupDir(docs, saves);
                        Directory.CreateDirectory(target);
                        if (CopyWithCheck(c.Folder, c.Name, target))
                        {
                            Log.Info("CampaignGuard: " + c.Name + " in " + c.Label + " (" + c.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                                     + ") is NEWER than the one in Saves (" + inSaves.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "); Saves left as it is, copy kept in " + target);
                            kept.Add((c.Name, c.Label));
                        }
                    }
                }
                foreach (var c in copies) State.MarkHandled(c.Label, c.Name);
            }
            MarkSavesSeen(saves);
            var lines = new List<string>();
            if (restored.Count > 0)
                lines.Add("They Hunger found " + Names(restored.Select(r => r.Name)) + " in " + Sources(restored.Select(r => r.Label))
                          + " and put " + (restored.Count == 1 ? "it" : "them") + " back into your Saves folder.");
            if (kept.Count > 0)
                lines.Add((kept.Count == 1 ? "A newer copy of " : "Newer copies of ") + Names(kept.Select(k => k.Name)) + (kept.Count == 1 ? " was" : " were") + " found in " + Sources(kept.Select(k => k.Label))
                          + ". Your current files were not changed; the copies are in Documents\\My Games\\They Are Billions\\Saves\\" + RecoveredFolderName + ".");
            if (lines.Count > 0)
            {
                _notice = string.Join("\n\n", lines);
                Log.Info("CampaignGuard: notice for the player: " + _notice.Replace("\n", " "));
            }
            else Log.Info("CampaignGuard: nothing to recover (" + candidates.Count + " candidate file(s) handled)");
        }

        /// <summary>"save 'A'", "saves 'A' and 'B'", "saves 'A', 'B' and campaign 'X'" (a campaign and its status file count once).</summary>
        private static string Names(IEnumerable<string> files)
        {
            var list = files.ToList();
            var saves = list.Where(f => f.EndsWith(".zxsav", StringComparison.OrdinalIgnoreCase)).Select(f => "'" + Path.GetFileNameWithoutExtension(f) + "'")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var campaigns = list.Where(f => f.EndsWith(".zxcampaign", StringComparison.OrdinalIgnoreCase)).Select(f => "'" + Path.GetFileNameWithoutExtension(f).TrimEnd('~') + "'")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var parts = new List<string>();
            if (saves.Count > 0) parts.Add((saves.Count == 1 ? "save " : "saves ") + JoinAnd(Shorten(saves)));
            if (campaigns.Count > 0) parts.Add((campaigns.Count == 1 ? "campaign " : "campaigns ") + JoinAnd(Shorten(campaigns)));
            return JoinAnd(parts);
        }

        private static string Sources(IEnumerable<string> labels) =>
            JoinAnd(labels.Select(l => l == "SavedGames-Saves" ? "Saved Games" : l).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        private static List<string> Shorten(List<string> items) =>
            items.Count <= 8 ? items : items.Take(8).Concat(new[] { (items.Count - 8) + " more" }).ToList();

        private static string JoinAnd(List<string> items) =>
            items.Count == 0 ? "" : items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[items.Count - 1];

        /// <summary>Copies a file and its .zxcheck (never overwriting). True when the file itself was copied.</summary>
        private static bool CopyWithCheck(string from, string name, string to)
        {
            string dest = Path.Combine(to, name);
            if (File.Exists(dest)) { Log.Info("CampaignGuard: " + dest + " already exists; not overwritten"); return false; }
            try { File.Copy(Path.Combine(from, name), dest, overwrite: false); } // keeps the last write time (the game checks it)
            catch (Exception ex) { Log.Error("CampaignGuard: could not copy " + name + " from " + from + " to " + to, ex); return false; }
            string check = Path.ChangeExtension(name, ".zxcheck");
            if (File.Exists(Path.Combine(from, check)))
            {
                if (File.Exists(Path.Combine(to, check))) Log.Info("CampaignGuard: " + Path.Combine(to, check) + " already exists; not overwritten");
                else
                {
                    try { File.Copy(Path.Combine(from, check), Path.Combine(to, check), overwrite: false); }
                    catch (Exception ex) { Log.Error("CampaignGuard: could not copy " + check, ex); }
                }
            }
            return true;
        }

        private enum Outcome { Restored, Kept, None }

        /// <summary>
        /// Puts a file that Saves lacks back into Saves, validated with the game's own check (CheckSaveGame reads
        /// Path.ChangeExtension(file, ".zxcheck"), so X.zxsav and X.zxcampaign share X.zxcheck):
        ///  - Saves has no X.zxcheck: the source's is copied along.
        ///  - Saves has one that does not validate the file: when it validates the other file of that name that Saves already
        ///    had, it stays, and the recovered file goes to Saves\TABMultiplayer-recovered\&lt;source&gt; instead; otherwise it is
        ///    backed up and replaced by the source's, and put back if that one does not validate the file either.
        /// </summary>
        private static Outcome RestoreIntoSaves(string from, string label, string name, string saves, string backupDir)
        {
            string dest = Path.Combine(saves, name);
            string check = Path.ChangeExtension(name, ".zxcheck");
            string srcCheck = Path.Combine(from, check);
            string dstCheck = Path.Combine(saves, check);
            bool hadCheck = File.Exists(dstCheck);
            string sibling = Path.Combine(saves, Path.ChangeExtension(name,
                name.EndsWith(".zxsav", StringComparison.OrdinalIgnoreCase) ? ".zxcampaign" : ".zxsav"));
            bool checkInUse = hadCheck && File.Exists(sibling) && Check(sibling) == true;
            try { File.Copy(Path.Combine(from, name), dest, overwrite: false); } // keeps the last write time (the game checks it)
            catch (Exception ex) { Log.Error("CampaignGuard: could not copy " + name + " from " + from + " into Saves", ex); return Outcome.None; }
            try
            {
                if (!hadCheck && File.Exists(srcCheck)) File.Copy(srcCheck, dstCheck, overwrite: false);
                if (Check(dest) == true)
                {
                    Log.Info("CampaignGuard: RECOVERED " + name + " from " + label + " into Saves (the game's check: valid)");
                    return Outcome.Restored;
                }
                if (hadCheck && File.Exists(srcCheck))
                {
                    if (checkInUse)
                    {
                        // Saves' X.zxcheck belongs to the X file the player still has: it stays as it is.
                        File.Delete(dest); // only the copy made just now
                        string target = Path.Combine(saves, RecoveredFolderName, label.Replace('\\', '-'));
                        Directory.CreateDirectory(target);
                        bool copied = CopyWithCheck(from, name, target);
                        Log.Info("CampaignGuard: " + name + " from " + label + " needs a different " + check + " than the one of "
                                 + Path.GetFileName(sibling) + " in Saves; Saves left as it is" + (copied ? ", copy kept in " + target : ""));
                        return copied ? Outcome.Kept : Outcome.None;
                    }
                    byte[] original = File.ReadAllBytes(dstCheck);
                    DateTime originalTime = File.GetLastWriteTimeUtc(dstCheck);
                    Directory.CreateDirectory(backupDir);
                    string saved = Path.Combine(backupDir, check);
                    if (!File.Exists(saved)) File.Copy(dstCheck, saved, overwrite: false);
                    File.Copy(srcCheck, dstCheck, overwrite: true);
                    if (Check(dest) == true)
                    {
                        Log.Info("CampaignGuard: RECOVERED " + name + " from " + label + " into Saves with its own " + check
                                 + " (the old one, which validated nothing, is backed up in " + backupDir + ")");
                        return Outcome.Restored;
                    }
                    File.WriteAllBytes(dstCheck, original);
                    File.SetLastWriteTimeUtc(dstCheck, originalTime);
                }
            }
            catch (Exception ex) { Log.Error("CampaignGuard: check handling for " + name + " failed", ex); }
            Log.Info("CampaignGuard: RECOVERED but the game may call it invalid: " + dest + " (from " + label + ")");
            return Outcome.Restored;
        }

        private static string _backupDir;

        /// <summary>The backup folder of this recovery; made (with the campaign files of Saves) on the first change.</summary>
        private static string BackupDir(string docs, string saves) => _backupDir ?? (_backupDir = BackUp(docs, saves));

        private static void RecoverLocked(string docs, string saves, List<(string Label, string Path, SourceKind Kind)> folders)
        {
            using (var gate = new Mutex(false, @"Local\TheyHunger_campaign_guard"))
            {
                bool owned = false;
                try
                {
                    try { owned = gate.WaitOne(15000); } catch (AbandonedMutexException) { owned = true; }
                    if (!owned) { Log.Info("CampaignGuard: another game is checking the saves; skipped"); return; }
                    Recover(docs, saves, folders);
                    MirrorCampaigns();
                    PruneMirror();
                }
                finally { if (owned) gate.ReleaseMutex(); }
            }
        }

        /// <summary>Before a change: every campaign file of Saves with its companions into TABMultiplayer\campaign-backups\&lt;time&gt;.</summary>
        private static string BackUp(string docs, string saves)
        {
            string dir = Path.Combine(docs, "TheyHunger", "campaign-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            int n = 0;
            if (Directory.Exists(saves))
                foreach (string id in Directory.GetFiles(saves, "*.zxcampaign").Select(BaseId).Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (string suffix in CompanionSuffixes)
                        foreach (string ext in SaveExtensions)
                        {
                            string file = Path.Combine(saves, id + suffix + ext);
                            if (!File.Exists(file)) continue;
                            Directory.CreateDirectory(dir);
                            string dest = Path.Combine(dir, Path.GetFileName(file));
                            if (!File.Exists(dest)) { File.Copy(file, dest, overwrite: false); n++; }
                        }
            Log.Info("CampaignGuard: backed up " + n + " campaign file(s) of Saves" + (n > 0 ? " into " + dir : ""));
            try
            {
                // Keep the last 10 backups.
                string root = Path.GetDirectoryName(dir);
                if (Directory.Exists(root))
                    foreach (DirectoryInfo d in new DirectoryInfo(root).GetDirectories().Where(d => IsSnapshotName(d.Name))
                                 .OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(KeepSnapshots))
                        if (!string.Equals(d.FullName.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) d.Delete(true);
            }
            catch (Exception ex) { Log.Error("CampaignGuard: could not prune campaign-backups", ex); }
            return dir;
        }

        /// <summary>
        /// Safety net: Saves' top-level save, check and campaign files into TABMultiplayer\save-backups\&lt;yyyyMMdd-HHmmss&gt;,
        /// only when something changed since the newest snapshot. Keeps the last 10; skipped above 300 MB.
        /// </summary>
        private static void Snapshot(string docs, string saves)
        {
            try
            {
                List<FileInfo> files = SaveFiles(saves).ToList();
                if (files.Count == 0) { Log.Info("CampaignGuard: snapshot skipped, Saves has no save files"); return; }
                long total = files.Sum(f => f.Length);
                if (total > MaxSnapshotBytes) { Log.Info("CampaignGuard: snapshot skipped, Saves holds " + total / (1024 * 1024) + " MB (limit 300 MB)"); return; }
                string root = Path.Combine(docs, "TheyHunger", "save-backups");
                List<DirectoryInfo> old = Directory.Exists(root)
                    ? new DirectoryInfo(root).GetDirectories().Where(d => IsSnapshotName(d.Name)).OrderByDescending(d => d.Name, StringComparer.Ordinal).ToList()
                    : new List<DirectoryInfo>();
                if (old.Count > 0 && Signature(SaveFiles(old[0].FullName)) == Signature(files))
                {
                    Log.Info("CampaignGuard: Saves unchanged since snapshot " + old[0].Name);
                    return;
                }
                string dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(dir);
                foreach (FileInfo f in files) f.CopyTo(Path.Combine(dir, f.Name), overwrite: true);
                Log.Info("CampaignGuard: snapshot of Saves (" + files.Count + " file(s), " + total / 1024 + " KB) in " + dir);
                foreach (DirectoryInfo d in old.Skip(KeepSnapshots - 1)) d.Delete(true);
            }
            catch (Exception ex) { Log.Error("CampaignGuard: snapshot failed", ex); }
        }

        private static bool IsSnapshotName(string n) =>
            n.Length == 15 && n[8] == '-' && n.Where((c, i) => i != 8).All(char.IsDigit);

        private static string Signature(IEnumerable<FileInfo> files) =>
            string.Join("|", files.Select(f => f.Name.ToLowerInvariant() + ":" + f.Length + ":" + f.LastWriteTimeUtc.Ticks));

        // ================= notice =================

        // ================= campaign cloud mirror =================

        private static string _mirrorFrom, _mirrorTo;
        private static readonly object MirrorGate = new object();

        /// <summary>
        /// The game writes campaigns (*.zxcampaign) to Documents\...\Saves, but its Steam Auto-Cloud rule for *.zxcampaign
        /// watches Saved Games\My Games\They Are Billions\Saves (root WinSavedGames), so campaigns never reach the cloud.
        /// Copies every top-level Saves\*.zxcampaign that is missing or newer there (same name, same timestamp). Only
        /// .zxcampaign files; never deletes; only the player's own Saves (off in test windows). Recovery restores from that
        /// folder when a campaign is missing in Saves, so this gives cross-PC recovery through Steam Cloud.
        /// </summary>
        public static void MirrorCampaigns()
        {
            string from = _mirrorFrom, to = _mirrorTo;
            if (from == null || to == null) return;
            lock (MirrorGate)
            {
                try
                {
                    if (!Directory.Exists(from)) return;
                    State.MarkSeen(new DirectoryInfo(from).GetFiles("*.zxcampaign").Select(f => f.Name)); // mirrored = seen: a later delete stays a delete
                    foreach (FileInfo f in new DirectoryInfo(from).GetFiles("*.zxcampaign").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!f.Extension.Equals(".zxcampaign", StringComparison.OrdinalIgnoreCase)) continue; // the pattern also matches longer extensions
                        string dest = Path.Combine(to, f.Name);
                        bool exists = File.Exists(dest);
                        if (exists && File.GetLastWriteTimeUtc(dest) >= f.LastWriteTimeUtc.AddSeconds(-2)) continue;
                        Directory.CreateDirectory(to);
                        f.CopyTo(dest, overwrite: true); // keeps the timestamp
                        Log.Info("CampaignGuard: campaign " + f.Name + " (" + f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") + ") "
                                 + (exists ? "updated" : "copied") + " in " + to + " for Steam Cloud");
                    }
                }
                catch (Exception ex) { Log.Error("CampaignGuard: campaign cloud mirror failed", ex); }
            }
        }

        /// <summary>
        /// The mirror follows deletes: a mirrored campaign file whose original was in Saves (seen) and is gone now was deleted
        /// on purpose (the game's Delete Game, or DeleteSaveGames), so the mirror copy goes too. A file never seen in this PC's
        /// Saves (a new PC: Steam Cloud brought it) stays: the recovery restores it.
        /// </summary>
        public static void PruneMirror()
        {
            string from = _mirrorFrom, to = _mirrorTo;
            if (from == null || to == null || !Directory.Exists(to)) return;
            lock (MirrorGate)
            {
                try
                {
                    foreach (FileInfo f in new DirectoryInfo(to).GetFiles("*.zxcampaign").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!f.Extension.Equals(".zxcampaign", StringComparison.OrdinalIgnoreCase)) continue;
                        if (File.Exists(Path.Combine(from, f.Name)) || !State.IsSeen(f.Name)) continue;
                        f.Delete();
                        Log.Info("CampaignGuard: campaign " + f.Name + " was deleted from Saves; removed from the cloud mirror " + to);
                    }
                }
                catch (Exception ex) { Log.Error("CampaignGuard: could not prune the campaign cloud mirror", ex); }
            }
        }

        /// <summary>The campaign's state file (id.zxcampaign) was written.</summary>
        [HarmonyPatch(typeof(ZXCampaignState), nameof(ZXCampaignState.Save))]
        private static class CampaignSavePatch
        {
            [HarmonyPostfix]
            private static void Postfix() => MirrorCampaigns();
        }

        /// <summary>The campaign's status file (id~.zxcampaign) was written.</summary>
        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.WriteSaveGameFile))]
        private static class CampaignBasePatch
        {
            [HarmonyPostfix]
            private static void Postfix(string fileName)
            {
                if (fileName != null && fileName.EndsWith(".zxcampaign", StringComparison.OrdinalIgnoreCase)) MirrorCampaigns();
            }
        }

        /// <summary>A recovery postponed at mod start (the game's save check was not usable yet) runs now, once.</summary>

        private static void RunPendingRecovery()
        {
            Action pending = _pendingRecovery;
            if (pending == null) return;
            _pendingRecovery = null;
            if (Check(Path.Combine(Determinism.SaveRestorer.SavesFolder, "TheyHunger-probe.zxsav")) == null)
                Log.Info("CampaignGuard: the game's save check is still not usable; recovering without it");
            try { pending(); }
            catch (Exception ex) { Log.Error("CampaignGuard: postponed recovery failed", ex); }
        }

        /// <summary>
        /// Before the main menu lists the saves and campaigns (it reads them while it loads). Also a cheap mirror check: the
        /// game may inline WriteSaveGameFile, so its postfix can miss a campaign status write.
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_StartScreen), nameof(ZXSystem_StartScreen.OnLoad))]
        private static class StartScreenPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                RunPendingRecovery();
                MirrorCampaigns();
            }
        }

        /// <summary>Back on the campaign dashboard (after a mission): mirror the campaign files.</summary>
        [HarmonyPatch(typeof(ZXSystem_CampaignDashboard), nameof(ZXSystem_CampaignDashboard.OnLoad))]
        private static class DashboardPatch
        {
            [HarmonyPostfix]
            private static void Postfix() => MirrorCampaigns();
        }

        /// <summary>Main thread, every frame: once the main menu is up, tell the player what was recovered (once).</summary>
        public static void Frame()
        {
            RunPendingRecovery();
            if (_notice == null || _noticeShown) return;
            try
            {
                ZXGame zx = ZXGame.get_Current();
                if (!(zx?.CurrentGameSystem is ZXSystem_StartScreen) || zx.ChangingScene || zx.IsLoading) return;
                _noticeShown = true;
                if (_autoRun) { Log.Info("CampaignGuard: notice not shown (AutoRun)"); return; }
                ZX.GUI.ZXMessageBox.ShowOK("They Hunger: saves recovered", _notice, null);
                Log.Info("CampaignGuard: notice shown");
            }
            catch (Exception ex) { Log.Error("CampaignGuard: could not show the notice", ex); }
        }
    }
}
