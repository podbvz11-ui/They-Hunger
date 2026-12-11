using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ZX.GameSystems;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's regular waves come every few hours, so their "swarm incoming" music never stopped (user 2026-12-11:
    /// "웨이브 오는중의 브금은 안나와도 괜찮을거 같아. 사실상 상시 웨이브라 브금이 멈추질 않아"). ZXLevelEvent.Trigger starts
    /// it for every event with a minimap indicator: there the call is replaced, and for a regular wave (any event that is
    /// not a boss or the final wave) nothing plays. The boss and final waves keep their music and countdown. Sound only:
    /// nothing of the simulation changes (the game stops the music only if it plays, so no end jingle comes either).
    /// </summary>
    internal static class WaveMusic
    {
        [ThreadStatic] private static ZXLevelEvent _triggering;

        public static int Play(SysSoundSystem sound, string file)
        {
            ZXLevelEvent ev = _triggering;
            if (Founding.Enabled && ev != null && !IsBossOrFinal(ev?.Name)) return 0;
            return sound.PlaySwarmMusic(file);
        }

        private static bool IsBossOrFinal(string name) =>
            name != null && (name == ZombieBase.FinalWave || name.StartsWith(ZombieBase.BossWave, StringComparison.Ordinal));

        [HarmonyPatch(typeof(ZXLevelEvent), nameof(ZXLevelEvent.Trigger))]
        private static class TriggerPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZXLevelEvent __instance) => _triggering = __instance;

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception)
            {
                _triggering = null;
                return __exception;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                MethodInfo music = AccessTools.Method(typeof(SysSoundSystem), nameof(SysSoundSystem.PlaySwarmMusic));
                MethodInfo ours = AccessTools.Method(typeof(WaveMusic), nameof(Play));
                int n = 0;
                foreach (CodeInstruction ci in instructions)
                {
                    if (ci.operand is MethodInfo m && m == music && (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt))
                    {
                        n++;
                        yield return new CodeInstruction(OpCodes.Call, ours).MoveLabelsFrom(ci);
                        continue;
                    }
                    yield return ci;
                }
                Log.Info("WaveMusic: " + n + " swarm music call(s) in ZXLevelEvent.Trigger");
            }
        }
    }
}
