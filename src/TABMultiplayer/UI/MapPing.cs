using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Net;
using ZX;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Map ping (to-do phase E): Alt + left click on the map shows every player a radar pulse there, on the minimap
    /// (the game's own minimap event animation) and on the map itself, plus a line in the chat. Pure presentation:
    /// it goes through the lobby layer (Session.MapPing), never through lockstep, and adds nothing to the level state
    /// (the game's minimap indicators are part of the save, so they are not used).
    /// </summary>
    internal static class MapPing
    {
        private const int ShowMs = 6000;

        public static int Received;

        public static void Init() => Session.Pinged += OnPinged;

        /// <summary>Alt + left click on the map: ping instead of selecting.</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel._OWorld_MouseLeftDown))]
        private static class WorldClickPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ZXSystem_GameLevel __instance)
            {
                try
                {
                    if (!Lockstep.Active || Lockstep.PeerGone || Session.Current != Session.Phase.InGame) return true;
                    if (!DXInputState.Current.IsKeyPressed(DXKeys.Menu)) return true; // Alt
                    Point cell = __instance._MouseCell;
                    Session.MapPing(cell.X, cell.Y);
                    Log.Info("MapPing: sent cell " + cell.X + "," + cell.Y);
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("MapPing: click failed", ex);
                    return true;
                }
            }
        }

        private static bool _minimapWasDown;

        /// <summary>Alt + left click on the minimap: ping that spot (the minimap reads the mouse in its Update).</summary>
        [HarmonyPatch(typeof(ZX.GUI.OMiniMap), nameof(ZX.GUI.OMiniMap.Update))]
        private static class MiniMapPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ZX.GUI.OMiniMap __instance)
            {
                try
                {
                    bool down = DXMouseState.Current.LeftButtonPressed;
                    bool pressed = down && !_minimapWasDown;
                    _minimapWasDown = down;
                    if (!Lockstep.Active || Lockstep.PeerGone || Session.Current != Session.Phase.InGame) return true;
                    if (!DXInputState.Current.IsKeyPressed(DXKeys.Menu)) return true; // Alt
                    if (!__instance.PixelArea.Contains(DXMouseState.Current.WindowPosition)) return true;
                    if (pressed)
                    {
                        PointF p = __instance.PixelPointToObjectPoint(DXMouseState.Current.WindowPosition);
                        p = DXHelper_Point.ChangeCoordinates(p, __instance.InnerArea, __instance._LevelArea);
                        Point cell = DXWorldGrid.CellFromPoint(DXWorldGrid.WorldPointFromScenePoint(p));
                        Session.MapPing(cell.X, cell.Y);
                        Log.Info("MapPing: sent cell " + cell.X + "," + cell.Y + " (minimap)");
                    }
                    return false; // with Alt held over the minimap: no camera jump
                }
                catch (Exception ex)
                {
                    Log.Error("MapPing: minimap click failed", ex);
                    return true;
                }
            }
        }

        private static void OnPinged(int player, int x, int y)
        {
            Received++;
            Log.Info("MapPing: player " + player + " pinged cell " + x + "," + y);
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            if (level == null || !Determinism.DeterminismTest.LevelReady) return;
            var cell = new Point(x, y);
            try { level._OMiniMap?.ShowEvent(cell, "", null, ShowMs); }
            catch (Exception ex) { Log.Error("MapPing: minimap pulse failed", ex); }
            try { WorldPulse(level, cell); }
            catch (Exception ex) { Log.Error("MapPing: map pulse failed", ex); }
            InGameChat.AddLocalLine(player == Lockstep.LocalPlayer ? "맵에 핑을 찍었습니다." : NameOf(player) + "님이 맵에 핑을 찍었습니다.");
        }

        /// <summary>The minimap's radar image, pulsing on the map for a few seconds.</summary>
        private static void WorldPulse(ZXSystem_GameLevel level, Point cell)
        {
            DXIsometricGridObject world = level._OWorld;
            if (world == null) return;
            var o = new DXObject();
            Images.Interface.get__MinimapRadar().SetImageFor(o);
            o.BlendMode = DXObject.TBlendMode.Add;
            o.MouseClickInteractionEnabled = false;
            // About 6 cells wide: in the isometric view +x-y runs horizontally.
            o.Width = Math.Abs(DXWorldGrid.ScenePointFromWorldCell(cell.X + 3, cell.Y - 3).X - DXWorldGrid.ScenePointFromWorldCell(cell.X - 3, cell.Y + 3).X);
            o.Height = o.Width / 2f; // flat on the isometric ground
            o.Z = 1;
            world.IsometricMiddle.AddObject(o);
            o.Center = DXWorldGrid.ScenePointFromWorldCell(cell);
            DXClip life = o.Animation.NewClip(loop: false, removeObjectWhenFinished: true);
            life.NewTransition(ShowMs);
            o.Animation.FollowGameSpeed = false;
            DXClip pulse = o.Animation.NewClip(loop: true);
            DXTransition t = pulse.NewTransition(500);
            t.RangeScalingXY = new DXRange<float?>(0.7f, 1.3f);
            t.RangeBrightness = new DXRange<float?>(1f, 1.5f);
            pulse.Transitions.Add(t.GetInverse());
            Log.Info("MapPing: map pulse at " + o.Center + ", size " + o.Size + ", parent " + world.IsometricMiddle.GetType().Name);
        }

        private static string NameOf(int player)
        {
            string name = player >= 1 && player <= Session.Slots.Length ? Session.Slots[player - 1].Name : "";
            return string.IsNullOrWhiteSpace(name) ? "플레이어 " + player : name;
        }

        // ---------------- test hook ----------------

        private static readonly System.Diagnostics.Stopwatch Poll = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>run-tests.ps1 -Actions "..:N:PingTest": ping the cell of the selected entity (or the map centre).</summary>
        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (Poll.ElapsedMilliseconds < 500) return;
                Poll.Restart();
                try
                {
                    string path = Path.Combine(ModEntry.DataPath, "pingtest" + Instance.FileSuffix + ".trigger");
                    if (!File.Exists(path)) return;
                    File.Delete(path);
                    DXEntity e = DXGame.Current.EntitiesOfType(typeof(ZX.Entities.CommandCenter)).FirstOrDefault() ?? ZX.Components.CSelectable.get_CurrentEntitySelected();
                    Point cell = e != null ? e.Cell : new Point(DXLevel.Current.NCells / 2, DXLevel.Current.NCells / 2);
                    Log.Info("PingTest: pinging cell " + cell.X + "," + cell.Y + " (received so far " + Received + ")");
                    Session.MapPing(cell.X, cell.Y);
                }
                catch (Exception ex) { Log.Error("PingTest failed", ex); }
            }
        }
    }
}
