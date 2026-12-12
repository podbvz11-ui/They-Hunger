using System;
using System.IO;
using HarmonyLib;
using ICSharpCode.SharpZipLib.Zip;

namespace TABMultiplayer
{
    /// <summary>
    /// Several game instances run at the same time (multiplayer on one PC, parallel tests). The engine's
    /// ZipResourceManager opens ZXGame.dxgal (image gallery of the project) from the game folder; while one
    /// instance has it open, a second one can't, falls back to ZipFile.Create and so truncates the shared file
    /// (282 KB -> 0 bytes) and keeps it locked, which blocks its own start.
    ///  - Instances 2+ use a private copy of every .dxgal (in %LOCALAPPDATA%\TABMultiplayer).
    ///  - Nobody ever re-creates a .dxgal: an empty in-memory gallery is used instead.
    /// </summary>
    internal static class SharedGameFiles
    {
        [HarmonyPatch(typeof(ZipFile), nameof(ZipFile.Create), new[] { typeof(string) })]
        private static class NoRecreatePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(string fileName, ref ZipFile __result)
            {
                if (fileName == null || !fileName.EndsWith(".dxgal", StringComparison.OrdinalIgnoreCase)) return true;
                Log.Info("Not re-creating shared " + Path.GetFileName(fileName) + "; using an empty in-memory gallery");
                __result = ZipFile.Create(new MemoryStream());
                return false;
            }
        }

        /// <summary>
        /// Savegames are encrypted with a password derived from their FILE NAME, so a renamed copy can't be read.
        /// Test windows 2+ therefore get their own save folder (Saves.tests.i2, ...) and keep the original file names.
        /// A session game (from its start until it ends) redirects into a subfolder; the campaign never does (2026-12-05:
        /// players lost their campaign progress, see CampaignGuard).
        /// </summary>
        [HarmonyPatch(typeof(ZX.ZXGame), nameof(ZX.ZXGame.get_SaveGameFolder))]
        internal static class SaveFolderPatch
        {
            [ThreadStatic] private static bool _plain;

            /// <summary>This window's own save folder without the session redirect: Saves (Saves.tests[.iN] in test windows).</summary>
            internal static string PlainFolder()
            {
                _plain = true;
                try { return ZX.ZXGame.get_SaveGameFolder(); }
                finally { _plain = false; }
            }

            [HarmonyPostfix]
            private static void Postfix(ref string __result)
            {
                if (__result == null) return;
                string folder = __result.TrimEnd('\\', '/') + Determinism.SaveRestorer.FolderSuffix;
                string plain = folder;
                if (!_plain && !CampaignGuard.CampaignActive())
                {
                    // Steam co-op client: the host's save is kept apart, so it never overwrites a save of the friend's own.
                    if (Net.Session.UseSessionSaveFolder) folder = Path.Combine(folder, Net.Session.SessionSaveFolderName);
                    // Host of a session game: multiplayer saves have their own folder (user, 2026-12-01), only listed in
                    // the multiplayer lobby, so they never mix with (or overwrite) single-player saves. The lobby itself uses
                    // Session.MultiplayerFolder() explicitly, so the main menu and the campaign always see Saves.
                    else if (Net.Session.UseMultiplayerSaveFolder) folder = Path.Combine(folder, Net.Session.MultiplayerSaveFolderName);
                }
                if (folder != plain) CampaignGuard.NoteRedirect(folder);
                if (folder == __result) return;
                if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
                __result = folder;
            }
        }

        [HarmonyPatch(typeof(DXVision.Serialization.ZipResourceManager), MethodType.Constructor, new[] { typeof(string) })]
        private static class PrivateCopyPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ref string filename)
            {
                if (Instance.Id <= 1 || filename == null || !filename.EndsWith(".dxgal", StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    if (!File.Exists(filename) || new FileInfo(filename).Length == 0) return;
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheyHunger");
                    Directory.CreateDirectory(dir);
                    string copy = Path.Combine(dir, Path.GetFileNameWithoutExtension(filename) + Instance.FileSuffix + ".dxgal");
                    var src = new FileInfo(filename);
                    var dst = new FileInfo(copy);
                    if (!dst.Exists || dst.Length != src.Length || dst.LastWriteTimeUtc < src.LastWriteTimeUtc)
                    {
                        using (var input = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var output = new FileStream(copy, FileMode.Create, FileAccess.Write))
                        {
                            input.CopyTo(output);
                        }
                    }
                    Log.Info("Using a private copy of " + Path.GetFileName(filename) + ": " + copy);
                    filename = copy;
                }
                catch (Exception ex)
                {
                    Log.Error("Could not make a private copy of " + filename, ex);
                }
            }
        }
    }
}
