using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Determinism
{
    /// <summary>
    /// Milestone 4: record player input at the UI -> simulation boundary, and replay it.
    ///
    /// Player input reaches the simulation through a few ZXSystem_GameLevel handlers (right click, command
    /// buttons / target selection, cancel, repair all) and the minimap right click. They run on the UI thread
    /// between logic ticks (the tick has always finished before the frame returns in deterministic mode).
    /// In deterministic mode each top-level handler call:
    ///  - is recorded as an InputEvent: tick (DeterministicClock.Ticks), handler, and the UI context it reads
    ///    (selected entity IDs, mouse world position, entity under the mouse, current command and target);
    ///  - runs as simulation code (seeded random numbers and IDs, sequential loops);
    ///  - sees the selection in entity-ID order (AllSelected is a hash set of components whose hash codes
    ///    differ per run, so with several units selected the command order was not fixed).
    /// Replay (ReplayInputs in the ini) loads the events and runs each handler with its recorded context
    /// at the same tick, right before the clock steps. Later the same events go over the network instead.
    /// </summary>
    internal static class InputCapture
    {
        internal enum Kind { RightClick, SelectedTarget, CancelCurrent, RepairAll, MiniMapTravel, CancelQueue, MayorVote, Gift, FoundHq, HouseLevel, Dev, Card }

        /// <summary>Another player's order is being applied here: its UI feedback (voice, target marker, "invalid" sound) is theirs, not ours.</summary>
        [ThreadStatic] public static bool ApplyingRemote;

        /// <summary>The player whose order lockstep is applying (0 = none).</summary>
        public static int OrderPlayer;

        internal sealed class InputEvent
        {
            public long Tick;
            public Kind Kind;
            public ulong[] Selected = new ulong[0];
            public PointF Mouse;
            public ulong MouseEntity;
            public int CommandId = -1;
            public bool WasActivated;
            public ulong TargetEntity;
            public PointF TargetPosition;
            public SizeF TargetSize;
            public PointF TargetOrigin;
            public bool Alert;
            public ulong ObjEntity;
            public int Slot; // CancelQueue: 0 = the running order, n = queued order n (as the game's queue icons count)
            public bool Shift; // Shift held at the click (Attack/Travel/Patrol/rally point add a waypoint; see SimKeys)

            public string Serialize()
            {
                string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);
                return string.Join("|",
                    Tick.ToString(CultureInfo.InvariantCulture), Kind.ToString(),
                    string.Join(",", Selected.Select(id => id.ToString(CultureInfo.InvariantCulture))),
                    F(Mouse.X) + "," + F(Mouse.Y), MouseEntity.ToString(CultureInfo.InvariantCulture),
                    CommandId.ToString(CultureInfo.InvariantCulture), WasActivated ? "1" : "0",
                    TargetEntity.ToString(CultureInfo.InvariantCulture),
                    F(TargetPosition.X) + "," + F(TargetPosition.Y),
                    F(TargetSize.Width) + "," + F(TargetSize.Height),
                    F(TargetOrigin.X) + "," + F(TargetOrigin.Y),
                    Alert ? "1" : "0", ObjEntity.ToString(CultureInfo.InvariantCulture),
                    Slot.ToString(CultureInfo.InvariantCulture), Shift ? "1" : "0");
            }

            public static InputEvent Parse(string line)
            {
                string[] p = line.Split('|');
                PointF Pt(string s) { var a = s.Split(','); return new PointF(Fl(a[0]), Fl(a[1])); }
                float Fl(string s) => float.Parse(s, CultureInfo.InvariantCulture);
                ulong U(string s) => ulong.Parse(s, CultureInfo.InvariantCulture);
                var size = Pt(p[9]);
                return new InputEvent
                {
                    Tick = long.Parse(p[0], CultureInfo.InvariantCulture),
                    Kind = (Kind)Enum.Parse(typeof(Kind), p[1]),
                    Selected = p[2].Length == 0 ? new ulong[0] : p[2].Split(',').Select(U).ToArray(),
                    Mouse = Pt(p[3]),
                    MouseEntity = U(p[4]),
                    CommandId = int.Parse(p[5], CultureInfo.InvariantCulture),
                    WasActivated = p[6] == "1",
                    TargetEntity = U(p[7]),
                    TargetPosition = Pt(p[8]),
                    TargetSize = new SizeF(size.X, size.Y),
                    TargetOrigin = Pt(p[10]),
                    Alert = p[11] == "1",
                    ObjEntity = U(p[12]),
                    Slot = p.Length > 13 ? int.Parse(p[13], CultureInfo.InvariantCulture) : 0, // older recordings have no slot
                    Shift = p.Length > 14 && p[14] == "1", // older recordings: not held
                };
            }
        }

        private static readonly StringBuilder Recorded = new StringBuilder();
        private static readonly List<InputEvent> Replay = new List<InputEvent>();
        private static int _replayIndex;
        private static int _depth;      // nesting of handled calls (UI thread only)
        private static bool _replaying; // a handler is being called by the replay
        public static int RecordedCount;
        public static int ReplayedCount;

        /// <summary>A handler is being called by a replay or by lockstep applying an order (not live input of this PC).</summary>
        internal static bool IsReplaying => _replaying;

        private static bool Active => SimRandom.Enabled && DXGame.IsIADeterministic;

        public static void Reset(string replayPath)
        {
            Recorded.Clear();
            Recorded.AppendLine("# tick|kind|selected|mouse|mouseEntity|command|wasActivated|targetEntity|targetPos|targetSize|targetOrigin|alert|objEntity|slot");
            RecordedCount = 0;
            ReplayedCount = 0;
            Replay.Clear();
            _replayIndex = 0;
            if (string.IsNullOrEmpty(replayPath)) return;
            try
            {
                foreach (string line in File.ReadAllLines(replayPath))
                {
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    Replay.Add(InputEvent.Parse(line));
                }
                Log.Info("Replay: loaded " + Replay.Count + " input events from " + replayPath);
            }
            catch (Exception ex)
            {
                Log.Error("Replay: could not read " + replayPath, ex);
            }
        }

        public static string TakeRecorded() => Recorded.ToString();

        public static bool HasPendingReplay => _replayIndex < Replay.Count;

        // ---------------- recording ----------------

        /// <summary>
        /// Network play: a live (not replayed) top-level input is not executed now. It is captured, scheduled
        /// for a later boundary and sent to the other player (Net.Lockstep); the handler is skipped.
        /// Returns true when the input was deferred like that.
        /// </summary>
        private static bool Defer(Kind kind, Func<InputEvent> capture)
        {
            if (!Active || !Net.Lockstep.Active || _replaying || _depth > 0) return false;
            SortSelection();
            InputEvent e = capture();
            e.Kind = kind;
            Net.Lockstep.SubmitLocal(e);
            return true;
        }

        /// <summary>A live input by the local player that will go through lockstep (not a replay or nested call).</summary>
        internal static bool IsLiveNetworkInput => Active && Net.Lockstep.Active && !_replaying && _depth == 0;

        /// <summary>
        /// A deferred command still needs the UI part of OnSelectedTargetForCurrentCommand right away, or the local
        /// player stays in "select a target" mode (target panel open, right click only cancels). Same rule as the game:
        /// leave targeting unless the command has multiple uses or is kept while its key or Shift is held.
        /// </summary>
        private static void LocalCommandUiDone()
        {
            var level = ZXSystem_GameLevel.get_Current();
            if (level == null) return;
            ZXCommand cmd = level._CurrentCommand;
            level._WasCurrentCommandActivated = true;
            if (cmd == null)
            {
                level.CancelSelectingTarget();
                return;
            }
            if (!cmd.MultipleUses && (!cmd.KeepTargetingWhileKeyPressed
                || (!ZXKeyboardManager.IsPressed(cmd.KeyboardCommand) && !DXInputState.Current.IsKeyPressed(DXKeys.Shift))))
            {
                level.CancelSelectingTarget();
                level.UpdateCommands();
            }
        }

        private static bool Enter(Kind kind, Func<InputEvent> capture)
        {
            if (!Active) return false;
            _depth++;
            if (_depth > 1) return true; // nested call (e.g. right click -> OnSelectedTargetForCurrentCommand)
            SortSelection();
            InputEvent e = capture();
            e.Tick = DeterministicClock.Ticks;
            e.Kind = kind;
            Recorded.AppendLine(e.Serialize());
            RecordedCount++;
            SimRandom.EnterLevelLoad(); // = simulation scope: seeded random/IDs, sequential loops
            return true;
        }

        private static void Leave(bool entered)
        {
            if (!entered) return;
            _depth--;
            if (_depth == 0) SimRandom.ExitLevelLoad();
        }

        private static InputEvent CaptureLevelContext()
        {
            var level = ZXSystem_GameLevel.get_Current();
            var e = new InputEvent
            {
                Selected = SelectedIds(),
                Mouse = level._MouseWorldPosition,
                MouseEntity = level._MouseEntity?.ID ?? 0,
                CommandId = level._CurrentCommand?.ID ?? -1,
                WasActivated = level._WasCurrentCommandActivated,
                TargetEntity = level._CurrentTarget.EntityRef.Entity?.ID ?? 0,
                TargetPosition = level._CurrentTarget.Position,
                TargetSize = level._CurrentTarget.Size,
                TargetOrigin = level._CurrentTarget.Origin,
                Shift = DXInputState.Current.IsKeyPressed(DXKeys.Shift) || TestBot.Shift,
            };
            return e;
        }

        private static ulong[] SelectedIds() =>
            CSelectable.AllSelected.ToList().Select(s => s.Entity?.ID ?? 0).Where(id => id != 0).ToArray();

        /// <summary>Re-insert the selection in entity-ID order (hash set enumeration = insertion order).</summary>
        private static void SortSelection()
        {
            HashSet<CSelectable> set = CSelectable.AllSelected.GetObjectLocked();
            try
            {
                if (set.Count < 2) return;
                List<CSelectable> items = set.OrderBy(s => s.Entity?.ID ?? 0).ToList();
                set.Clear();
                foreach (CSelectable s in items) set.Add(s);
            }
            finally
            {
                CSelectable.AllSelected.ReleaseObjectLocked();
            }
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel._OWorld_MouseRightDown))]
        private static class RightClickPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXObject obj, out bool __state)
            {
                __state = false;
                // With a command waiting for its target, a right click only cancels that targeting (UI): run it locally.
                if (IsLiveNetworkInput && ZXSystem_GameLevel.get_Current()?._CurrentCommand != null) return true;
                Func<InputEvent> capture = () =>
                {
                    InputEvent e = CaptureLevelContext();
                    e.ObjEntity = obj?.Entity?.ID ?? 0;
                    return e;
                };
                __state = false;
                if (Defer(Kind.RightClick, capture)) return false;
                __state = Enter(Kind.RightClick, capture);
                return true;
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state) => Leave(__state);
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.OnSelectedTargetForCurrentCommand))]
        private static class SelectedTargetPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(bool alertWhenAllSelected, out bool __state)
            {
                Func<InputEvent> capture = () =>
                {
                    InputEvent e = CaptureLevelContext();
                    e.Alert = alertWhenAllSelected;
                    // A mayor's gift: all twelve bonus slots share one command ID; the template says which gift (2026-12-02).
                    if (ZXSystem_GameLevel.get_Current()?._CurrentCommand is ZX.Commands.EntityBonusCreation bonus) e.ObjEntity = bonus.EntityTemplate?.ID ?? 0;
                    // The Inn's mercenaries: the three slots share one command ID; the slot says which (2026-12-03: always the left one was hired).
                    if (ZXSystem_GameLevel.get_Current()?._CurrentCommand is ZX.Commands.ContractMercenary merc) e.Slot = merc.NSlot;
                    return e;
                };
                __state = false;
                // A building where one of our own placements is still on its way: refused, as an occupied cell (walls on top
                // of each other, user 2026-12-03). Only live network input; the simulation checks again (BuildOverlapGuard).
                var placing = ZXSystem_GameLevel.get_Current();
                if (IsLiveNetworkInput && placing?._CurrentCommand is ZX.Commands.EntityCommand pc && (pc is ZX.Commands.Build || pc is ZX.Commands.EntityBonusCreation)
                    && UI.PendingBuildGhosts.Overlaps(placing._CurrentTarget.get_CellArea()))
                {
                    Log.Info("Placement refused at the click: one of our own placements is still on its way there");
                    return false; // silent: dragging a wall passes the same cells again and again
                }
                if (Defer(Kind.SelectedTarget, capture))
                {
                    var lvl = ZXSystem_GameLevel.get_Current();
                    UI.PendingBuildGhosts.Placed(lvl, lvl?._CurrentCommand?.ID ?? -1, lvl?._MouseWorldPosition ?? default); // show it now (pause)
                    LocalCommandUiDone();
                    return false;
                }
                __state = Enter(Kind.SelectedTarget, capture);
                return true;
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state) => Leave(__state);
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.CancelCurrentCommand))]
        private static class CancelPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(out bool __state)
            {
                __state = false;
                if (Defer(Kind.CancelCurrent, CaptureLevelContext))
                {
                    ZXSystem_GameLevel.get_Current()?.CancelSelectingTarget(); // the UI part right away; the unit's part goes through lockstep
                    return false;
                }
                __state = Enter(Kind.CancelCurrent, CaptureLevelContext);
                return true;
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state) => Leave(__state);
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.RepairAll))]
        private static class RepairAllPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(out bool __state)
            {
                __state = false;
                if (Defer(Kind.RepairAll, CaptureLevelContext)) return false;
                __state = Enter(Kind.RepairAll, CaptureLevelContext);
                return true;
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state) => Leave(__state);
        }

        /// <summary>
        /// The order queue icons in a building's or unit's command panel: a left click cancels the running order
        /// (icon 0) or a queued one, e.g. a soldier in training. The game does that straight from the UI
        /// (CCommandable.CancelCurrentCommand / CancelCommandQueued in an anonymous MouseLeftDown handler), outside
        /// every handler above, so it changed only the clicking player's game. Found 2026-11-29: the host cancelled a
        /// training, the friend's game still trained the soldier (tick 3663), and the games drifted apart.
        /// The handler is found by its IL (the closure method that calls CancelCommandQueued) and becomes the
        /// CancelQueue input: the selected entity and the icon number go through lockstep like any other order.
        /// </summary>
        [HarmonyPatch]
        private static class CancelQueuePatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                MethodInfo cancelQueued = AccessTools.Method(typeof(CCommandable), nameof(CCommandable.CancelCommandQueued));
                var found = new List<MethodBase>();
                foreach (Type t in typeof(ZXSystem_GameLevel).GetNestedTypes(AccessTools.all))
                {
                    foreach (MethodInfo m in t.GetMethods(AccessTools.allDeclared))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null) continue;
                        if (AccessTools.Field(t, "nCol") == null) continue; // the closure that holds the icon number
                        try
                        {
                            if (PatchProcessor.GetOriginalInstructions(m).Any(ci => Equals(ci.operand, cancelQueued))) found.Add(m);
                        }
                        catch
                        {
                            // not readable: not ours
                        }
                    }
                }
                Log.Info("InputCapture: order-queue cancel handler(s) found: " + found.Count + (found.Count == 1 ? "" : " (expected 1)"));
                return found;
            }

            [HarmonyPrefix]
            private static bool Prefix(object __instance, out bool __state)
            {
                __state = false;
                int slot = Traverse.Create(__instance).Field("nCol").GetValue<int>();
                ulong entity = CSelectable.get_CurrentEntitySelected()?.ID ?? 0;
                Func<InputEvent> capture = () =>
                {
                    InputEvent e = CaptureLevelContext();
                    e.ObjEntity = entity;
                    e.Slot = slot;
                    return e;
                };
                if (Defer(Kind.CancelQueue, capture)) return false;
                __state = Enter(Kind.CancelQueue, capture);
                return true;
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state) => Leave(__state);
        }

        /// <summary>The same as the game's queue icon handler, for the entity and icon of a CancelQueue input.</summary>
        private static void CancelQueued(ZXEntity entity, int slot)
        {
            CCommandable commandable = entity?.get_CCommandable();
            if (commandable?.OrdersQueued == null) return;
            lock (commandable.OrdersQueued)
            {
                if (slot >= commandable.OrdersQueued.Count + 1) return;
                if (slot == 0) commandable.CancelCurrentCommand();
                else commandable.CancelCommandQueued(slot - 1);
            }
        }

        /// <summary>
        /// Minimap right click reads the raw mouse position, so it is replaced in deterministic mode:
        /// the world point is computed here and the travel order goes through MiniMapTravel.
        /// </summary>
        [HarmonyPatch(typeof(OMiniMap), "OnMouseRightDown")]
        private static class MiniMapPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(OMiniMap __instance, ref bool __result)
            {
                if (!Active || _replaying) return true;
                __result = false;
                if (!(CSelectable.get_CurrentEntitySelected() is Unit)) return false;
                try
                {
                    PointF p = __instance.PixelPointToObjectPoint(DXMouseState.Current.WindowPosition);
                    p = DXHelper_Point.ChangeCoordinates(p, __instance.InnerArea, __instance._LevelArea);
                    p = DXWorldGrid.WorldPointFromScenePoint(p);
                    PointF target = p;
                    if (Defer(Kind.MiniMapTravel, () => { InputEvent d = CaptureLevelContext(); d.TargetPosition = target; return d; })) return false;
                    bool entered = Enter(Kind.MiniMapTravel, () =>
                    {
                        InputEvent e = CaptureLevelContext();
                        e.TargetPosition = p;
                        return e;
                    });
                    try { MiniMapTravel(p); }
                    finally { Leave(entered); }
                }
                catch (Exception ex)
                {
                    Log.Error("Minimap travel failed", ex);
                }
                return false;
            }
        }

        private static void MiniMapTravel(PointF worldPoint)
        {
            ZXSystem_GameLevel.get_Current().SetDistributedPositionTargetToSelectedUnits(ZXCommand.Get<Travel>(), worldPoint);
            Travel travel = ZXCommand.Get<Travel>();
            foreach (CSelectable item in CSelectable.AllSelected.ToList())
            {
                if ((item.Entity as ZXEntity)?.get_CCommandable() != null)
                {
                    travel.Execute(item.Entity as ZXEntity, (item.Entity as ZXEntity).get_CCommandable().Target);
                }
            }
        }

        // ---------------- replay ----------------

        /// <summary>
        /// Network play: run one input event (local or from the other player) at its boundary, with its recorded
        /// context, then give the local player back their own selection, mouse state and current command.
        /// </summary>
        public static void ApplyNetworkEvent(InputEvent e, bool isLocal)
        {
            var level = ZXSystem_GameLevel.get_Current();
            if (level == null) return;
            LogOrder(e, isLocal);
            // The real one takes over (ours or a teammate's ghost). Display only: removes a picture, reads nothing of the order.
            if (e.Kind == Kind.SelectedTarget) UI.PendingBuildGhosts.Applied(isLocal ? Net.Lockstep.LocalPlayer : OrderPlayer, e.CommandId, e.Mouse);
            List<CSelectable> selection = CSelectable.AllSelected.ToList();
            if (isLocal && DeterminismTest.CurrentConfig?.TestKeepLocalSelection == true)
            {
                // Test: behave like a human who keeps the ordered units selected.
                selection = e.Selected.Select(id => (DXGame.Current.GetEntityByID(id) as ZXEntity)?.get_CSelectable()).Where(s => s != null).ToList();
            }
            PointF mouse = level._MouseWorldPosition;
            DXEntity mouseEntity = level._MouseEntity;
            ZXCommand command = level._CurrentCommand;
            bool activated = level._WasCurrentCommandActivated;
            ZXCommandTarget target = level._CurrentTarget;
            ZXCommandCategory category = level._SelectedCommandCategory; // the open build menu tab (UpdateCommands resets it for the other selection)
            ApplyingRemote = !isLocal;
            try
            {
                Apply(e);
                ReplayedCount++;
            }
            catch (Exception ex)
            {
                Log.Error("Network input " + e.Serialize() + " failed", ex);
            }
            finally
            {
                ApplyingRemote = false;
                // The local player's UI state stays theirs (their selection, pending command, mouse).
                CSelectable.UnSelectAll();
                foreach (CSelectable s in selection)
                {
                    if (s?.Entity != null && !s.Entity.Disposed) s.Selected = true;
                }
                level._MouseWorldPosition = mouse;
                level._MouseEntity = mouseEntity;
                level._CurrentCommand = command;
                level._WasCurrentCommandActivated = activated;
                level._CurrentTarget = target;
                level._SelectedCommandCategory = category;
                try { level.UpdateCommands(); } // the command panel shows the local player's selection again
                catch (Exception ex) { Log.Error("UpdateCommands after network input failed", ex); }
            }
        }

        /// <summary>One line per applied network order with what its entity IDs refer to HERE (desync diagnostics).</summary>
        private static void LogOrder(InputEvent e, bool isLocal)
        {
            try
            {
                DXGame game = DXGame.Current;
                string Desc(ulong id)
                {
                    if (id == 0) return "-";
                    DXEntity x = game.GetEntityByID(id);
                    return x == null ? id + "=missing" : id + "=" + (x.Template?.Name ?? x.GetType().Name) + (x.Disposed ? "(disposed)" : "");
                }
                int missing = e.Selected.Count(id => game.GetEntityByID(id) == null);
                Log.Info("Order " + e.Kind + " at " + e.Tick + (isLocal ? " (own)" : "") + ": " + e.Selected.Length + " selected (" + missing + " missing)"
                         + ", mouse " + Desc(e.MouseEntity) + ", target " + Desc(e.TargetEntity) + ", obj " + Desc(e.ObjEntity) + ", command " + e.CommandId
                         + (e.Kind == Kind.CancelQueue ? ", queue icon " + e.Slot : ""));
            }
            catch (Exception ex) { Log.Error("Order log failed", ex); }
        }

        /// <summary>Run recorded events for the current tick. Called on the UI thread before the clock steps.</summary>
        public static void RunReplay()
        {
            if (Net.Lockstep.Active)
            {
                // Network test: the host feeds the recording as its own input, scheduled at the original ticks.
                if (!Net.Lockstep.IsHost) { _replayIndex = Replay.Count; return; }
                while (_replayIndex < Replay.Count && Replay[_replayIndex].Tick - Net.Lockstep.InputDelay <= DeterministicClock.Ticks)
                {
                    InputEvent e = Replay[_replayIndex++];
                    Net.Lockstep.SubmitLocal(e, e.Tick);
                }
                return;
            }
            while (_replayIndex < Replay.Count && Replay[_replayIndex].Tick <= DeterministicClock.Ticks)
            {
                InputEvent e = Replay[_replayIndex++];
                try
                {
                    Apply(e);
                    ReplayedCount++;
                }
                catch (Exception ex)
                {
                    Log.Error("Replay of " + e.Serialize() + " failed", ex);
                }
            }
        }

        private static void Apply(InputEvent e)
        {
            SimKeys.OrderShift = e.Shift; // the commands that ask for Shift see the click's state (SimKeys)
            try { ApplyCore(e); }
            finally { SimKeys.OrderShift = null; }
        }

        private static void ApplyCore(InputEvent e)
        {
            DXGame game = DXGame.Current;
            var level = ZXSystem_GameLevel.get_Current();

            // Selection, in recorded (ID) order. Phase C: only the ordering player's settlement (the same on every PC).
            CSelectable.UnSelectAll();
            int refused = 0;
            foreach (ulong id in e.Selected)
            {
                if (!(game.GetEntityByID(id) is ZXEntity z) || z.get_CSelectable() == null) continue;
                if (!Settlements.Settlements.MayCommand(z)) { refused++; continue; }
                z.get_CSelectable().Selected = true;
            }
            if (refused > 0) Log.Info("Order " + e.Kind + " at " + e.Tick + ": " + refused + " unit(s) of another settlement left out");
            SortSelection();

            level._MouseWorldPosition = e.Mouse;
            level._MouseEntity = e.MouseEntity == 0 ? null : game.GetEntityByID(e.MouseEntity);
            level._CurrentCommand = e.Kind == Kind.MayorVote || e.Kind == Kind.Gift || e.Kind == Kind.FoundHq || e.Kind == Kind.HouseLevel || e.Kind == Kind.Dev || e.Kind == Kind.Card ? null : ResolveCommand(e.CommandId, e.Kind == Kind.SelectedTarget ? e.ObjEntity : 0, e.Kind == Kind.SelectedTarget ? e.Slot : 0);
            level._WasCurrentCommandActivated = e.WasActivated;
            var target = new ZXCommandTarget(e.TargetPosition)
            {
                Size = e.TargetSize,
                Origin = e.TargetOrigin,
            };
            if (e.TargetEntity != 0 && game.GetEntityByID(e.TargetEntity) is ZXEntity te) target.EntityRef = te;
            level._CurrentTarget = target;

            bool wasPaused = game.Paused;
            _replaying = true;
            try
            {
                switch (e.Kind)
                {
                    case Kind.RightClick:
                        level._OWorld_MouseRightDown(e.ObjEntity == 0 ? null : game.GetEntityByID(e.ObjEntity)?.SceneObject);
                        break;
                    case Kind.SelectedTarget:
                        level.OnSelectedTargetForCurrentCommand(e.Alert);
                        break;
                    case Kind.CancelCurrent:
                        level.CancelCurrentCommand();
                        break;
                    case Kind.RepairAll:
                        level.RepairAll();
                        break;
                    case Kind.MiniMapTravel:
                        bool entered = Enter(Kind.MiniMapTravel, () =>
                        {
                            InputEvent r = CaptureLevelContext();
                            r.TargetPosition = e.TargetPosition;
                            return r;
                        });
                        try { MiniMapTravel(e.TargetPosition); }
                        finally { Leave(entered); }
                        break;
                    case Kind.Gift: // Slot = receiving settlement, CommandId = resource * 1000000 + amount; no game command
                        TABMultiplayer.Settlements.Gifts.Apply(OrderPlayer, e.Slot, e.CommandId);
                        break;
                    case Kind.FoundHq: // ObjEntity = the start unit; They Hunger's Command Center where it stands; no game command
                        TABMultiplayer.Settlements.Founding.Apply(OrderPlayer, e.ObjEntity);
                        break;
                    case Kind.Card: // Slot = the action (0 draw, 1 pick, 2 reroll), ObjEntity = the offer it was meant for, CommandId = the card; They Hunger's unit cards; no game command
                        TABMultiplayer.Settlements.UnitCards.Apply(OrderPlayer, e.Slot, (long)e.ObjEntity, e.CommandId);
                        break;
                    case Kind.Dev: // Slot = the tool, CommandId = its argument; They Hunger's developer mode (Ctrl+F10); no game command
                        TABMultiplayer.UI.DevMode.Apply(OrderPlayer, e.Slot, e.CommandId);
                        break;
                    case Kind.HouseLevel: // ObjEntity = the house, Slot = the level its player saw; They Hunger's house level; no game command
                        TABMultiplayer.Settlements.BuildingLevels.Apply(OrderPlayer, e.ObjEntity, e.Slot);
                        break;
                    case Kind.MayorVote: // Slot = mayor level, CommandId = candidate (0 or 1); no game command
                        TABMultiplayer.Settlements.Mayors.ApplyVote(OrderPlayer, e.Slot, e.CommandId);
                        break;
                    case Kind.CancelQueue:
                        bool enteredCancel = Enter(Kind.CancelQueue, () =>
                        {
                            InputEvent r = CaptureLevelContext();
                            r.ObjEntity = e.ObjEntity;
                            r.Slot = e.Slot;
                            return r;
                        });
                        DXEntity queueOwner = game.GetEntityByID(e.ObjEntity);
                        try { if (Settlements.Settlements.MayCommand(queueOwner)) CancelQueued(queueOwner as ZXEntity, e.Slot); }
                        finally { Leave(enteredCancel); }
                        break;
                }
            }
            finally
            {
                _replaying = false;
                // A confirmation question pauses the game; the answer is a separate recorded event.
                if (!wasPaused && game.Paused) game.Paused = false;
            }
        }

        /// <summary>
        /// Command by ID (a hash of its type name, plus the entity type for build/train commands). Those per-entity
        /// commands are not in ZXGame.Commands, so look at the selected units' available commands first.
        /// </summary>
        private static ZXCommand ResolveCommand(int id, ulong bonusTemplate = 0, int mercenarySlot = 0)
        {
            if (id == -1) return null;
            // The Inn: three ContractMercenary slots with one ID; the first match was always slot 1, the left mercenary,
            // whichever one the player clicked (user, 2026-12-03). The order carries the slot.
            if (mercenarySlot > 0)
                foreach (CSelectable s in CSelectable.AllSelected.ToList())
                {
                    var merc = (s.Entity as ZXEntity)?.get_CCommandable()?.AvailableCommands?.OfType<ZX.Commands.ContractMercenary>()
                        .FirstOrDefault(m => m.ID == id && m.NSlot == mercenarySlot);
                    if (merc != null) return merc;
                }
            // A mayor's gift (EntityBonusCreation): every slot has the same ID, and the commands list is sorted unstably, so
            // the first match was any slot, mostly an empty one: the gift could not be placed (user, 2026-12-02). Pick the
            // slot holding that gift (old orders without it: the first slot that holds one).
            bool bonusKind = false;
            foreach (CSelectable s in CSelectable.AllSelected.ToList())
            {
                var available = (s.Entity as ZXEntity)?.get_CCommandable()?.AvailableCommands;
                if (available == null) continue;
                var slots = available.OfType<ZX.Commands.EntityBonusCreation>().Where(b => b.ID == id).ToList();
                if (slots.Count == 0) continue;
                bonusKind = true;
                slots = slots.Where(b => b.EntityTemplate != null).ToList();
                {
                    ZXCommand pick = bonusTemplate != 0 ? slots.FirstOrDefault(b => b.EntityTemplate.ID == bonusTemplate) : slots.FirstOrDefault();
                    if (pick != null) return pick;
                }
            }
            if (bonusKind) Log.Info("Order: the gift " + bonusTemplate + " is not (or no longer) available");
            foreach (CSelectable s in CSelectable.AllSelected.ToList())
            {
                var available = (s.Entity as ZXEntity)?.get_CCommandable()?.AvailableCommands;
                ZXCommand c = available?.FirstOrDefault(x => x != null && x.ID == id);
                if (c != null) return c;
            }
            ZXCommand global = ZXGame.get_Current().GetCommandFromID(id);
            if (global == null) Log.Error("Replay: command " + id + " not found");
            return global;
        }

        /// <summary>During replay, confirmation questions are not shown (the answer was recorded as its own event).</summary>
        [HarmonyPatch]
        private static class SuppressQuestionsPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() =>
                AccessTools.GetDeclaredMethods(typeof(ZXMessageBox)).Where(m => m.Name == "AskYesNo");

            [HarmonyPrefix]
            private static bool Prefix() => !_replaying;
        }
    }
}
