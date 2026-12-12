using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ZX;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger drops the game's spacing rules for buildings (user 2026-12-11: "모든 건물 셀 제한 삭제", e.g. a mill
    /// four cells from any other mill) and lets players build with zombies near:
    ///  - Structure.CanBePlacedAtSubCell (the ghost and, again, the build order on every PC): no distance to buildings of
    ///    the same kind (SameBuildingMargin), no margin around buildings (BuildingMargin, its own and the others'), and no
    ///    diagonal rule (DisableDiagonalBuilding). The terrain, energy and resource-area rules stay;
    ///  - Structure.CanBeBuiltAtCell (the ghost only; the order never checks it): the free cells a building wants around
    ///    it (ReasonFreeAccess, ReasonBlockAccess), the distance to oil (ReasonTooCloseToOil) and the enemies near
    ///    (ReasonEnemies) no longer refuse. These are its last checks, so a refusal with one of their reasons means
    ///    every earlier check (terrain, walls three rows deep) passed.
    /// Simulation: Founding.Enabled is the same on every PC, so every PC accepts the same build orders.
    /// </summary>
    internal static class BuildAnywhere
    {
        public static int Margin(int margin) => Founding.Enabled ? 0 : margin;

        public static bool Diagonal(bool disabled) => !Founding.Enabled && disabled;

        [HarmonyPatch(typeof(Structure), nameof(Structure.CanBePlacedAtSubCell))]
        private static class SpacingPatch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                MethodInfo same = AccessTools.PropertyGetter(typeof(ZXEntityDefaultParams), nameof(ZXEntityDefaultParams.SameBuildingMargin));
                MethodInfo margin = AccessTools.PropertyGetter(typeof(ZXEntityDefaultParams), nameof(ZXEntityDefaultParams.BuildingMargin));
                MethodInfo diagonal = AccessTools.PropertyGetter(typeof(ZXEntityDefaultParams), nameof(ZXEntityDefaultParams.DisableDiagonalBuilding));
                MethodInfo toMargin = AccessTools.Method(typeof(BuildAnywhere), nameof(Margin));
                MethodInfo toDiagonal = AccessTools.Method(typeof(BuildAnywhere), nameof(Diagonal));
                int margins = 0, diagonals = 0;
                foreach (CodeInstruction ci in instructions)
                {
                    yield return ci;
                    if (ci.operand is MethodInfo m && (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt))
                    {
                        if (m == same || m == margin) { margins++; yield return new CodeInstruction(OpCodes.Call, toMargin); }
                        else if (m == diagonal) { diagonals++; yield return new CodeInstruction(OpCodes.Call, toDiagonal); }
                    }
                }
                Log.Info("BuildAnywhere: " + margins + " building margin read(s) and " + diagonals + " diagonal rule read(s) in Structure.CanBePlacedAtSubCell");
            }
        }

        private static HashSet<string> _allowed;

        [HarmonyPatch(typeof(Structure), nameof(Structure.CanBeBuiltAtCell))]
        private static class GhostPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref bool __result)
            {
                if (__result || !Founding.Enabled) return;
                if (_allowed == null)
                {
                    _allowed = new HashSet<string>();
                    foreach (string id in new[] { "ReasonFreeAccess", "ReasonBlockAccess", "ReasonTooCloseToOil", "ReasonEnemies" })
                    {
                        try { _allowed.Add(string.Format(ZXEntity.W(id))); } catch { }
                    }
                }
                string why = ZXEntity.MessageForCannotBuildInCurrentCell;
                if (why == null || !_allowed.Contains(why)) return;
                __result = true;
                ZXEntity.MessageForCannotBuildInCurrentCell = null;
            }
        }
    }
}
