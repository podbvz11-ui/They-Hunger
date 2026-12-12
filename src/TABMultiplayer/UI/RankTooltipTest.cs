using System;
using System.Diagnostics;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Test only (ini TestRankTooltip, e.g. "SoldierRegular,Ranger,Sniper,Titan"): once the level is ready, this window
    /// selects one unit of each listed template in turn (6 s each, the lowest ID; selection is local UI) and opens the
    /// tooltip of its veteran/rank field in the unit panel through the game's own OToolTip, as a hover would. For
    /// screenshots of the Expert Veterancy rank tooltip (run-tests -Actions "..:1:Shot"). Logs the field text, whether it
    /// fits its field, and whether the tooltip lies inside the drawn area. Display only: writes nothing of the simulation.
    /// </summary>
    internal static class RankTooltipTest
    {
        private static Stopwatch _clock;
        private static int _logged = -1;

        [HarmonyPatch(typeof(ZXGame), "OnStartFrame")]
        private static class StartFramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                try { Run(); }
                catch (Exception ex) { Log.Error("RankTooltipTest failed", ex); }
            }
        }

        private static void Run()
        {
            string spec = Determinism.DeterminismTest.CurrentConfig?.TestRankTooltip;
            if (string.IsNullOrWhiteSpace(spec) || !Determinism.DeterminismTest.LevelReady) return;
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            if (level?._Features == null) return;
            string[] types = spec.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (types.Length == 0) return;
            if (_clock == null) _clock = Stopwatch.StartNew();
            int step = (int)(_clock.Elapsed.TotalSeconds / 6) % types.Length;
            string type = types[step];

            HumanArmyUnit unit = DXGame.Current.Entities.OfType<HumanArmyUnit>()
                .Where(u => !u.Disposed && (u.Template?.Name ?? u.GetType().Name) == type)
                .OrderBy(u => u.ID).FirstOrDefault();
            if (unit == null) return;
            if (CSelectable.AllSelected.Count != 1 || CSelectable.get_CurrentEntitySelected() != unit)
            {
                CSelectable.UnSelectAll();
                CSelectable cs = unit.get_CSelectable();
                if (cs == null) return;
                cs.Selected = true;
                return; // the panel fills in at the next frame
            }

            ZXFeatureControl field = null;
            foreach (ZXFeatureControl f in level._Features._Features)
                if (f != null && f.ScnObject.Visible && ReferenceEquals(f.ProjectImage, Images.Icons.get__IconFVeteran())) field = f;
            if (field == null || !(field.Help is ZXHelp help)) return;
            OToolTip.Show(help, field.ScnObject, ZXAlignment.MiddleLeft, 0f);

            if (_logged == step || OToolTip.Current == null) return;
            _logged = step;
            DXTextObject text = field._OText;
            float need = text.ComputeWidth();
            // The field reads "2급 34%" (RankPanel); would the full "2계급 34%" fit?
            string longer = text.Text.Length > 1 && char.IsDigit(text.Text[0]) && text.Text[1] == '급' ? text.Text[0] + "계급" + text.Text.Substring(2) : null;
            string longerFit = "";
            if (longer != null)
            {
                string keep = text.Text;
                text.Text = longer;
                longerFit = ", \"" + longer + "\" would need " + text.ComputeWidth().ToString("0") + " px";
                text.Text = keep;
            }
            var area = OToolTip.Current.Area;
            var render = DXScreenParameters.Current.RenderArea;
            bool inside = area.Left >= render.Left && area.Top >= render.Top && area.Right <= render.Right && area.Bottom <= render.Bottom;
            Log.Info("RankTooltipTest: " + type + " #" + unit.ID + " xp " + unit.Experience + ": field \"" + text.Text + "\" needs " + need.ToString("0")
                + " px of " + text.Width.ToString("0") + longerFit + "; tooltip '" + help.Title + "' " + area + " in " + render + (inside ? " (inside)" : " (CLIPPED)")
                + "; " + help.Description.Split('\n').Length + " lines");
        }
    }
}
