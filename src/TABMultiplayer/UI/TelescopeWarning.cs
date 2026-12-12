using System;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// The Great Telescope (Command Center upgrade) reveals the whole map, so every zombie on it gets drawn: on very big maps
    /// that costs a lot of frames per second. It stays allowed, but on big maps a yes/no warning comes first (user,
    /// 2026-12-02: "own risk"). UI only: the click goes on unchanged after "Yes".
    /// </summary>
    internal static class TelescopeWarning
    {
        private const int BigMapCells = 256;
        private static bool _confirmed;

        /// <summary>The warning itself (also the ui-check command "telescope").</summary>
        internal static void Ask(Action onYes)
        {
            string name = Name();
            ZXMessageBox.AskYesNo(name,
                name + "은(는) 맵 전체를 드러내므로 맵의 모든 좀비가 화면에 그려집니다. 아주 큰 맵에서는 모든 플레이어의 PC에서 "
                + "초당 프레임이 크게 떨어질 수 있습니다. 위험을 감수해야 합니다. 그래도 건설하시겠습니까?",
                onYes, null);
        }

        /// <summary>The building's name as the game shows it (its own translation), so the warning matches the build button.</summary>
        private static string Name()
        {
            try
            {
                string name = ZXGame.get_Current()?.GetParamsFromEntityType(typeof(TheGreatTelescope))?.Name;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch (Exception ex) { Log.Error("TelescopeWarning: no name", ex); }
            return "거대 망원경";
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel._CommandsManager_OnOptionActivated))]
        private static class ClickPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ZXSystem_GameLevel __instance, ZXControlCommand cc)
            {
                try
                {
                    if (_confirmed || !(cc?.Tag is Build build) || build.EntityType != typeof(TheGreatTelescope)) return true;
                    if (DXWorldGrid.NCells < BigMapCells) return true;
                    Ask(() =>
                    {
                        _confirmed = true;
                        try { __instance._CommandsManager_OnOptionActivated(cc); }
                        finally { _confirmed = false; }
                    });
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("TelescopeWarning failed", ex);
                    return true;
                }
            }
        }
    }
}
