using System;
using HarmonyLib;
using ZX;
using ZX.Components;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// The host's resource multiplier (user, 2026-12-01: multiplayer games, versus above all, get going faster). In
    /// balance, for every settlement alike:
    ///  - income: what buildings and the Command Center bring in per period (wood, stone, iron, oil, gold), when positive;
    ///    costs and upkeep stay as they are;
    ///  - capacity: food, energy, workers and resource storage;
    ///  - the start stock of a new map.
    /// Simulation: every PC gets the same factor with the game start (S.START), and replays and saves record it.
    /// </summary>
    internal static class ResourceBoost
    {
        public static float Factor { get; private set; } = 1f;
        private static bool _boostStart, _startDone;

        /// <summary>
        /// Below 1 (user 2026-12-12: "방설정에서 자원 획득량을 낮추는 설정"): only the income is lowered; capacity (food, energy,
        /// workers, storage) and the start stock stay the game's, so a harder economy does not also starve the houses.
        /// </summary>
        public static readonly float[] Choices = { 0.5f, 0.6f, 0.7f, 0.8f, 0.9f, 1f, 1.5f, 2f, 3f };

        public static string Label(float f) => "x" + f.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Level load of a session game (every PC): the game's factor; a new map also boosts its start stock.</summary>
        public static void Configure(float factor, bool newMap)
        {
            Factor = factor > 0 ? factor : 1f;
            _boostStart = newMap && Factor > 1f; // a lower factor keeps the start stock
            _startDone = false;
            if (Factor != 1f) Log.Info("ResourceBoost: resources " + Label(Factor) + (Factor < 1f ? " (income only)" : newMap ? " (start stock too)" : ""));
        }

        public static void Off() { Factor = 1f; _boostStart = false; }

        private static int Scale(int v) => (int)Math.Round(v * Factor);

        /// <summary>Logic thread, end of tick 1: the start stock of every settlement (new maps only).</summary>
        public static void OnTickEnd(long tick)
        {
            if (tick == 300 || tick == 900) LogEconomy(tick);
            if (!_boostStart || _startDone || tick < 1) return;
            _startDone = true;
            if (Settlements.Active)
            {
                int before = Economy.Loaded;
                try { for (int s = 1; s <= Settlements.Count; s++) { Economy.Ensure(s); BoostStock(ZXLevelState.get_Current()); } }
                finally { Economy.Ensure(before); }
            }
            else BoostStock(ZXLevelState.get_Current());
            Log.Info("ResourceBoost: start stock " + Label(Factor) + " at tick " + tick);
        }

        private static void LogEconomy(long tick)
        {
            string One(ZXLevelState st) => "gold " + st.Gold + " wood " + st.Wood + " stone " + st.Stone + " food " + st._TotalFood + " energy " + st._TotalEnergy
                                           + " workers " + st._TotalWorkers + " storage " + st._TotalResourcesStorage;
            var parts = new System.Collections.Generic.List<string>();
            if (Settlements.Active)
            {
                int before = Economy.Loaded;
                try { for (int s = 1; s <= Settlements.Count; s++) { Economy.Ensure(s); parts.Add("s" + s + ": " + One(ZXLevelState.get_Current())); } }
                finally { Economy.Ensure(before); }
            }
            else if (ZXLevelState.get_Current() != null) parts.Add(One(ZXLevelState.get_Current()));
            Log.Info("ResourceBoost " + Label(Factor) + " at tick " + tick + ": " + string.Join("; ", parts));
        }

        private static void BoostStock(ZXLevelState st)
        {
            if (st == null) return;
            st.Wood = Scale(st.Wood); st.Stone = Scale(st.Stone); st.Iron = Scale(st.Iron); st.Oil = Scale(st.Oil); st.Gold = Scale(st.Gold);
        }

        [ThreadStatic] private static int _inGenerator;

        [HarmonyPatch(typeof(CResourceGenerator), nameof(CResourceGenerator.Entity_EventOnUpdate))]
        private static class GeneratorPatch
        {
            [HarmonyPrefix] private static void Prefix() => _inGenerator++;
            [HarmonyFinalizer] private static void Finalizer() => _inGenerator--;
        }

        [HarmonyPatch]
        private static class IncomePatch
        {
            private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                foreach (string name in new[] { "AddWood", "AddStone", "AddIron", "AddOil", "AddGold" })
                    yield return AccessTools.Method(typeof(ZXLevelState), name, new[] { typeof(int) });
            }

            [HarmonyPrefix]
            private static void Prefix(ref int value)
            {
                if (_inGenerator > 0 && Factor != 1f && value > 0) value = Scale(value);
            }
        }

        [HarmonyPatch(typeof(ZXLevelState), nameof(ZXLevelState.UpdateResourcesStats))]
        private static class CapacityPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXLevelState __instance, bool __runOriginal)
            {
                // Only after the game's own count (per settlement, Economy calls it once for each; its outer call skips it).
                if (!__runOriginal || Factor <= 1f) return; // a lower factor lowers only the income
                __instance._TotalFood = Scale(__instance._TotalFood);
                __instance._TotalEnergy = Scale(__instance._TotalEnergy);
                __instance._TotalWorkers = Scale(__instance._TotalWorkers);
                __instance._TotalResourcesStorage = Scale(__instance._TotalResourcesStorage);
            }
        }
    }
}
