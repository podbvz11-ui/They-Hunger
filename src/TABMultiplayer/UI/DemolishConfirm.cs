using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Demolishing more than 3 buildings at once first asks "Demolish N buildings?" (user, 2026-12-06), only on the PC of the
    /// player who demolishes. 1 to 3 buildings: no question, as before.
    ///
    /// The Demolish button and its hotkey both reach ZXSystem_GameLevel._CommandsManager_OnOptionActivated, which calls
    /// OnSelectedTargetForCurrentCommand(alertWhenAllSelected: true) for a command without a target (Destroy). This prefix
    /// runs before InputCapture's (HarmonyPriority First) and stops the call before it is deferred into lockstep. After
    /// "Yes" the same selection gets the same call again (alertWhenAllSelected: false, so the game's own "all of this type"
    /// question does not come on top): InputCapture then captures and sends it exactly as a direct click would. "No" does
    /// nothing. UI only: no simulation state is written, and nothing goes over the network until "Yes".
    ///
    /// The game asks its own question when the selection is every building of its type, or one that may exist only once.
    /// In a lockstep session that question came only inside the applied order, where InputCapture swallows it, so such a
    /// demolish did nothing on any PC (found 2026-12-06). For live input in a session it is asked here instead, with the
    /// game's own text, and after "Yes" the order goes with Alert = false. One question only: more than 3 buildings gets ours.
    ///
    /// Not asked: replays and orders being applied (another player's or our own, InputCapture.IsReplaying; those calls come
    /// from InputCapture), and the test bots (alertWhenAllSelected: false). Units (Dismiss) never count towards the 3, only the game's question applies to them.
    /// </summary>
    internal static class DemolishConfirm
    {
        private const int AskAbove = 3;

        private static ZXWindow _window;
        private static Action _yes, _no;
        private static bool _asking;

        /// <summary>The question is on screen (tests).</summary>
        internal static bool IsOpen => _window != null;

        /// <summary>The selected buildings of the local player that this Destroy would demolish.</summary>
        internal static List<ZXEntity> Demolishable(Destroy destroy)
        {
            int own = Settlements.Settlements.Active ? Settlements.Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer) : 0;
            return CSelectable.AllSelected.ToList()
                .Select(s => s?.Entity as ZXEntity)
                .Where(z => z is Structure && !z.Disposed && z.Team == ZXTeamType.Player && z.get_Params().CanBeDestroyed)
                .Where(z => own == 0 || Settlements.Settlements.OwnerOf(z) == own)
                .Where(z => z.get_CCommandable()?.AvailableCommands?.Contains(destroy) == true && destroy.IsEnabledFor(z))
                .OrderBy(z => z.ID)
                .ToList();
        }

        /// <summary>The question (also the ui-check command "demolish").</summary>
        internal static void Ask(int count, Action onYes, Action onNo) => Ask("철거", "건물 " + count + "개를 철거하시겠습니까?", onYes, onNo);

        private static void Ask(string title, string text, Action onYes, Action onNo)
        {
            _yes = () => { _window = null; onYes?.Invoke(); };
            _no = () => { _window = null; onNo?.Invoke(); };
            _asking = true;
            try { _window = ZXMessageBox.AskYesNo(title, text, _yes, _no); }
            finally { _asking = false; }
        }

        /// <summary>
        /// The game's own condition for its "all of this type" question in OnSelectedTargetForCurrentCommand: more than one
        /// selected and that is every entity of the current type in the game, or the first selected (lowest ID, the order the
        /// applied order sees) may exist only once.
        /// </summary>
        /// <summary>The name for the game's question: the entity's own name is empty for buildings, the type's is not.</summary>
        private static string TypeName(ZXEntity e) => !string.IsNullOrEmpty(e.Name) ? e.Name : e.get_Params()?.Name ?? e.GetType().Name;

        private static bool GameWouldAsk(ZXEntity current)
        {
            if (current == null) return false;
            List<ZXEntity> selected = CSelectable.AllSelected.ToList().Select(s => s?.Entity as ZXEntity).Where(z => z != null).OrderBy(z => z.ID).ToList();
            if (selected.Count == 0) return false;
            return (selected.Count > 1 && selected.Count == ZXGame.get_Current().EntitiesOfType(current.GetType()).Count())
                   || selected[0].get_Params().MaxInstances == 1;
        }

        /// <summary>Answer the open question as if the player clicked Yes or No (tests).</summary>
        internal static void AnswerForTest(bool yes)
        {
            ZXWindow w = _window;
            if (w == null) return;
            Action answer = yes ? _yes : _no;
            w.Hide(answer);
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.OnSelectedTargetForCurrentCommand))]
        private static class TargetPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)] // before InputCapture.SelectedTargetPatch, which would defer it into lockstep
            private static bool Prefix(ZXSystem_GameLevel __instance, bool alertWhenAllSelected)
            {
                try
                {
                    if (!alertWhenAllSelected || !(__instance._CurrentCommand is Destroy destroy)) return true;
                    if (Determinism.InputCapture.IsReplaying || Determinism.InputCapture.ApplyingRemote) return true;
                    List<ZXEntity> buildings = Demolishable(destroy);
                    // The game's own "all of this type" question would be asked inside the applied order, where it is swallowed
                    // (InputCapture.SuppressQuestionsPatch): the order then did nothing on any PC. Ask it here instead.
                    ZXEntity current = CSelectable.get_CurrentEntitySelected();
                    bool gameAsks = Determinism.InputCapture.IsLiveNetworkInput && GameWouldAsk(current);
                    if (buildings.Count <= AskAbove && !gameAsks) return true;
                    if (IsOpen) return false; // already asking (the hotkey pressed again)

                    // What "Yes" orders: the buildings asked about, or (the game's question) the selection as the game sees it.
                    List<ZXEntity> targets = buildings.Count > AskAbove ? buildings
                        : CSelectable.AllSelected.ToList().Select(s => s?.Entity as ZXEntity).Where(z => z != null && !z.Disposed).OrderBy(z => z.ID).ToList();
                    // Leave the command mode as the game's own "No" does; the click goes on only after "Yes".
                    __instance.CancelSelectingTarget();
                    __instance.UpdateCommands();
                    Log.Info("DemolishConfirm: asking before demolishing " + targets.Count + (buildings.Count > AskAbove ? " buildings" : " (the game's all-of-this-type question)"));
                    Action onYes = () =>
                    {
                        var level = ZXSystem_GameLevel.get_Current();
                        if (level == null) return;
                        // The same buildings as asked about (the selection may have changed while the question was open).
                        CSelectable.UnSelectAll();
                        foreach (ZXEntity b in targets)
                        {
                            CSelectable cs = b.Disposed ? null : b.get_CSelectable();
                            if (cs != null) cs.Selected = true;
                        }
                        level._CurrentCommand = destroy;
                        level._WasCurrentCommandActivated = false;
                        level._CurrentTarget.Clear();
                        Log.Info("DemolishConfirm: yes, demolishing " + targets.Count(b => !b.Disposed));
                        level.OnSelectedTargetForCurrentCommand(alertWhenAllSelected: false); // recorded with Alert = false: no question on any PC
                    };
                    Action onNo = () => Log.Info("DemolishConfirm: no, nothing demolished");
                    if (buildings.Count > AskAbove) Ask(buildings.Count, onYes, onNo);
                    else Ask(destroy.GetName(current), string.Format(ZXSystem.W("QuestionDeleteAll"), destroy.GetName(current), TypeName(current)), onYes, onNo);
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("DemolishConfirm failed", ex);
                    return true;
                }
            }
        }

        // ---------------- DemolishTest ----------------
        // run-tests.ps1 -Actions "N:1:DemolishTest" (a save with buildings, e.g. alphabeta12): the question for more than 3
        // buildings, the way the Demolish button calls it.
        //  A. 4 own buildings, Demolish: the question is open and nothing is demolished (6 s; a Shot at N+3 shows it).
        //  B. "No": after 3 s still nothing demolished.
        //  C. again, "Yes": after 3 s (lockstep applied it) all 4 are gone.
        //  D. 2 other buildings, Demolish: no question, and after 3 s both are gone.
        //  E. all buildings of one type (2-3) or a unique one: one question (the game's), nothing demolished while open,
        //     "Yes": no question swallowed in the applied order, all gone (before the fix: no question, nothing demolished).
        // Results: "DemolishTest: PASS ..." (INFO) or "DemolishTest: FAIL ..." (ERROR).

        private static readonly Stopwatch TestPoll = Stopwatch.StartNew();
        private static readonly Stopwatch TestWait = new Stopwatch();
        private static int _testStep;
        private static long _testWaitMs;
        private static List<ZXEntity> _testFour, _testTwo, _testAll;
        private static int _otherQuestions, _otherQuestionsAtStep, _suppressedQuestions, _suppressedAtStep;

        /// <summary>Counts yes/no questions shown that are not ours (the game's own "all of this type" question).</summary>
        [HarmonyPatch(typeof(ZXMessageBox), nameof(ZXMessageBox.AskYesNo))]
        private static class CountQuestionsPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXWindow __result)
            {
                if (_asking) return;
                if (__result != null) _otherQuestions++;
                else _suppressedQuestions++; // InputCapture.SuppressQuestionsPatch: a question inside an applied order
            }
        }

        private static bool GameQuestionOpen() => _otherQuestions != _otherQuestionsAtStep;

        /// <summary>
        /// The own buildings of one type that are all of that type in the game (2 or 3), or one building of which only one
        /// may exist: the cases where the game asks its own "all of this type" question. Null if the save has none.
        /// </summary>
        private static List<ZXEntity> AllOfOneType()
        {
            int own = Settlements.Settlements.Active ? Settlements.Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer) : 0;
            List<ZXEntity> mine = DXGame.Current.Entities.OfType<Structure>().Cast<ZXEntity>()
                .Where(z => !z.Disposed && z.InScene && z.Team == ZXTeamType.Player && !(z is CommandCenter) && z.get_Params().CanBeDestroyed)
                .Where(z => own == 0 || Settlements.Settlements.OwnerOf(z) == own)
                .Where(z => z.get_CCommandable()?.AvailableCommands?.OfType<Destroy>().FirstOrDefault() is Destroy d && d.IsEnabledFor(z))
                .OrderBy(z => z.ID).ToList();
            foreach (var g in mine.GroupBy(z => z.GetType()).OrderBy(g => g.Key.Name, StringComparer.Ordinal))
            {
                int total = ZXGame.get_Current().EntitiesOfType(g.Key).Count();
                if (total >= 2 && total <= 3 && g.Count() == total) return g.ToList();
            }
            ZXEntity unique = mine.FirstOrDefault(z => z.get_Params().MaxInstances == 1);
            return unique == null ? null : new List<ZXEntity> { unique };
        }

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class TestFramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { TestFrame(); }
                catch (Exception ex) { _testStep = 0; Log.Error("DemolishTest: FAIL with an exception", ex); }
            }
        }

        private static void TestCheck(string what, bool ok, string detail)
        {
            if (ok) Log.Info("DemolishTest: PASS " + what);
            else Log.Error("DemolishTest: FAIL " + what + " (" + detail + ")");
        }

        private static void TestWaitFor(int ms, int nextStep)
        {
            _testStep = nextStep;
            _testWaitMs = ms;
            TestWait.Restart();
        }

        private static string Alive(List<ZXEntity> list) => list.Count(e => !e.Disposed && DXGame.Current.GetEntityByID(e.ID) != null) + " of " + list.Count + " still there";
        private static bool AllAlive(List<ZXEntity> list) => list.All(e => !e.Disposed && DXGame.Current.GetEntityByID(e.ID) != null);
        private static bool AllGone(List<ZXEntity> list) => list.All(e => e.Disposed || DXGame.Current.GetEntityByID(e.ID) == null);

        /// <summary>Select these buildings and press Demolish, as the command panel does.</summary>
        private static void PressDemolish(List<ZXEntity> buildings)
        {
            var level = ZXSystem_GameLevel.get_Current();
            Destroy destroy = buildings[0].get_CCommandable().AvailableCommands.OfType<Destroy>().First();
            CSelectable.UnSelectAll();
            foreach (ZXEntity b in buildings) b.get_CSelectable().Selected = true;
            level._CurrentCommand = destroy;
            level._WasCurrentCommandActivated = false;
            level._CurrentTarget.Clear();
            level.OnSelectedTargetForCurrentCommand(alertWhenAllSelected: true);
        }

        private static void TestFrame()
        {
            if (_testStep > 0)
            {
                if (TestWait.ElapsedMilliseconds < _testWaitMs) return;
                TestStep();
                return;
            }
            if (TestPoll.ElapsedMilliseconds < 250) return;
            TestPoll.Restart();
            string path = Path.Combine(ModEntry.DataPath, "demolishtest" + Instance.FileSuffix + ".trigger");
            if (!File.Exists(path)) return;
            File.Delete(path);
            TestStart();
        }

        private static void TestStart()
        {
            var level = ZXSystem_GameLevel.get_Current();
            if (level == null) { Log.Error("DemolishTest: FAIL no level"); return; }
            int own = Settlements.Settlements.Active ? Settlements.Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer) : 0;
            List<ZXEntity> candidates = DXGame.Current.Entities.OfType<Structure>().Cast<ZXEntity>()
                .Where(z => !z.Disposed && z.InScene && z.Team == ZXTeamType.Player && !(z is CommandCenter) && z.get_Params().CanBeDestroyed)
                .Where(z => own == 0 || Settlements.Settlements.OwnerOf(z) == own)
                .Where(z => z.get_CCommandable()?.AvailableCommands?.OfType<Destroy>().FirstOrDefault() is Destroy d && d.IsEnabledFor(z))
                .OrderBy(z => z.ID).ToList();
            if (candidates.Count < 6) { Log.Error("DemolishTest: FAIL only " + candidates.Count + " own buildings that can be demolished (6 needed)"); return; }
            _testFour = candidates.Take(4).ToList();
            _testTwo = candidates.Skip(4).Take(2).ToList();
            Log.Info("DemolishTest: start with " + string.Join(", ", _testFour.Select(b => b.GetType().Name + " " + b.ID)) + " (A-C) and "
                     + string.Join(", ", _testTwo.Select(b => b.GetType().Name + " " + b.ID)) + " (D)");
            PressDemolish(_testFour);
            TestCheck("A: 4 buildings: the question is open", IsOpen, "no question");
            TestCheck("A: 4 buildings: no command left waiting", level._CurrentCommand == null, "current command " + level._CurrentCommand?.GetType().Name);
            TestWaitFor(6000, 1);
        }

        private static void TestStep()
        {
            switch (_testStep)
            {
                case 1:
                    TestCheck("A: nothing demolished while the question is open", AllAlive(_testFour), Alive(_testFour));
                    AnswerForTest(false);
                    TestWaitFor(3000, 2);
                    break;
                case 2:
                    TestCheck("B: No: the question is closed", !IsOpen, "still open");
                    TestCheck("B: No: nothing demolished", AllAlive(_testFour), Alive(_testFour));
                    PressDemolish(_testFour);
                    TestCheck("C: asked again", IsOpen, "no question");
                    AnswerForTest(true);
                    TestWaitFor(3000, 3);
                    break;
                case 3:
                    TestCheck("C: Yes: the question is closed", !IsOpen, "still open");
                    TestCheck("C: Yes: all 4 demolished (through lockstep)", AllGone(_testFour), Alive(_testFour));
                    PressDemolish(_testTwo);
                    TestCheck("D: 2 buildings: no question", !IsOpen, "a question is open");
                    if (IsOpen) AnswerForTest(false);
                    TestWaitFor(3000, 4);
                    break;
                case 4:
                    TestCheck("D: 2 buildings: both demolished", AllGone(_testTwo), Alive(_testTwo));
                    _testAll = AllOfOneType();
                    if (_testAll == null) { Log.Error("DemolishTest: FAIL E: no building type with only 2-3 buildings (all own) and no unique building"); _testStep = 0; break; }
                    Log.Info("DemolishTest: E: all buildings of one type / a unique building: " + string.Join(", ", _testAll.Select(b => b.GetType().Name + " " + b.ID)));
                    _otherQuestionsAtStep = _otherQuestions;
                    _suppressedAtStep = _suppressedQuestions;
                    PressDemolish(_testAll);
                    TestCheck("E: all of one type: one question is open", IsOpen, "no question");
                    TestWaitFor(4000, 5); // a Shot at trigger + ~17 s shows it
                    break;
                case 5:
                    TestCheck("E: nothing demolished while the question is open", AllAlive(_testAll), Alive(_testAll));
                    AnswerForTest(true);
                    TestWaitFor(3000, 6);
                    break;
                case 6:
                    TestCheck("E: Yes: the question is closed (no second question)", !IsOpen && !GameQuestionOpen(), "a question is still open");
                    TestCheck("E: no question swallowed inside the applied order", _suppressedQuestions == _suppressedAtStep, (_suppressedQuestions - _suppressedAtStep) + " swallowed");
                    TestCheck("E: Yes: all demolished (through lockstep)", AllGone(_testAll), Alive(_testAll));
                    _testStep = 0;
                    Log.Info("DemolishTest: done");
                    break;
            }
        }
    }
}
