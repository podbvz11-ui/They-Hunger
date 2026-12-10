using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace TABMultiplayer
{
    /// <summary>
    /// Identity of this exact mod build: the first 12 hex digits of the SHA256 of TABMultiplayer.dll, the same value
    /// tools\package.ps1 prints. The assembly version (0.1.0.0) does not change between builds, so two players could
    /// join with different code and only find out through a desync. Both players must have the same Id.
    /// </summary>
    internal static class BuildInfo
    {
        private static string _id;
        private static string _builtUtc;

        /// <summary>For example "3F2A9C01B7E4". "unknown" if the DLL could not be read.</summary>
        public static string Id
        {
            get
            {
                if (_id == null) Compute();
                return _id;
            }
        }

        /// <summary>Last write time of the DLL (UTC), for people: "2026-11-29 15:40".</summary>
        public static string BuiltUtc
        {
            get
            {
                if (_id == null) Compute();
                return _builtUtc;
            }
        }

        /// <summary>
        /// The GitHub release this DLL came from ("build-20261202-1221"), or null for a build that was never released (a
        /// developer's own). From release.txt next to the DLL ("&lt;tag&gt; &lt;build id&gt;"), written by the updater and by
        /// tools\release.ps1; it only counts when its build id is this DLL's (user, 2026-12-02: the build was nowhere in the UI).
        /// </summary>
        public static string Release
        {
            get
            {
                try
                {
                    string file = Path.Combine(ModEntry.Mod.ModPath, ReleaseFile);
                    if (!File.Exists(file)) return null;
                    string[] f = File.ReadAllText(file).Trim().Split(' ');
                    return f.Length >= 2 && f[1] == Id ? f[0] : null;
                }
                catch { return null; }
            }
        }

        public const string ReleaseFile = "release.txt";

        /// <summary>For people: "build-20261202-1221 (332304182F28)", or "dev build 9F5A292A125F (2026-12-02 12:22 UTC)".</summary>
        public static string Display() => Release is string r ? r + " (" + Id + ")" : "dev build " + Id + " (" + BuiltUtc + " UTC)";

        /// <summary>"0.1.0.0 build 3F2A9C01B7E4 (2026-11-29 15:40 UTC)"</summary>
        public static string Describe() =>
            typeof(BuildInfo).Assembly.GetName().Version + " build " + Id + " (" + BuiltUtc + " UTC)";

        private static void Compute()
        {
            try
            {
                string path = typeof(BuildInfo).Assembly.Location;
                if (string.IsNullOrEmpty(path)) path = Path.Combine(ModEntry.Mod.ModPath, "TheyHunger.dll");
                using (var sha = SHA256.Create())
                using (FileStream file = File.OpenRead(path))
                {
                    _id = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").Substring(0, 12);
                }
                _builtUtc = File.GetLastWriteTimeUtc(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                _id = "unknown";
                _builtUtc = "?";
                Log.Error("BuildInfo: could not hash the mod DLL", ex);
            }
        }
    }
}
