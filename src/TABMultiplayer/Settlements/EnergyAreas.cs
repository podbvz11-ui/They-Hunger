using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Energy areas are exclusive (user, 2026-12-04: "ook in coop mogen de 2 spelers hun gebouwen niet in elkaars energy
    /// gebied zetten, en mogen deze gebieden ook niet overlappen"). In every game with more than one settlement (co-op and
    /// versus; "One settlement" shares everything and has no settlements here):
    ///  1. no building of any kind (walls, gates and traps too) may have a cell in another settlement's energy area;
    ///  2. a building that gives energy (EnergyTransferRadius > 0: Command Center, energy towers, power plants, ...) may
    ///     not be placed where the area it would give overlaps another settlement's energy area.
    /// "Another settlement's energy area" = the powered cells of its own grid (EnergyGrids) plus the circle every one of its
    /// energy buildings gives or will give (under construction, not connected yet, or placed this tick and not in the world
    /// yet), with the game's own circle (radius + 1) and blocking terrain. The circles make the rule hold also for two
    /// placements before the grids catch up. A fallen settlement's area no longer counts.
    ///
    /// Where: a prefix of Structure.CanBePlacedAtSubCell, the per-cell check of both the placement cursor (red cell, the
    /// game's "cannot build" message) and Build.PerformBuild when an order is applied (refused like an occupied cell).
    /// The cursor checks for the local player's settlement; the order for the settlement of the player who gave it
    /// (Settlements.Context, set by Lockstep while it applies the order), from simulation data only (grids, owners,
    /// entities, terrain), so every PC refuses the same order. The result is a yes/no: no iteration order decides it.
    /// </summary>
    internal static class EnergyAreas
    {
        public const string MessageInArea = "다른 정착지의 에너지 구역입니다";
        public const string MessageOverlap = "에너지 구역이 다른 정착지의 구역과 겹칩니다";

        /// <summary>Orders refused in the simulation (tests): a cell in another area / an overlapping area.</summary>
        public static long RefusedInArea, RefusedOverlap;

        private struct Source
        {
            public Point Cell;
            public int Radius; // the game's circle: EnergyTransferRadius + 1
            public bool CommandCenter;
        }

        /// <summary>Energy buildings placed by an order but not in the world yet (they enter at the next frame start).</summary>
        private static readonly List<KeyValuePair<Building, int>> Pending = new List<KeyValuePair<Building, int>>();
        private static readonly object Gate = new object();

        [ThreadStatic] private static List<Source> _sources;
        private static int _uiErrors;

        /// <summary>Every game start (Settlements.Configure): no state survives a level load.</summary>
        public static void Reset()
        {
            lock (Gate) Pending.Clear();
            RefusedInArea = 0;
            RefusedOverlap = 0;
            _uiErrors = 0;
        }

        /// <summary>
        /// 0 = allowed; 1 = cell (x, y) lies in another settlement's energy area; 2 = the energy area <paramref name="entity"/>
        /// would give at its cell overlaps another settlement's. <paramref name="own"/> = the settlement that builds.
        /// </summary>
        public static int Check(ZXEntity entity, int x, int y, int own)
        {
            if (!Settlements.Active || own <= 0 || entity == null) return 0;
            return Check(entity.get_Params().EnergyTransferRadius, entity.Cell, entity is CommandCenter, x, y, own);
        }

        /// <summary>
        /// The same for a building that is not an entity yet (Settlements.BuildDestroyGuard): <paramref name="radius"/> = its
        /// EnergyTransferRadius, <paramref name="c"/> = its cell (the centre cell of its area). x &lt; 0 checks the overlap only.
        /// </summary>
        public static int Check(int radius, Point c, bool cc, int x, int y, int own)
        {
            if (!Settlements.Active || own <= 0) return 0;
            int n = DXWorldGrid.NCells;
            if (n <= 0) return 0;
            List<Source> sources = CollectSources(own);
            ZXTerrainResourceType[,] terrain = ZXLevelState.get_Current()?.get_TerrainResourceCells();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            if (x >= 0 && y >= 0 && x < n && y < n && InOtherArea(x, y, own, sources, terrain, level)) return 1;

            if (radius <= 0) return 0;
            // The game's circle (SysMiniMapUpdater.RebuildEnergyMap: DXHelper_Circle.ProcessCells with radius + 1).
            int r = radius + 1, r2 = r * r;
            int x0 = Math.Max(0, c.X - r), x1 = Math.Min(n - 1, c.X + r);
            int y0 = Math.Max(0, c.Y - r), y1 = Math.Min(n - 1, c.Y + r);
            if (x0 > x1 || y0 > y1) return 0;
            // Only the sources whose circle can reach this one.
            var near = new List<Source>(sources.Count);
            foreach (Source s in sources)
                if (s.Cell.X + s.Radius >= x0 && s.Cell.X - s.Radius <= x1 && s.Cell.Y + s.Radius >= y0 && s.Cell.Y - s.Radius <= y1) near.Add(s);
            for (int i = x0; i <= x1; i++)
            {
                int dx = i - c.X;
                for (int j = y0; j <= y1; j++)
                {
                    int dy = j - c.Y;
                    if (dx * dx + dy * dy >= r2 || Blocked(i, j, cc, terrain, level)) continue;
                    if (InOtherArea(i, j, own, near, terrain, level)) return 2;
                }
            }
            return 0;
        }

        private static bool InOtherArea(int x, int y, int own, List<Source> sources, ZXTerrainResourceType[,] terrain, ZXSystem_GameLevel level)
        {
            for (int s = 1; s <= Settlements.Count; s++)
            {
                if (s == own || Defeat.HasFallen(s)) continue;
                uint[,] layer = EnergyGrids.LayerOf(s);
                if (layer != null && x < layer.GetLength(0) && y < layer.GetLength(1) && layer[x, y] != 0) return true;
            }
            foreach (Source src in sources)
            {
                int dx = x - src.Cell.X, dy = y - src.Cell.Y;
                if (dx * dx + dy * dy < src.Radius * src.Radius && !Blocked(x, y, src.CommandCenter, terrain, level)) return true;
            }
            return false;
        }

        /// <summary>The game's own rule for cells energy does not reach (SysMiniMapUpdater.IsCellBlockingEnergy).</summary>
        private static bool Blocked(int x, int y, bool commandCenter, ZXTerrainResourceType[,] terrain, ZXSystem_GameLevel level)
        {
            if (terrain != null && x < terrain.GetLength(0) && y < terrain.GetLength(1))
            {
                ZXTerrainResourceType t = terrain[x, y];
                if (t == ZXTerrainResourceType.Sea || t == ZXTerrainResourceType.Mountain || t == ZXTerrainResourceType.Wood) return true;
            }
            return !commandCenter && level != null && !level.IsCellInBuildableLimit(x, y);
        }

        /// <summary>Every energy building of the other (not fallen) settlements, built or not, plus those placed this tick.</summary>
        private static List<Source> CollectSources(int own)
        {
            List<Source> list = _sources ?? (_sources = new List<Source>(256));
            list.Clear();
            int count = Settlements.Count;
            // A set without order: only a yes/no comes out of these sources, so the order does not matter.
            HashSet<DXComponent> set = DXGame.Current?.ComponentsOfTypeSet<CEnergyTransferer>();
            if (set != null)
            {
                foreach (DXComponent comp in set)
                {
                    if (!(comp is CEnergyTransferer t) || !(t.Entity is Building b) || b.Disposed) continue;
                    int owner = Settlements.OwnerOf(b);
                    if (owner <= 0 || owner == own || owner > count || Defeat.HasFallen(owner)) continue;
                    int radius = b.get_Params().EnergyTransferRadius;
                    if (radius <= 0) continue;
                    list.Add(new Source { Cell = b.Cell, Radius = radius + 1, CommandCenter = b is CommandCenter });
                }
            }
            lock (Gate)
            {
                Pending.RemoveAll(p => p.Key == null || p.Key.Disposed || p.Key.InScene);
                foreach (var p in Pending)
                {
                    if (p.Value == own || Defeat.HasFallen(p.Value)) continue;
                    int radius = p.Key.get_Params().EnergyTransferRadius;
                    if (radius > 0) list.Add(new Source { Cell = p.Key.Cell, Radius = radius + 1, CommandCenter = p.Key is CommandCenter });
                }
            }
            return list;
        }

        /// <summary>The settlement a placement check is for; 0 = no rule (simulation without a settlement, spectator).</summary>
        private static int Builder()
        {
            int ctx = Settlements.Context;
            if (ctx > 0) return ctx;
            // Simulation without a settlement (a level script): never the local player's, that differs per PC.
            if (Determinism.EnergyPreviewGuard.InSimulation || Settlements.ApplyingOrder) return 0;
            return Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
        }

        [HarmonyPatch(typeof(Structure), nameof(Structure.CanBePlacedAtSubCell))]
        private static class PlaceAtSubCellPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(Structure __instance, int x, int y, ref bool __result)
            {
                if (!Settlements.Active) return true;
                bool sim = Determinism.EnergyPreviewGuard.InSimulation || Settlements.ApplyingOrder;
                int own = Builder();
                if (own <= 0) return true;
                int why;
                try { why = Check(__instance, x, y, own); }
                catch (Exception ex)
                {
                    // UI next to a running tick can see a collection change: the order decides in the tick anyway.
                    if (sim || ++_uiErrors <= 3) Log.Error("EnergyAreas: placement check failed" + (sim ? " (simulation)" : " (cursor)"), ex);
                    return true;
                }
                if (why == 0) return true;
                ZXEntity.MessageForCannotBuildInCurrentCell = why == 1 ? MessageInArea : MessageOverlap;
                __result = false;
                if (sim)
                {
                    if (why == 1) RefusedInArea++; else RefusedOverlap++;
                    Log.Info("EnergyAreas: refused a " + __instance.GetType().Name + " of settlement " + own + " at " + __instance.CellArea
                             + (why == 1 ? ": cell " + x + "," + y + " lies in another settlement's energy area" : ": its energy area would overlap another settlement's"));
                }
                return false;
            }
        }

        /// <summary>An energy building placed by an order counts at once, before it enters the world at the next frame start.</summary>
        [HarmonyPatch(typeof(Build), nameof(Build.PerformBuild))]
        private static class PerformBuildPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity __result)
            {
                if (!Settlements.Active || !(__result is Building b) || b.InScene) return;
                int s = Settlements.Context;
                if (s <= 0 || b.get_Params().EnergyTransferRadius <= 0) return;
                lock (Gate) Pending.Add(new KeyValuePair<Building, int>(b, s));
            }
        }
    }
}
