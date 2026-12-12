using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's wave zombies move at a runner's speed (user 2026-12-11: "걸어오는 좀비 ... 이동속도를 뛰어오는 좀비정도의
    /// 이동속도로"). The slow kinds (the infected elders and adults walk 0.13 and run 0.4) took most of a day to cross the
    /// map, so waves piled up on the way and seemed stuck (wave diagnostics 2026-12-11: 14-60 wave zombies, on average
    /// 40-50 cells from the stronghold, all of them moving).
    ///
    /// CMovable.OnUpdate takes the frame's speed from GetCurrentSpeed (marked for inlining, so it is replaced at its one
    /// call): for a wave zombie (AttackCommandCenter) slower than <see cref="RunnerSpeed"/> in its mode, the speed is
    /// raised to it, the terrain factor kept. Jumps and the giants and mutants (bosses, slow on purpose) keep theirs.
    /// Simulation: from the entity's data and state only, the same on every PC.
    /// </summary>
    internal static class WaveSpeed
    {
        /// <summary>The colonist zombies' (ZombieWorkerA/B) run speed.</summary>
        public const float RunnerSpeed = 1.75f;

        public static float Speed(CMovable m)
        {
            float speed = m.GetCurrentSpeed();
            if (!Founding.Enabled || !(m.Entity is Zombie z) || !z.AttackCommandCenter) return speed;
            ZXEntityDefaultParams p = z.get_Params();
            if (p == null) return speed;
            float own;
            switch (m._MovementMode)
            {
                case CMovable.TMovementMode.Walk: own = p.WalkSpeed; break;
                case CMovable.TMovementMode.WalkFast: own = p.WalkSpeed * 2f; break;
                case CMovable.TMovementMode.Run: own = p.RunSpeed; break;
                default: return speed;
            }
            if (own <= 0f || own >= RunnerSpeed || IsBoss(z)) return speed;
            return speed * (RunnerSpeed / own);
        }

        private static readonly Dictionary<string, bool> Bosses = new Dictionary<string, bool>();

        private static bool IsBoss(Zombie z)
        {
            string name = z.Template?.Name ?? "";
            lock (Bosses)
            {
                if (!Bosses.TryGetValue(name, out bool boss))
                    Bosses[name] = boss = name.Contains("Giant") || name.Contains("Mutant");
                return boss;
            }
        }

        [HarmonyPatch(typeof(CMovable), nameof(CMovable.OnUpdate))]
        private static class SpeedPatch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                MethodInfo current = AccessTools.Method(typeof(CMovable), nameof(CMovable.GetCurrentSpeed));
                MethodInfo ours = AccessTools.Method(typeof(WaveSpeed), nameof(Speed));
                int n = 0;
                foreach (CodeInstruction ci in instructions)
                {
                    if (ci.operand is MethodInfo mi && mi == current && (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt))
                    {
                        n++;
                        yield return new CodeInstruction(OpCodes.Call, ours).MoveLabelsFrom(ci);
                        continue;
                    }
                    yield return ci;
                }
                Log.Info("WaveSpeed: " + n + " speed read(s) in CMovable.OnUpdate");
            }
        }
    }
}
