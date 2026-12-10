using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TABMultiplayer
{
    /// <summary>
    /// Updates the mod at game start, before the main menu, from the latest GitHub release of the public repo
    /// (tools\release.ps1 publishes one: asset TABMultiplayer.zip, release text "build &lt;id&gt;").
    ///  - Only instance 1, and only with AutoUpdate = true (the default; set false in the ini to switch it off).
    ///  - Only when the release is another build AND newer than the installed DLL, so a developer's own newer build is
    ///    never replaced by an older release.
    ///  - The DLL in the zip must hash to the build id the release names.
    ///  - Installs by renaming the loaded TABMultiplayer.dll to .old (allowed while loaded) and writing the new one;
    ///    the ini, logs and recordings stay. Then the game restarts through Steam.
    /// TABModLoader's own updater is not used: it checks once a day and empties the whole mod folder.
    /// </summary>
    internal static class Updater
    {
        private const string LatestRelease = "https://api.github.com/repos/podbvz11-ui/They-Hunger/releases/latest";
        private const string AssetName = "TheyHunger.zip";

        /// <summary>Returns true when an update was installed and the game is restarting (stop loading the mod).</summary>
        public static bool CheckAndUpdate(string modPath, bool enabled)
        {
            string dllPath = Path.Combine(modPath, "TheyHunger.dll");
            try
            {
                string old = dllPath + ".old";
                if (File.Exists(old)) File.Delete(old); // left over from the previous update
            }
            catch { }

            if (!enabled) { Log.Info("Updater: off (AutoUpdate = false)"); return false; }
            if (Instance.Id != 1) return false; // extra test windows never update
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                string json = Get(LatestRelease, 5000);
                Match build = Regex.Match(json, "build ([0-9A-F]{12})");
                Match published = Regex.Match(json, "\"published_at\"\\s*:\\s*\"([^\"]+)\"");
                Match url = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]*/" + Regex.Escape(AssetName) + ")\"");
                if (!build.Success || !published.Success || !url.Success)
                {
                    Log.Info("Updater: the latest release has no build id or no " + AssetName + "; skipped");
                    return false;
                }
                string releaseBuild = build.Groups[1].Value;
                Match tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
                void RememberRelease(string id)
                {
                    // For the UI (BuildInfo.Release): which release this DLL is. Only a tag; never blocks the start.
                    if (!tag.Success) return;
                    try { File.WriteAllText(Path.Combine(modPath, BuildInfo.ReleaseFile), tag.Groups[1].Value + " " + id); }
                    catch { }
                }
                DateTime releaseTime = DateTime.Parse(published.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                DateTime localTime = File.GetLastWriteTimeUtc(dllPath);
                if (releaseBuild == BuildInfo.Id)
                {
                    Log.Info("Updater: up to date (build " + BuildInfo.Id + ", checked " + LatestRelease + ")");
                    RememberRelease(BuildInfo.Id);
                    return false;
                }
                if (releaseTime <= localTime) // your own build is recognised by its id above; this only stops downgrades
                {
                    Log.Info("Updater: the installed build " + BuildInfo.Id + " (" + localTime.ToString("u") + ") is newer than release build "
                             + releaseBuild + " (" + releaseTime.ToString("u") + "); not updating");
                    return false;
                }

                Log.Info("Updater: downloading build " + releaseBuild + " (" + releaseTime.ToString("u") + ") from " + url.Groups[1].Value);
                byte[] zip = GetBytes(url.Groups[1].Value, 60000);
                byte[] dll = null;
                using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
                {
                    ZipArchiveEntry entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("TheyHunger.dll", StringComparison.OrdinalIgnoreCase));
                    if (entry == null) { Log.Error("Updater: " + AssetName + " has no TheyHunger.dll"); return false; }
                    using (var s = entry.Open())
                    using (var m = new MemoryStream())
                    {
                        s.CopyTo(m);
                        dll = m.ToArray();
                    }
                }
                string hash;
                using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(dll)).Replace("-", "").Substring(0, 12);
                if (hash != releaseBuild)
                {
                    Log.Error("Updater: the downloaded DLL is build " + hash + ", the release says " + releaseBuild + "; not installing");
                    return false;
                }

                File.Move(dllPath, dllPath + ".old");
                File.WriteAllBytes(dllPath, dll);
                RememberRelease(releaseBuild);
                Log.Info("Updater: installed build " + releaseBuild + "; restarting the game");
                Restart(modPath);
                return true;
            }
            catch (Exception ex)
            {
                Log.Info("Updater: could not check for updates (" + ex.GetType().Name + ": " + ex.Message + "); starting normally");
                return false;
            }
        }

        private static string Get(string url, int timeoutMs) => Encoding.UTF8.GetString(GetBytes(url, timeoutMs));

        private static byte[] GetBytes(string url, int timeoutMs)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.UserAgent = "TheyHunger-updater";
            request.Accept = "application/vnd.github+json, application/octet-stream";
            using (var response = (HttpWebResponse)request.GetResponse())
            using (Stream s = response.GetResponseStream())
            using (var m = new MemoryStream())
            {
                s.CopyTo(m);
                return m.ToArray();
            }
        }

        /// <summary>
        /// Quit and start the game again through Steam (a few seconds later, so Steam sees this process gone). The mod
        /// loader marks a running game as "did not exit normally" and would ask to disable all mods: mark it normal.
        /// </summary>
        private static void Restart(string modPath)
        {
            try
            {
                string config = Path.Combine(Path.GetDirectoryName(modPath.TrimEnd('\\', '/')) ?? modPath, "ModLoaderConfig.json");
                if (File.Exists(config))
                {
                    string text = File.ReadAllText(config);
                    File.WriteAllText(config, Regex.Replace(text, "(\"LastGameExitedNormally\"\\s*:\\s*)false", "${1}true"));
                }
            }
            catch (Exception ex)
            {
                Log.Error("Updater: could not mark the exit as normal", ex);
            }
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 5 127.0.0.1 >nul & start \"\" steam://rungameid/644930")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            Environment.Exit(0);
        }
    }
}
