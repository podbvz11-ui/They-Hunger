using System;
using HarmonyLib;
using ZX;
using ZX.GameSystems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger has no mayors (user 2026-12-11): the building and unit levels take their place. After the level loads
    /// the level's mayor switch is off (the game's own check in OnStartUpdate and our multiplayer vote, Mayors, both read
    /// it) and the mayors button is hidden; its key opens nothing.
    ///
    /// Simulation: every PC loads the same level and turns the switch off at the same point, before the first tick.
    /// </summary>
    internal static class NoMayors
    {
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.LoadLevel))]
        private static class LoadPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                try
                {
                    if (!Founding.Enabled) return;
                    ZXLevelExtension ext = ZXLevelExtension.get_Current();
                    if (ext != null) ext._AllowMayors = false;
                    if (__instance._OButtonMayors != null) __instance._OButtonMayors.Visible = false;
                    ZXLevelState st = ZXLevelState.get_Current();
                    if (st != null) st.set_ChoosingMayor(false);
                    Log.Info("NoMayors: no mayors in a They Hunger game (button " + (__instance._OButtonMayors == null ? "none" : "hidden") + ")");
                }
                catch (Exception ex) { Log.Error("NoMayors: turning the mayors off failed", ex); }
            }
        }

        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.ShowMayorsWindow))]
        private static class WindowPatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => !Founding.Enabled;
        }
    }
}
