using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using TABMultiplayer.Settlements;
using ZX;
using ZX.Entities;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Test only (ini TestDemoCamera, for the play video, user 2026-12-13): a camera that glides on every drawn frame.
    ///   "follow[,width[,widthAfter]]": the own start unit as it walks, then its Command Center once founded;
    ///   "entrance[,width[,dx,dy]]": the own stronghold's entrance (the middle of its entrance cells, moved dx, dy cells).
    /// View only: it moves the camera, never the simulation (every player has their own camera anyway).
    /// </summary>
    internal static class DemoCamera
    {
        private static PointF? _at;
        private static float _width;
        private static int _logs;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                string spec = DeterminismTest.CurrentConfig?.TestDemoCamera;
                if (string.IsNullOrWhiteSpace(spec) || !DeterminismTest.LevelReady || !Founding.Enabled) { _at = null; return; }
                try { Glide(spec); }
                catch (Exception ex) { if (_logs++ < 5) Log.Error("DemoCamera failed", ex); }
            }
        }

        private static float Arg(string[] p, int i, float fallback) =>
            p.Length > i && float.TryParse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;

        private static void Glide(string spec)
        {
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            if (level?.Scene == null) return;
            string[] p = spec.Split(',');
            int s = Math.Max(1, Founding.SettlementOf(Net.Lockstep.LocalPlayer));
            CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>()
                .Where(c => !c.Disposed && BuildingLevels.OwnerOf(c) == s).OrderBy(c => c.ID).FirstOrDefault();
            PointF? world = null;
            float width;
            if (p[0].Trim().Equals("entrance", StringComparison.OrdinalIgnoreCase))
            {
                width = Arg(p, 1, 36f);
                if (cc == null) return;
                var doors = Founding.EntranceCellsOf(cc.Cell);
                if (doors.Count == 0) return;
                world = new PointF((float)doors.Average(d => d.X) + 0.5f + Arg(p, 2, 0f), (float)doors.Average(d => d.Y) + 0.5f + Arg(p, 3, 0f));
            }
            else
            {
                width = cc != null ? Arg(p, 2, Arg(p, 1, 22f)) : Arg(p, 1, 22f);
                DXEntity follow = cc != null ? (DXEntity)cc : Founding.StartUnit(s);
                if (follow == null) return;
                world = follow.Position;
            }
            PointF target = DXWorldGrid.ScenePointFromWorldPoint(world.Value);
            if (_at == null) { _at = target; _width = width; }
            else
            {
                // A soft follow: a few percent of the way each frame (about 1 s to settle at 60 frames per second).
                const float k = 0.06f;
                _at = new PointF(_at.Value.X + (target.X - _at.Value.X) * k, _at.Value.Y + (target.Y - _at.Value.Y) * k);
                _width += (width - _width) * k * 0.5f;
            }
            level.Scene.SetCameraCenter(_at.Value, _width);
            // A new map's opening zoom keeps steering the camera to its end area: end it where ours is.
            if (ZXSystem_GameLevel._ShowNewGameAnimation) level._NewGameAnimationFinalArea = level.Scene.CameraArea;
            if (_logs == 0) { _logs = 1; Log.Info("DemoCamera: " + spec + " for settlement " + s + ", first at " + level.Scene.CameraArea); }
        }
    }
}
