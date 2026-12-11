using System;
using DXVision;
using HarmonyLib;
using ZX.Components;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Alt toggles the life bars (user 2026-12-11): the game shows every building's and unit's life bar only while Alt is
    /// held (ZXSystem_GameLevel sets CLife.DisplayAllLifeMeters each frame from ZXKeyboardCommand.ShowLifeMeters). Now a
    /// press and release of Alt alone turns them on for good, the next one off again. Alt with anything else (Alt + click
    /// is the map ping, Alt + Tab, Alt + F-keys) does not count, and holding Alt still shows them as before.
    ///
    /// UI only: the life bars are drawing, never the simulation.
    /// </summary>
    internal static class LifeBarsToggle
    {
        public static bool On { get; private set; }

        private static bool _altDown, _alone;

        private static bool IsAlt(DXKeys key) => key == DXKeys.Menu || key == DXKeys.LMenu || key == DXKeys.RMenu;

        [HarmonyPatch(typeof(DXGame), "ProcessKeyDown")]
        private static class KeyDownPatch
        {
            [HarmonyPrefix]
            private static void Prefix(DXKeys key)
            {
                if (IsAlt(key))
                {
                    if (!_altDown) { _altDown = true; _alone = true; } // a held key repeats: only its first press counts
                }
                else if (_altDown) _alone = false;
            }
        }

        [HarmonyPatch(typeof(DXGame), "ProcessKeyUp")]
        private static class KeyUpPatch
        {
            [HarmonyPrefix]
            private static void Prefix(DXKeys key)
            {
                if (!IsAlt(key)) return;
                bool toggle = _altDown && _alone;
                _altDown = false;
                _alone = false;
                if (!toggle) return;
                On = !On;
                Log.Info("LifeBarsToggle: life bars always " + (On ? "on" : "off"));
            }
        }

        /// <summary>A mouse button while Alt is down (the map ping): not a toggle.</summary>
        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class MousePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (_altDown && _alone && System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None) _alone = false;
            }
        }

        [HarmonyPatch(typeof(CLife), nameof(CLife.set_DisplayAllLifeMeters))]
        private static class DisplayPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ref bool value)
            {
                if (On) value = true;
            }
        }
    }
}
