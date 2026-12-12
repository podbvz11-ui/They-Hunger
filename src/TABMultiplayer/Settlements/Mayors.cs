using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.GameSystems;
using ZX.GUI;


namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Phase C step 8, and a fix for the shared colony: the mayor choice in a multiplayer game.
    ///
    /// The game's own mayor choice is local: its window draws the two candidates from the level's random numbers at a
    /// moment set by real time, and a click applies the mayor on that PC only. In a lockstep game that desyncs. Here:
    ///  - the simulation (end of a tick, every PC) sees when a settlement (or, without settlements, the colony) reaches
    ///    the next mayor's colonists, and picks the two candidates with its own seeded random numbers;
    ///  - the players of that settlement get a window (ours; the game's window is not shown in multiplayer);
    ///  - a click is a vote that goes through lockstep (InputCapture kind MayorVote). When every player of the
    ///    settlement voted, the mayor with the most votes is chosen on every PC at the same tick; a tie goes to the vote
    ///    of the lowest player slot. Without any vote within 60 s (1800 ticks) the first candidate is chosen.
    /// Known limit: a mayor's bonuses to unit and building stats (ZXDefaultParams.ApplyMods) change the game's shared
    /// parameters, so in a settlement game they apply to every settlement (to-do).
    /// </summary>
    internal static class Mayors
    {
        private sealed class Choice
        {
            public int Group, Level;
            public long Start;
            public string[] Ids;
            public readonly SortedDictionary<int, int> Votes = new SortedDictionary<int, int>(); // player -> candidate
        }

        private const int DeadlineTicks = 1800;
        private static readonly Dictionary<int, Choice> Pending = new Dictionary<int, Choice>();
        private static readonly ConcurrentQueue<Action> Ui = new ConcurrentQueue<Action>();
        private static ZXWindow _window;
        private static int _windowLevel;

        public static void Reset()
        {
            lock (Pending) Pending.Clear();
            while (Ui.TryDequeue(out _)) { }
            _window = null;
        }

        private static bool Enabled =>
            Net.Lockstep.Active && ZXLevelExtension.get_Current()?.AllowMayors == true && ZXCampaign.get_Current() == null;

        /// <summary>Who chooses: each standing settlement, or 0 = the whole shared colony.</summary>
        private static IEnumerable<int> Groups() =>
            Settlements.Active ? Enumerable.Range(1, Settlements.Count).Where(g => !Defeat.HasFallen(g)) : new[] { 0 };

        private static List<int> Members(int group) =>
            Net.Session.GamePlayers.Where(p => group == 0 || Settlements.SettlementOfPlayer(p) == group).OrderBy(p => p).ToList();

        private static int GroupOf(int player) => Settlements.Active ? Settlements.SettlementOfPlayer(player) : 0;

        private static void Load(int group)
        {
            if (group > 0) Economy.Ensure(group);
        }

        // ---------------- simulation (the same on every PC) ----------------

        /// <summary>Logic thread, end of a tick.</summary>
        public static void OnTickEnd(long tick)
        {
            if (!Enabled) return;
            bool testStart = tick == (DeterminismTest.CurrentConfig?.TestMayorAtTick ?? 0);
            if (tick % 30 != 0 && !testStart) return;
            int before = Economy.Loaded;
            try
            {
                foreach (int g in Groups())
                {
                    Choice open;
                    lock (Pending) Pending.TryGetValue(g, out open);
                    if (open != null)
                    {
                        if (tick - open.Start >= DeadlineTicks) Decide(open, "time is up");
                        continue;
                    }
                    Load(g);
                    ZXLevelState st = ZXLevelState.get_Current();
                    if (st == null) continue;
                    int level = st.MayorStates.Count + 1;
                    if (level > 4) continue;
                    if (testStart) st.set_ChoosingMayor(true); // test: as if the colonists were reached
                    if (!st.get_ChoosingMayor() && st.get_TotalColonists() < ZXMayor.GetNColonistPerLevel(level)) continue;
                    string[] ids = Candidates(g, level);
                    if (ids == null) continue;
                    st.set_ChoosingMayor(true);
                    var choice = new Choice { Group = g, Level = level, Start = tick, Ids = ids };
                    lock (Pending) Pending[g] = choice;
                    Log.Info("Mayors: " + Who(g) + " chooses mayor level " + level + " at tick " + tick + ": " + ids[0] + " or " + ids[1]
                             + " (voters " + string.Join(",", Members(g)) + ")");
                    if (Members(g).Contains(Net.Lockstep.LocalPlayer)) Ui.Enqueue(() => ShowWindow(choice));
                }
            }
            catch (Exception ex) { Log.Error("Mayors: tick check failed", ex); }
            finally { Economy.Ensure(before); }
        }

        /// <summary>Two candidates (a man and a woman of that level), from our own seeded random numbers.</summary>
        private static string[] Candidates(int group, int level)
        {
            List<ZXMayor> men = ZXMayor.All.Values.Where(m => m.Level == level && m.Gender == ZXGenderType.Male).OrderBy(m => m.ID, StringComparer.Ordinal).ToList();
            List<ZXMayor> women = ZXMayor.All.Values.Where(m => m.Level == level && m.Gender == ZXGenderType.Female).OrderBy(m => m.ID, StringComparer.Ordinal).ToList();
            if (men.Count == 0 || women.Count == 0) { Log.Error("Mayors: no candidates for level " + level); return null; }
            uint h = 2166136261;
            foreach (char c in (Net.Session.SaveName ?? "") + "|" + group + "|" + level) { h ^= c; h *= 16777619; }
            var random = new Random((int)(h & 0x7fffffff));
            return new[] { men[random.Next(men.Count)].ID, women[random.Next(women.Count)].ID };
        }

        /// <summary>Lockstep applies a vote (main thread, frame start; every PC).</summary>
        public static void ApplyVote(int player, int level, int candidate)
        {
            int g = GroupOf(player);
            Choice choice;
            lock (Pending) Pending.TryGetValue(g, out choice);
            if (choice == null || choice.Level != level || candidate < 0 || candidate > 1 || !Members(g).Contains(player))
            {
                Log.Info("Mayors: vote of player " + player + " for level " + level + " ignored (no such choice open)");
                return;
            }
            choice.Votes[player] = candidate;
            List<int> members = Members(g);
            string name = Name(choice.Ids[candidate]);
            Log.Info("Mayors: player " + player + " voted for " + name + " (" + choice.Votes.Count + "/" + members.Count + ")");
            if (members.Count > 1 && members.Contains(Net.Lockstep.LocalPlayer))
                Show(PlayerName(player) + "님이 " + name + "에게 투표했습니다 (" + choice.Votes.Count + "/" + members.Count + ")", Color.YellowGreen);
            if (choice.Votes.Count >= members.Count) Decide(choice, "everyone voted");
        }

        private static void Decide(Choice choice, string why)
        {
            int[] count = new int[2];
            foreach (int v in choice.Votes.Values) count[v]++;
            int winner = count[1] > count[0] ? 1 : count[0] > count[1] ? 0
                : choice.Votes.Count > 0 ? choice.Votes.First().Value : 0; // tie: the lowest slot's vote
            int before = Economy.Loaded;
            try
            {
                Load(choice.Group);
                ZXLevelState st = ZXLevelState.get_Current();
                ZXMayor chosen = ZXMayor.All[choice.Ids[winner]];
                ZXMayor other = ZXMayor.All[choice.Ids[1 - winner]];
                MayorParams.Target = choice.Group; // its stat bonuses only for this settlement
                try { chosen.ActivateOnLevelState(st); }
                finally { MayorParams.Target = 0; }
                st.set_ChoosingMayor(false);
                st.IDImagesUsedByMayors.Add(other.Image.ID);
                lock (Pending) Pending.Remove(choice.Group);
                Log.Info("Mayors: " + Who(choice.Group) + " has mayor " + chosen.ID + " (level " + choice.Level + ", " + why + ", votes "
                         + count[0] + ":" + count[1] + ") at tick " + DeterministicClock.Ticks);
                bool ours = Members(choice.Group).Contains(Net.Lockstep.LocalPlayer);
                string text = ours ? "새 시장: " + chosen.Name + ". " + chosen.Features
                                   : WhoDisplay(choice.Group) + "의 새 시장: " + chosen.Name;
                Ui.Enqueue(() =>
                {
                    if (ours && _window != null && _windowLevel == choice.Level) { try { _window.Hide(null); } catch { } _window = null; }
                    Show(text, Color.YellowGreen);
                });
            }
            catch (Exception ex) { Log.Error("Mayors: applying the mayor failed", ex); }
            finally { Economy.Ensure(before); }
        }

        // ---------------- screen (this PC only) ----------------

        private static void ShowWindow(Choice choice)
        {
            if (DXModalScreen.IsInModal) { Ui.Enqueue(() => ShowWindow(choice)); return; } // after the open menu
            if (TestAutoVote(choice)) return;
            try
            {
                int voters = Members(choice.Group).Count;
                var w = new ZXWindow(ZXGame.W("ChooseYourMayorTitle") + (voters > 1 ? " (투표: 플레이어 " + voters + "명)" : ""), ZXWindow.TWindowType.MessageBox);
                float x = DXScene.Unit * 30f;
                foreach (string id in choice.Ids)
                {
                    ZXMayor m = ZXMayor.All[id];
                    DXObject_ProjectClip card = Clips.Interface.get_ControlChooseMayor().GetDXObject(DXScene.ScreenVirtualRatio);
                    card.ChangeObjectText("@Name", m.Name);
                    m.Image.SetImageFor(card["@Image"]);
                    card.ChangeObjectText("@Quote", m.Quote);
                    card.ChangeObjectText("@Features", m.Features);
                    card.ChangeObjectText("@Level", ZXHelper.ToRoman(m.Level));
                    card.ChangeObjectText("@LevelLabel", ZXGame.W("MayorLevel"));
                    foreach (string hide in new[] { "@ColonistsNeeded", "@IconColonists", "@Period", "@BackgroundPeriod" }) card[hide].Visible = false;
                    card.X = x;
                    x += card.Width + DXScene.Unit * 50f;
                    w.OContent.AddObject(card);
                }
                ZXButtonSteam left = w.AddButton(ZXWindow.TButtonPosition.Left, ZXGame.W("ButtonChooseMayor"), null, DXKeys.None, -30);
                ZXButtonSteam right = w.AddButton(ZXWindow.TButtonPosition.Right, ZXGame.W("ButtonChooseMayor"), null, DXKeys.None, -30);
                left.Activated += _ => Vote(choice, 0);
                right.Activated += _ => Vote(choice, 1);
                w.Show(null, ZXWindowAnimationType.Blend);
                _window = w;
                _windowLevel = choice.Level;
            }
            catch (Exception ex) { Log.Error("Mayors: could not show the choice", ex); }
        }

        private static void Vote(Choice choice, int candidate)
        {
            try { _window?.Hide(null); } catch { }
            _window = null;
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.MayorVote, Slot = choice.Level, CommandId = candidate });
            if (Members(choice.Group).Count > 1) Show(Name(choice.Ids[candidate]) + "에게 투표했습니다. 다른 플레이어들을 기다리는 중입니다.", Color.YellowGreen);
        }

        /// <summary>Test (TestMayorAutoVote): vote at once, odd players for the first candidate, even players for the second.</summary>
        private static bool TestAutoVote(Choice choice)
        {
            if (DeterminismTest.CurrentConfig?.TestMayorAutoVote != true) return false;
            int candidate = Net.Lockstep.LocalPlayer % 2 == 1 ? 0 : 1;
            Log.Info("Mayors: test vote of player " + Net.Lockstep.LocalPlayer + " for candidate " + candidate);
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.MayorVote, Slot = choice.Level, CommandId = candidate });
            return true;
        }

        private static string Name(string id) => ZXMayor.All.TryGetValue(id, out ZXMayor m) ? m.Name : id;

        private static string Who(int group) => group == 0 ? "the colony" : "settlement " + group; // log

        private static string WhoDisplay(int group) => group == 0 ? "정착지" : group + "번 정착지";

        private static string PlayerName(int player)
        {
            Net.Session.Slot slot = Net.Session.Slots.FirstOrDefault(s => s.Player == player);
            return slot != null && slot.Name.Length > 0 ? slot.Name : "플레이어 " + player;
        }

        private static void Show(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 10000); }
            catch (Exception ex) { Log.Error("Mayors: could not show a message", ex); }
        }

        // ---------------- patches ----------------

        /// <summary>No game mayor window in multiplayer: ours replaces it.</summary>
        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.ShowChooseMajorWindow))]
        private static class GameWindowPatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => !Net.Lockstep.Active;
        }

        /// <summary>Main thread, before drawing: our windows and messages.</summary>
        [HarmonyPatch(typeof(DXGame), "RenderFrame")]
        private static class UiPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (Ui.IsEmpty || !DeterminismTest.LevelReady) return;
                int n = Ui.Count;
                for (int i = 0; i < n && Ui.TryDequeue(out Action a); i++)
                {
                    try { a(); }
                    catch (Exception ex) { Log.Error("Mayors: screen update failed", ex); }
                }
            }
        }
    }
}
