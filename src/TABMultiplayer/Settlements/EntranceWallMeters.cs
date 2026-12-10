using System;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger (user 2026-12-11): a player's walls and gates at a stronghold entrance always show their life bar,
    /// not only under the mouse or with Alt held, so a breach coming is seen in time.
    ///
    /// UI only: it changes whether the bar is drawn, nothing of the simulation.
    /// </summary>
    internal static class EntranceWallMeters
    {
        private static bool _failed;

        [HarmonyPatch(typeof(CLife), nameof(CLife.OnUpdateSceneObjectParallel))]
        private static class MeterPatch
        {
            [HarmonyPostfix]
            private static void Postfix(CLife __instance)
            {
                if (_failed || !Founding.Enabled) return;
                try
                {
                    OEntityMeter meter = __instance._OLifeMeter;
                    if (meter == null || !meter.Suppressed || !__instance.IsAlive) return;
                    if (!(__instance.Entity is ZXEntity e) || e.Team != ZXTeamType.Player || !WallLevels.IsWall(e)) return;
                    DXObject so = e.SceneObject;
                    if (so == null || so.Opacity <= 0.2f || !so.IsPixelAreaVisible) return;
                    if (ZXGame.CinematicMode || !DXGame.Current.InputEnabled || DXModalScreen.IsInModal || ZXSystem_GameLevel.DrawingMiniMap) return;
                    if (!SysMiniMapUpdater.Current.IsCellExplored(e.Cell) || !Founding.NearEntrance(e.Cell)) return;
                    meter.FactorValue = __instance.get_LifeFactor();
                    meter.Suppressed = false;
                }
                catch (Exception ex)
                {
                    _failed = true;
                    Log.Error("EntranceWallMeters: showing a wall's life bar failed; off for this run", ex);
                }
            }
        }
    }
}
