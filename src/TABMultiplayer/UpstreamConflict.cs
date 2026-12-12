using System;
using AX.ModLoader;

namespace TABMultiplayer
{
    /// <summary>
    /// They Hunger is a fork of TAB Multiplayer (patatties): both mods patch the same game methods, many of them with
    /// transpilers that look for the game's original code. With both loaded, the one that loads second finds the code
    /// already changed (2026-12-12 test: 20 of our patches found nothing: building counts, repair, fog, energy preview),
    /// and two lockstep systems would run side by side. So when the original is enabled too, They Hunger patches nothing
    /// but its main-menu line, which then says to switch the original off (MODS menu) and start the game again.
    ///
    /// Asked of the mod loader, which lists every discovered mod before it loads any: right in either load order.
    /// ModInfos.json also names the original under ConflictsWith, so the loader itself warns at start, and install.ps1
    /// switches the original off in the loader's settings.
    /// </summary>
    internal static class UpstreamConflict
    {
        /// <summary>The original's mod Id (mod/ModInfos.json upstream; it never had another).</summary>
        internal const string UpstreamId = "nl.tabmultiplayer";

        /// <summary>True when the original is enabled too: They Hunger is off for this run.</summary>
        internal static bool Active { get; private set; }

        internal static bool Detect()
        {
            Active = false;
            try
            {
                ModManager manager = ModManager.Instance;
                if (manager?.LoadedMods != null && manager.LoadedMods.TryGetValue(UpstreamId, out Mod other) && other?.Info != null && other.Info.Enabled)
                {
                    Active = true;
                    Log.Error("UpstreamConflict: the original TAB Multiplayer (" + UpstreamId + ", " + other.ModPath + ") is enabled too. "
                              + "They Hunger patches nothing this run; switch the original off in MODS and start the game again.");
                }
            }
            catch (Exception ex) { Log.Error("UpstreamConflict: could not ask the mod loader for other mods", ex); }
            return Active;
        }

        /// <summary>The main-menu line while the original is enabled.</summary>
        internal const string MenuText = "They Hunger 꺼짐: 원작 TAB Multiplayer 모드가 함께 켜져 있습니다. MODS에서 TAB Multiplayer를 끄고 게임을 다시 시작하세요.";
    }
}
