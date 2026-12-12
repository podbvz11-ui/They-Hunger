using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Other mods that act on one PC only break a lockstep game. TABHelper (Mods\Taphelper) disperses the selected units
    /// on E, attacks, destroys units and buys resources straight from the keyboard, outside lockstep: the PC that used
    /// it desynced at once (2026-12-10, found through the chat's "e"). User, 2026-12-11: block it in multiplayer.
    ///
    /// From the multiplayer lobby until the player is back to single player, every Harmony patch whose method lives in
    /// such a mod's assembly is taken off; afterwards they go back on with the same owner, priority and order, so the mod
    /// works as before in single player. Switched on the main thread between frames.
    /// </summary>
    internal static class OtherModsGuard
    {
        /// <summary>
        /// Assembly names of the mods that are off in multiplayer. Simple Cheat Console (2026-12-11) runs editor code
        /// (GiveGold, ApplyRules...) from a key on one PC, through its Harmony patch on ZXSystem_GameLevel.OnKeyUp: the same desync.
        /// </summary>
        private static readonly string[] Blocked = { "TABHelper", "SimpleCheatConsole" };

        private sealed class Removed
        {
            public MethodBase Original;
            public string Owner, Kind;
            public MethodInfo Method;
            public int Priority;
            public string[] Before, After;
        }

        private static readonly List<Removed> Off = new List<Removed>();
        private static bool _blocking;

        /// <summary>True while another mod's patches are off (tests, logs).</summary>
        public static bool Blocking => _blocking;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                try { Update(); }
                catch (Exception ex) { Log.Error("OtherModsGuard failed", ex); }
            }
        }

        private static void Update()
        {
            bool want = Lockstep.Active || Session.Current >= Session.Phase.Lobby;
            if (want == _blocking) return;
            if (want) TakeOff(); else PutBack();
        }

        private static bool IsBlocked(MethodInfo m)
        {
            string name = m?.DeclaringType?.Assembly.GetName().Name;
            return name != null && Blocked.Any(b => string.Equals(b, name, StringComparison.OrdinalIgnoreCase));
        }

        private static void TakeOff()
        {
            _blocking = true;
            Off.Clear();
            foreach (MethodBase original in Harmony.GetAllPatchedMethods().ToList())
            {
                Patches info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                Collect(original, info.Prefixes, "prefix");
                Collect(original, info.Postfixes, "postfix");
                Collect(original, info.Transpilers, "transpiler");
                Collect(original, info.Finalizers, "finalizer");
            }
            int failed = 0;
            foreach (Removed r in Off)
            {
                try { new Harmony(r.Owner).Unpatch(r.Original, r.Method); }
                catch (Exception ex) { failed++; Log.Error("OtherModsGuard: taking off " + Describe(r) + " failed", ex); }
            }
            if (Off.Count > 0)
                Log.Info("OtherModsGuard: multiplayer: " + (Off.Count - failed) + " patch(es) of " + string.Join(", ", Off.Select(r => r.Method.DeclaringType.Assembly.GetName().Name).Distinct())
                         + " taken off until single player: " + string.Join(", ", Off.Select(Describe)));
        }

        private static void Collect(MethodBase original, IEnumerable<Patch> patches, string kind)
        {
            foreach (Patch p in patches ?? Enumerable.Empty<Patch>())
                if (IsBlocked(p.PatchMethod))
                    Off.Add(new Removed { Original = original, Owner = p.owner, Kind = kind, Method = p.PatchMethod, Priority = p.priority, Before = p.before, After = p.after });
        }

        private static void PutBack()
        {
            _blocking = false;
            int failed = 0;
            foreach (Removed r in Off)
            {
                try
                {
                    var hm = new HarmonyMethod(r.Method) { priority = r.Priority, before = r.Before, after = r.After };
                    var harmony = new Harmony(r.Owner);
                    switch (r.Kind)
                    {
                        case "prefix": harmony.Patch(r.Original, prefix: hm); break;
                        case "postfix": harmony.Patch(r.Original, postfix: hm); break;
                        case "transpiler": harmony.Patch(r.Original, transpiler: hm); break;
                        case "finalizer": harmony.Patch(r.Original, finalizer: hm); break;
                    }
                }
                catch (Exception ex) { failed++; Log.Error("OtherModsGuard: putting back " + Describe(r) + " failed", ex); }
            }
            if (Off.Count > 0) Log.Info("OtherModsGuard: single player again: " + (Off.Count - failed) + " patch(es) of other mods back on");
            Off.Clear();
        }

        private static string Describe(Removed r) =>
            r.Method.DeclaringType?.Name + "." + r.Method.Name + " (" + r.Kind + " on " + r.Original.DeclaringType?.Name + "." + r.Original.Name + ")";
    }
}
