using System;
using DXVision;
using HarmonyLib;
using ZX;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// No music in a They Hunger game (user 2026-12-11 evening: "게임 브금 자체를 전부 없애줘"; before, only the regular
    /// waves' swarm music was off, WaveMusic). Every sound the game plays ends in DXSoundSystem.PlaySound(DXSound), the one
    /// step the JIT does not inline (the ones above it are AggressiveInlining); there a file of the Music folder (swarm
    /// music, countdowns, the start and end jingles) plays nothing while a They Hunger level runs. The main menu keeps its
    /// music. Sound only: nothing of the simulation changes (the game handles a sound id of 0 as "not playing").
    /// </summary>
    internal static class GameMusic
    {
        private static int _logged;

        private static bool IsMusic(string file) =>
            file != null && (file.IndexOf("Sounds\\Music\\", StringComparison.OrdinalIgnoreCase) >= 0
                             || file.IndexOf("Sounds/Music/", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool InGame()
        {
            try { return Founding.Enabled && ZXGame.get_Current()?.CurrentGameSystem is ZXSystem_GameLevel; }
            catch { return false; }
        }

        [HarmonyPatch(typeof(DXSoundSystem), "PlaySound", new[] { typeof(DXSound) })]
        private static class PlayPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXSound soundInfo, ref int __result)
            {
                if (!IsMusic(soundInfo?.Name) || !InGame()) return true;
                if (_logged < 10) { _logged++; Log.Info("GameMusic: not playing " + System.IO.Path.GetFileName(soundInfo.Name)); }
                __result = 0;
                return false;
            }
        }
    }
}
