using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using HarmonyLib;
using ZX;
using ZX.Editor;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// The editor always makes 256x256 maps: ZXModFileCustomLevel's constructor sets Level.NCells = 256 and puts the
    /// command center at (126, 126); Clear Map puts it at (126, 126) again. These patches swap the constants for
    /// calls, so File > New makes a map of <see cref="Setting"/> cells (default 512) with the command center in its middle.
    /// </summary>
    internal static class MapSize
    {
        /// <summary>Size used by File > New. Mods\TheyHungerEditor\new-map-size.txt can set 64..1024; default 512.</summary>
        public static int Setting = 512;

        /// <summary>True only while the editor's File > New runs.</summary>
        public static bool NewMapPending;

        /// <summary>When > 0, the size of the next ZXModFileCustomLevel we build in code.</summary>
        public static int Override;

        public static void ReadSetting()
        {
            try
            {
                string file = Path.Combine(EditorEntry.ModPath, "new-map-size.txt");
                if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out int n) && n >= 64 && n <= 1024)
                    Setting = n;
            }
            catch { }
        }

        public static int CtorCells() => Override > 0 ? Override : NewMapPending ? Setting : 256;

        /// <summary>The vanilla 256 map puts the command center's cell at 126 = 256 / 2 - 2.</summary>
        public static int CtorCenter() => CtorCells() / 2 - 2;

        public static int ClearCenter(FMain form) => (form?.Level?.NCells ?? 256) / 2 - 2;
    }

    [HarmonyPatch(typeof(ZXModFileCustomLevel), MethodType.Constructor)]
    internal static class CustomLevelCtorPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int cells = 0, centers = 0;
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldc_I4 && Convert.ToInt32(ci.operand) == 256)
                {
                    ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(MapSize), nameof(MapSize.CtorCells)); cells++;
                }
                else if (ci.opcode == OpCodes.Ldc_I4_S && Convert.ToInt32(ci.operand) == 126)
                {
                    ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(MapSize), nameof(MapSize.CtorCenter)); centers++;
                }
                yield return ci;
            }
            Log.Write($"ZXModFileCustomLevel ctor patched: {cells} size, {centers} center constants (expected 1 and 2)");
        }
    }

    [HarmonyPatch(typeof(FMain), nameof(FMain._MenuFileNew_Click))]
    internal static class MenuFileNewPatch
    {
        private static void Prefix() => MapSize.NewMapPending = true;

        private static Exception Finalizer(Exception __exception)
        {
            MapSize.NewMapPending = false;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(FMain), nameof(FMain._BClearMap_Click))]
    internal static class ClearMapPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int centers = 0;
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldc_I4_S && Convert.ToInt32(ci.operand) == 126)
                {
                    var self = new CodeInstruction(OpCodes.Ldarg_0);
                    self.labels.AddRange(ci.labels); ci.labels.Clear();
                    self.blocks.AddRange(ci.blocks); ci.blocks.Clear();
                    yield return self;
                    ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(MapSize), nameof(MapSize.ClearCenter));
                    centers++;
                }
                yield return ci;
            }
            Log.Write($"Clear Map patched: {centers} center constants (expected 2)");
        }
    }
}
