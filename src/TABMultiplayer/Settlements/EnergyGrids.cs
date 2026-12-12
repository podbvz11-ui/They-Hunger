using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// An energy grid per settlement (user, 2026-12-01: in co-op and versus a settlement never uses another settlement's
    /// grid; only "One settlement" shares everything). The game keeps one energy map (SysMiniMapUpdater.LayerEnergy) fed by
    /// every Command Center. We keep one map per settlement and point the game's fields at the right one whenever the
    /// economy switches settlement (Economy.Ensure): an entity's own update, a player's order, and the UI phases (the local
    /// player's grid on screen, for the overlay, the minimap and building placement). The world energy pass (once per
    /// update) is done per settlement: only its own Command Center feeds its own buildings, chained over its own buildings.
    /// </summary>
    internal static class EnergyGrids
    {
        private static readonly AccessTools.FieldRef<SysMiniMapUpdater, List<int>> Powered =
            AccessTools.FieldRefAccess<SysMiniMapUpdater, List<int>>("_EnergyPoweredCells");
        private static readonly AccessTools.FieldRef<SysMiniMapUpdater, List<Point>> SupplyCells =
            AccessTools.FieldRefAccess<SysMiniMapUpdater, List<Point>>("_ConnectedSupplyCells");
        private static readonly AccessTools.FieldRef<SysMiniMapUpdater, List<int>> SupplyRadii =
            AccessTools.FieldRefAccess<SysMiniMapUpdater, List<int>>("_ConnectedSupplyRadii");
        private static readonly Action<List<CEnergyTransferer>, List<CEnergyTransferer>> CollectReachable =
            AccessTools.MethodDelegate<Action<List<CEnergyTransferer>, List<CEnergyTransferer>>>(
                AccessTools.Method(typeof(CEnergyTransferer), "CollectReachableTransferers"));
        private static readonly Func<Building, bool> CanConduct =
            AccessTools.MethodDelegate<Func<Building, bool>>(AccessTools.Method(typeof(CEnergyTransferer), "CanConduct"));

        private sealed class Grid
        {
            public uint[,] Layer;
            public List<int> Powered;
            public List<Point> SupplyCells;
            public List<int> SupplyRadii;
        }

        private static SysMiniMapUpdater _owner;
        private static Grid[] _grids;   // index = settlement (0 unused)
        private static int _current;
        private static int[] _versions; // per settlement: bumped whenever its grid changes (display only: EnergyOverlays)
        private static readonly List<long> Signature = new List<long>(512);
        private static readonly List<long> SignaturePrevious = new List<long>(512);

        public static void Reset()
        {
            _owner = null;
            _grids = null;
            _current = 0;
            SignaturePrevious.Clear();
        }

        /// <summary>The game made a new energy map (a new level), or the settlements changed: start again.</summary>
        private static bool Prepare(SysMiniMapUpdater mm)
        {
            if (mm == null || mm.LayerEnergy == null || !Settlements.Active) return false;
            if (ReferenceEquals(mm, _owner) && _grids != null && _grids.Length == Settlements.Count + 1
                && ReferenceEquals(mm.LayerEnergy, _grids[_current].Layer))
                return true;
            int n = mm.LayerEnergy.GetLength(0);
            _grids = new Grid[Settlements.Count + 1];
            for (int s = 1; s <= Settlements.Count; s++)
                _grids[s] = s == 1
                    ? new Grid { Layer = mm.LayerEnergy, Powered = Powered(mm), SupplyCells = SupplyCells(mm), SupplyRadii = SupplyRadii(mm) }
                    : new Grid { Layer = new uint[n, n], Powered = new List<int>(4096), SupplyCells = new List<Point>(256), SupplyRadii = new List<int>(256) };
            _versions = new int[Settlements.Count + 1];
            _owner = mm;
            _current = 1;
            SignaturePrevious.Clear();
            mm.MarkEnergyStale();
            Log.Info("EnergyGrids: " + Settlements.Count + " energy grids of " + n + "x" + n + " cells");
            return true;
        }

        /// <summary>Point the game's energy map at settlement <paramref name="s"/>'s grid (cheap: only references).</summary>
        public static void Use(int s)
        {
            SysMiniMapUpdater mm = SysMiniMapUpdater.Current;
            if (s <= 0 || !Prepare(mm) || s >= _grids.Length || s == _current) return;
            Grid g = _grids[s];
            mm.LayerEnergy = g.Layer;
            Powered(mm) = g.Powered;
            SupplyCells(mm) = g.SupplyCells;
            SupplyRadii(mm) = g.SupplyRadii;
            _current = s;
        }

        /// <summary>The grid the minimap and the overlay draw: always the local player's settlement (no switching).</summary>
        public static uint[,] DisplayLayer(SysMiniMapUpdater mm)
        {
            if (mm == null || _grids == null || !Settlements.Active || !ReferenceEquals(mm, _owner)) return mm?.LayerEnergy;
            int own = Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
            return own > 0 && own < _grids.Length ? _grids[own].Layer : mm.LayerEnergy;
        }

        /// <summary>
        /// The minimap's energy image reads the local grid directly. It is drawn while the logic tick may run next to
        /// the drawing (DeterministicClock.OverlapDrawing) and switch the loaded grid for every settlement's entity.
        /// </summary>
        [HarmonyPatch(typeof(ZX.GUI.OMiniMap), nameof(ZX.GUI.OMiniMap.UpdateLayerEnergy))]
        private static class MiniMapPatch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var field = AccessTools.Field(typeof(SysMiniMapUpdater), nameof(SysMiniMapUpdater.LayerEnergy));
                var call = AccessTools.Method(typeof(EnergyGrids), nameof(DisplayLayer));
                int n = 0;
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.LoadsField(field)) { n++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, call).MoveLabelsFrom(ins).MoveBlocksFrom(ins); continue; }
                    yield return ins;
                }
                Log.Info("EnergyGrids: minimap energy image reads the local grid (" + n + " read(s))");
            }
        }

        public static int Current => _current;

        private static void Bump(int s)
        {
            int[] v = _versions;
            if (v != null && s > 0 && s < v.Length) v[s]++;
        }

        /// <summary>
        /// Changes whenever settlement <paramref name="s"/>'s grid changed (display code rebuilds its picture only then).
        /// Not simulation state: nothing in the tick reads it and it is not hashed.
        /// </summary>
        public static int VersionOf(int s)
        {
            int[] v = _versions;
            return v != null && s > 0 && s < v.Length ? v[s] : 0;
        }

        /// <summary>
        /// Settlement <paramref name="s"/>'s energy map (cell != 0 = powered), or null before the grids exist. Read only;
        /// the same arrays on every PC (EnergyAreas: no building in another settlement's area).
        /// </summary>
        public static uint[,] LayerOf(int s)
        {
            Grid[] grids = _grids;
            if (grids == null || s <= 0 || s >= grids.Length || !ReferenceEquals(SysMiniMapUpdater.Current, _owner)) return null;
            return grids[s].Layer;
        }

        private static int OwnerOf(DXEntity e) => Settlements.OwnerOf(e);

        private static long MakeKey(Point cell, int radius, bool canConduct, bool commandCenter)
            => ((long)(cell.X & 0xFFFF) << 48) | ((long)(cell.Y & 0xFFFF) << 32) | ((long)(radius & 0xFFFF) << 8) | (canConduct ? 1 : 0) | (commandCenter ? 2 : 0);

        private struct Entry
        {
            public CEnergyTransferer Transferer;
            public Building Building;
            public long Key;
            public bool CanConduct;
            public int Owner;
        }

        /// <summary>The world energy pass, per settlement (replaces CEnergyTransferer.RecomputeWorldEnergy).</summary>
        [HarmonyPatch(typeof(CEnergyTransferer), nameof(CEnergyTransferer.RecomputeWorldEnergy))]
        private static class RecomputePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(bool force)
            {
                if (!Settlements.Active) return true;
                SysMiniMapUpdater mm = SysMiniMapUpdater.Current;
                if (mm == null) return false;
                if (!Prepare(mm)) return true;
                int back = _current;
                try { Recompute(mm, force); }
                catch (Exception ex) { Log.Error("EnergyGrids: energy pass failed", ex); }
                finally { Use(back); }
                return false;
            }
        }

        private static void Recompute(SysMiniMapUpdater mm, bool force)
        {
            // Reachability: a building may only be placed on cells you can walk to from "the" Command Center (ZXEntity's
            // placement check, SysMiniMapUpdater.IsCellReachableFromCommandCenter). The game seeds it with its one current
            // Command Center, the first settlement's: a settlement behind cliffs or ice could not build at all (user,
            // 2026-12-04: player 2 could not place buildings at his Command Center, Frozen Highlands). Every player's
            // Command Center seeds it (RebuildReachability sorts the cells: the same map on every PC); each settlement's
            // own energy grid still limits where it can build.
            var reachSeeds = new List<Point>(4);
            CommandCenter levelCc = ZXSystem_GameLevel.get_Current()?.CurrentCommandCenter;
            if (levelCc != null) reachSeeds.Add(levelCc.Cell);
            HashSet<DXEntity> ccs = DXGame.Current.EntitiesOfTypeSet<CommandCenter>();
            if (ccs != null)
                foreach (DXEntity e in ccs)
                    if (e is CommandCenter cc && !cc.Disposed && cc.Team == ZXTeamType.Player && !reachSeeds.Contains(cc.Cell)) reachSeeds.Add(cc.Cell);
            mm.RebuildReachability(reachSeeds);

            int count = Settlements.Count;
            var entries = new List<Entry>(256);
            foreach (DXComponent c in DXGame.Current.ComponentsOfTypeSet<CEnergyTransferer>())
            {
                if (!(c is CEnergyTransferer t) || !(t.Entity is Building b)) continue;
                bool conduct = CanConduct(b);
                int owner = OwnerOf(b);
                if (owner > count) owner = 0;
                entries.Add(new Entry
                {
                    Transferer = t, Building = b, CanConduct = conduct, Owner = owner,
                    Key = MakeKey(b.Cell, t.Params.EnergyTransferRadius, conduct, b is CommandCenter),
                });
            }
            // A fixed order on every PC (the component set has none).
            entries.Sort((a, b) => a.Owner != b.Owner ? a.Owner.CompareTo(b.Owner) : a.Key.CompareTo(b.Key));

            Signature.Clear();
            Signature.Add(entries.Count);
            foreach (Entry e in entries) { Signature.Add(e.Key); Signature.Add(e.Owner); }
            bool stale = mm.ConsumeEnergyStale();
            if (!force && !stale && SignatureMatches()) return;
            SignaturePrevious.Clear();
            SignaturePrevious.AddRange(Signature);

            int changed = 0;
            for (int s = 1; s <= count; s++)
            {
                List<int> ownRooms = Founding.Enabled ? Founding.StrongholdsOf(s) : null;
                var seeds = new List<CEnergyTransferer>(1);
                var ccCells = new List<Point>(1);
                var eligible = new List<CEnergyTransferer>(64);
                var all = new List<Entry>(64);
                foreach (Entry e in entries)
                {
                    if (e.Owner != s) continue;
                    all.Add(e);
                    e.Transferer._ReachableThisTick = false;
                    if (e.Building is CommandCenter cc && !cc.Disposed) { seeds.Add(e.Transferer); ccCells.Add(cc.Cell); }
                    // They Hunger: an energy building in the own stronghold is powered by it, like the Command Center.
                    else if (e.CanConduct && ownRooms != null && ownRooms.Contains(Founding.StrongholdAt(e.Building.Cell))) { seeds.Add(e.Transferer); ccCells.Add(e.Building.Cell); }
                    if (e.CanConduct) eligible.Add(e.Transferer);
                }
                ccCells.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
                if (seeds.Count > 0) CollectReachable(eligible, seeds);
                var supply = new List<CEnergyTransferer>(eligible.Count);
                foreach (CEnergyTransferer t in eligible) if (t._ReachableThisTick) supply.Add(t);
                Use(s);
                // A fallen settlement (no Command Center) gets an empty grid.
                int c = mm.RebuildEnergyMap(supply, ccCells);
                c += StrongholdEnergy.Fill(mm, s); // They Hunger: the own stronghold is powered without towers
                if (c > 0) Bump(s);
                changed += c;
                foreach (Entry e in all)
                    e.Building._ConnectedToEnergy = e.Building is CommandCenter
                        || (e.Transferer._ReachableThisTick && mm.HasRealCellEnergy(e.Building.Cell.X, e.Building.Cell.Y))
                        || (ownRooms != null && ownRooms.Contains(Founding.StrongholdAt(e.Building.Cell)));
            }
            // Transferers of no settlement (not a player's, or not assigned yet) are on no grid.
            foreach (Entry e in entries)
                if (e.Owner == 0) { e.Transferer._ReachableThisTick = false; e.Building._ConnectedToEnergy = e.Building is CommandCenter; }

            if (changed > 0) DetectAll();
        }

        private static bool SignatureMatches()
        {
            if (Signature.Count != SignaturePrevious.Count) return false;
            for (int i = 0; i < Signature.Count; i++) if (Signature[i] != SignaturePrevious[i]) return false;
            return true;
        }

        /// <summary>Every building looks at its own settlement's grid.</summary>
        private static void DetectAll()
        {
            var buildings = DXGame.Current.EntitiesOfTypeSet<Building>();
            if (buildings == null) return;
            foreach (DXEntity d in buildings)
            {
                if (!(d is Building b)) continue;
                int s = OwnerOf(b);
                if (s <= 0) continue; // keeps the game's own answer from its last look
                Use(s);
                b.DetectIfHasEnergy(immediate: true);
            }
        }

        /// <summary>A full reset of the energy map (level load): every settlement's grid, then every building on its own.</summary>
        [HarmonyPatch(typeof(SysMiniMapUpdater), nameof(SysMiniMapUpdater.UpdateEntitiesEnergy))]
        private static class FullUpdatePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(SysMiniMapUpdater __instance)
            {
                if (!Settlements.Active || !Prepare(__instance)) return true;
                int back = _current;
                try
                {
                    for (int s = 1; s < _grids.Length; s++) { Use(s); __instance.ClearEnergyMap(); Bump(s); }
                    SignaturePrevious.Clear();
                    Use(back);
                    CEnergyTransferer.RecomputeWorldEnergy(force: true);
                    DetectAll();
                    foreach (Building b in ZXGame.get_Current().EntitiesOfType<Building>())
                    {
                        int s = OwnerOf(b);
                        if (s > 0) Use(s);
                        b.CheckIfIsEnabled();
                    }
                }
                catch (Exception ex) { Log.Error("EnergyGrids: full energy update failed", ex); }
                finally { Use(back); }
                return false;
            }
        }

        /// <summary>Test/log: powered cells per settlement.</summary>
        public static string Describe()
        {
            if (_grids == null) return "no grids";
            var parts = new List<string>();
            for (int s = 1; s < _grids.Length; s++) parts.Add("s" + s + "=" + _grids[s].Powered.Count);
            // Each grid at every Command Center's cell: 1 only at its own (own grid never reaches another settlement).
            var at = new List<string>();
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)))
            {
                int owner = OwnerOf(e);
                if (owner <= 0 || e.Disposed) continue;
                Point c = ((Building)e).Cell;
                for (int s = 1; s < _grids.Length; s++)
                    at.Add("grid" + s + "@cc" + owner + "=" + _grids[s].Layer[c.X, c.Y]);
            }
            int unpowered = 0, total = 0;
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Building)))
                if (e is Building b && !b.Disposed && OwnerOf(b) > 0 && b._Team == ZXTeamType.Player) { total++; if (!b._ConnectedToEnergy) unpowered++; }
            return "powered cells " + string.Join(" ", parts) + "; " + string.Join(" ", at) + "; buildings without energy " + unpowered + "/" + total;
        }
    }
}
