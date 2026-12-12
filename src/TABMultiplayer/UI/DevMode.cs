using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Determinism;
using TABMultiplayer.Settlements;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;
using ZX.GUI;
using ZX.Systems;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Developer mode (user 2026-12-11): Ctrl+F10 in a They Hunger game opens a window of test tools: resources, supply,
    /// the whole map, research, instant building, waves now, clearing zombies, invulnerability, soldiers and the game
    /// speed. In a game of several players only the host may use it, and everyone is told what was done.
    ///
    /// Simulation: every tool that changes the game is a lockstep order (InputCapture kind Dev, Slot = the tool,
    /// CommandId = its argument), applied by every PC at the same frame start, in the ordering player's settlement.
    /// What the tools leave behind (extra storage and supply, invulnerability) is per game: reset at the level load,
    /// not saved (a resync or a reload ends it on every PC alike).
    /// </summary>
    internal static class DevMode
    {
        internal enum Tool { Resources = 1, Supply, RevealMap, Research, FinishBuilding, RegularWave, BossWave, KillWave, KillAll, Invulnerable, Soldiers, Speed }

        private static readonly Dictionary<int, int> ExtraStorage = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> ExtraSupply = new Dictionary<int, int>();
        private static readonly HashSet<int> Invulnerable = new HashSet<int>();
        private static ZXWindowTab _window;
        private static DXTextObject _status;
        private static int _speed = 1;

        /// <summary>Level load (every PC): nothing of an earlier game's tools stays.</summary>
        public static void Reset()
        {
            lock (ExtraStorage) { ExtraStorage.Clear(); ExtraSupply.Clear(); Invulnerable.Clear(); }
            _speed = 1;
        }

        public static int StorageOf(int s) { lock (ExtraStorage) return ExtraStorage.TryGetValue(s, out int v) ? v : 0; }

        /// <summary>Test (BuildingLevels' level test, logic tick on every PC): more storage for a settlement, as the resources tool gives.</summary>
        internal static void AddTestStorage(int s, int add) { lock (ExtraStorage) ExtraStorage[s] = StorageOf(s) + add; }

        public static int SupplyOf(int s) { lock (ExtraStorage) return ExtraSupply.TryGetValue(s, out int v) ? v : 0; }

        public static bool IsInvulnerable(int s) { lock (ExtraStorage) return Invulnerable.Contains(s); }

        private static bool Several => Net.Lockstep.ActivePlayers().Count > 1;

        /// <summary>Only the host in a game of several players.</summary>
        private static bool Allowed(int player) => !Several || player == 1;

        // ---------------- the key and the window ----------------

        private static bool _swallowF10Up;

        [HarmonyPatch(typeof(DXGame), "ProcessKeyDown")]
        private static class KeyDownPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXKeys key)
            {
                if (key != DXKeys.F10) return true;
                DXInputState input = DXInputState.Current;
                if (input == null || !input.IsKeyPressed(DXKeys.Control)) return true;
                _swallowF10Up = true; // F10 alone is the game's colony screenshot
                try
                {
                    if (_window != null) { Close(); return false; }
                    if (InGameChat.IsOpen || TextField.HasLiveFocus || DXModalScreen.IsInModal) return false;
                    if (ZXSystem_GameLevel.get_Current() == null || !Founding.Enabled || !DeterminismTest.LevelReady) return false;
                    if (!Allowed(Net.Lockstep.LocalPlayer)) { Message("개발자 모드는 방장만 쓸 수 있습니다.", Color.Orange); return false; }
                    Show();
                }
                catch (Exception ex) { Log.Error("DevMode: Ctrl+F10 failed", ex); }
                return false;
            }
        }

        [HarmonyPatch(typeof(DXGame), "ProcessKeyUp")]
        private static class KeyUpPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXKeys key)
            {
                if (key != DXKeys.F10 || !_swallowF10Up) return true;
                _swallowF10Up = false;
                return false;
            }
        }

        private static readonly (string Text, Tool Tool, int Arg)[] Buttons =
        {
            ("자원 받기 (금 +5000, 나머지 +1000, 저장 +1000)", Tool.Resources, 0),
            ("인구·일꾼·식량·에너지 +100", Tool.Supply, 0),
            ("맵 전체 보기 (좀비 포함)", Tool.RevealMap, 0),
            ("연구 모두 완료", Tool.Research, 0),
            ("건설·훈련·연구 즉시 완료", Tool.FinishBuilding, 0),
            ("병사 10명 소환", Tool.Soldiers, 0),
            ("일반 웨이브 지금 오기", Tool.RegularWave, 0),
            ("보스 웨이브 지금 오기", Tool.BossWave, 0),
            ("웨이브 좀비 모두 제거", Tool.KillWave, 0),
            ("맵의 좀비 모두 제거", Tool.KillAll, 0),
            ("내 정착지 무적 켜기/끄기", Tool.Invulnerable, 0),
            ("게임 속도 x1", Tool.Speed, 1),
            ("게임 속도 x2", Tool.Speed, 2),
            ("게임 속도 x4", Tool.Speed, 4),
            ("게임 속도 x8", Tool.Speed, 8),
        };

        public static void Show()
        {
            if (_window != null) return;
            try
            {
                _window = new ZXWindowTab("개발자 모드 (Ctrl+F10)");
                _window.Center = DXScene.Current.RootObject.Center;
                DXScrollablePanel panel = _window.AddPage("테스트 도구").Panel;
                DXObject c = panel.Content;
                float u = DXScene.ScreenVirtualUnit, colW = (panel.ContentWidth - u * 30f) / 2f, h = u * 26f, y0 = u * 8f;
                for (int i = 0; i < Buttons.Length; i++)
                {
                    var b = Buttons[i];
                    var button = new ZXButtonScreen(b.Text) { TextRenderer = TextTemplates.Interface.get_ButtonGreen(), Height = h, Width = colW };
                    button.Update();
                    button.Location = new PointF(u * 10f + (i % 2) * (colW + u * 10f), y0 + (i / 2) * (h + u * 8f));
                    button.Activated += _ => Send(b.Tool, b.Arg);
                    c.AddObject(button);
                }
                float y = y0 + ((Buttons.Length + 1) / 2) * (h + u * 8f) + u * 6f;
                _status = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                    Text = StatusText(""),
                    MouseClickInteractionEnabled = false,
                    ColorHue = Color.LightGray,
                };
                _status.Width = panel.ContentWidth - u * 20f;
                _status.SetHeightAutomatically();
                _status.Location = new PointF(u * 10f, y);
                c.AddObject(_status);
                _window.AddButton(ZXWindow.TButtonPosition.Center, "닫기", null, DXKeys.Escape, 0).Activated += _ => Close();
                _window.Show(null, ZXWindowAnimationType.Blend);
                // A window pauses a game of one (ZXWindow.Show): the tools are for a running game, so it goes on (a session
                // never pauses). Unpausing sets the speed back to 1: the chosen one again.
                if (!_window._WasPaused && ZXGame.get_Current()?.Paused == true)
                {
                    ZXGame.get_Current().Paused = false;
                    DXGame.Current.GameSpeed = _speed;
                }
                Log.Info("DevMode: window opened");
            }
            catch (Exception ex)
            {
                Log.Error("DevMode: could not open the window", ex);
                _window = null;
            }
        }

        public static void Close()
        {
            ZXWindowTab w = _window;
            _window = null;
            _status = null;
            if (w == null) return;
            try { w.Hide(null); } catch (Exception ex) { Log.Error("DevMode: closing failed", ex); }
        }

        private static string StatusText(string last)
        {
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            int day = 0;
            try { day = ZXLevelState.get_Current()?.ColonyDays ?? 0; } catch { }
            return (last.Length > 0 ? "보냄: " + last + "\n" : "") + day + "일째 · 게임 속도 x" + _speed + " · 무적 " + (IsInvulnerable(own) ? "켜짐" : "꺼짐")
                   + (Several ? " · 방장이 쓴 도구는 모든 플레이어에게 알려집니다." : "")
                   + "\n속도를 올리면 PC 성능에 따라 실제로는 덜 빨라질 수 있습니다. 일시정지를 풀면 속도는 x1로 돌아옵니다.";
        }

        private static void Send(Tool tool, int arg)
        {
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.Dev, Slot = (int)tool, CommandId = arg });
            string name = Buttons.FirstOrDefault(b => b.Tool == tool && b.Arg == arg).Text ?? tool.ToString();
            Log.Info("DevMode: order " + tool + " " + arg + " sent");
            if (_status != null) { _status.Text = StatusText(name); _status.SetHeightAutomatically(); }
        }

        /// <summary>Test (ui command "dev N [arg]"): send a tool's order as the button does.</summary>
        public static void TestSend(int tool, int arg) => Send((Tool)tool, arg);

        private static void Message(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 6000); } catch { }
        }

        // ---------------- the order (every PC, frame start) ----------------

        public static void Apply(int player, int toolId, int arg)
        {
            var tool = (Tool)toolId;
            if (!Founding.Enabled) return;
            if (!Allowed(player)) { Log.Info("DevMode: player " + player + "'s order " + tool + " ignored (only the host)"); return; }
            int s = Founding.SettlementOf(player);
            if (s <= 0) s = 1;
            string done;
            int backContext = Settlements.Settlements.Active ? Settlements.Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Settlements.Active ? Economy.Loaded : 0;
            try
            {
                done = Run(tool, arg, s);
            }
            finally
            {
                if (Settlements.Settlements.Active) { Settlements.Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
            }
            Log.Info("DevMode: player " + player + " (settlement " + s + "): " + tool + " " + arg + " at tick " + DeterministicClock.Ticks + ": " + done);
            Message("개발자 모드" + (Several ? " (" + player + "번 플레이어)" : "") + ": " + done, Color.Violet);
        }

        private static string Run(Tool tool, int arg, int s)
        {
            ZXLevelState st = ZXLevelState.get_Current();
            switch (tool)
            {
                case Tool.Resources:
                    lock (ExtraStorage) ExtraStorage[s] = StorageOf(s) + 1000;
                    st.UpdateResourcesStats();
                    st.AddGold(5000); st.AddWood(1000); st.AddStone(1000); st.AddIron(1000); st.AddOil(1000);
                    return "자원 받음 (저장 한도 +" + StorageOf(s) + ")";
                case Tool.Supply:
                    lock (ExtraStorage) ExtraSupply[s] = SupplyOf(s) + 100;
                    st.UpdateResourcesStats();
                    return "인구·일꾼·식량·에너지 +" + SupplyOf(s);
                case Tool.RevealMap:
                    st.ShowFullMap = true;
                    SysMiniMapUpdater map = SysMiniMapUpdater.Current;
                    if (map != null) { map.FogEnabled = false; map.ShadowEnabled = false; map.UpdateAll(); }
                    return "맵 전체 보기 (좀비 포함)";
                case Tool.Research:
                {
                    int n = 0;
                    foreach (Technology t in ZXGame.get_Current().Commands.OfType<Technology>().ToList())
                        if (!st.IsCommandExecutedInThisLevel(t)) { st.SetCommandExecutedForThisLevel(t, set: true); n++; }
                    return "연구 " + n + "개 완료";
                }
                case Tool.FinishBuilding:
                {
                    int n = 0;
                    foreach (CBuildable b in DXGame.Current.ComponentsOfType<CBuildable>().Where(b => b?.Entity != null && !b.Entity.Disposed && Mine(b.Entity, s)).OrderBy(b => b.Entity.ID).ToList())
                    {
                        b.BuildingFactor = 1f;
                        CLife life = b.Entity.GetComponent<CLife>();
                        if (life != null && life.Damage > 0) life.AddLife(life.Damage);
                        n++;
                    }
                    return "건설·훈련·연구 " + n + "개 즉시 완료";
                }
                case Tool.Soldiers:
                    return Spawn(s, "SoldierRegular", 10);
                case Tool.RegularWave:
                    return WaveNow(st, ZombieBase.RegularWave, "Zombie wave:", "일반 웨이브");
                case Tool.BossWave:
                    return WaveNow(st, ZombieBase.BossWave, "Boss wave:", "보스 웨이브");
                case Tool.KillWave:
                case Tool.KillAll:
                {
                    int n = 0;
                    foreach (Zombie z in DXGame.Current.EntitiesOfType(typeof(Zombie)).OfType<Zombie>().Where(z => !z.Disposed && (tool == Tool.KillAll || z.AttackCommandCenter)).OrderBy(z => z.ID).ToList())
                    {
                        z.get_CLife()?.AddDamage(1000000, false, ZXDamageType.Shot);
                        n++;
                    }
                    return (tool == Tool.KillAll ? "맵의 좀비 " : "웨이브 좀비 ") + n + "마리 제거";
                }
                case Tool.Invulnerable:
                {
                    bool on;
                    lock (ExtraStorage) { on = Invulnerable.Add(s); if (!on) Invulnerable.Remove(s); }
                    return s + "번 정착지 무적 " + (on ? "켜짐" : "꺼짐");
                }
                case Tool.Speed:
                {
                    int speed = arg == 2 || arg == 4 || arg == 8 ? arg : 1;
                    _speed = speed;
                    DXGame.Current.GameSpeed = speed;
                    return "게임 속도 x" + speed;
                }
            }
            return "알 수 없는 도구 " + tool;
        }

        private static bool Mine(DXEntity e, int s) =>
            Settlements.Settlements.Active ? Settlements.Settlements.OwnerOf(e) == s : (e as ZXEntity)?.Team == ZXTeamType.Player;

        /// <summary>
        /// The waves of a kind come now: the main wave and its parts that have begun (their first day has passed) move so
        /// that their next time is now; later ones keep their rhythm from here.
        /// </summary>
        private static string WaveNow(ZXLevelState st, string main, string partPrefix, string name)
        {
            int now = st.ColonyHours;
            int moved = 0;
            // The regular wave is two events since the calm days (2026-12-12): the one whose day has come, not both.
            bool mainNow = st.LevelEvents.Any(e => e != null && e.Name == main && e.GameTimeH <= now && (e.MaxRepetitions <= 0 || e.NTimesTriggered < e.MaxRepetitions));
            bool mainTaken = false;
            foreach (ZXLevelEvent ev in st.LevelEvents.Where(e => e != null && (e.Name == main || (e.Name ?? "").StartsWith(partPrefix, StringComparison.Ordinal))).OrderBy(e => e.ID).ToList())
            {
                if (ev.Name != main && ev.GameTimeH > now) continue; // a part whose day has not come
                if (ev.Name == main && ((mainNow && ev.GameTimeH > now) || mainTaken)) continue;
                if (ev.MaxRepetitions > 0 && ev.NTimesTriggered >= ev.MaxRepetitions) continue;
                int next = ev._StartTimeH + ev.NTimesTriggered * Math.Max(0, ev.RepeatTimeH);
                int delta = next - now;
                if (delta <= 0) continue;
                ev._StartTimeH -= delta;
                ev._StartNotifyTimeH -= delta;
                moved++;
                if (ev.Name == main) mainTaken = true;
            }
            return name + " 지금 옴 (" + moved + "개 묶음)";
        }

        private static string Spawn(int s, string unitName, int count)
        {
            CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>().Where(c => !c.Disposed && Mine(c, s)).OrderBy(c => c.ID).FirstOrDefault();
            if (cc == null) return "본부가 없어 소환하지 못함";
            MethodInfo getter = typeof(EntityTemplates.Units).GetMethod("get_" + unitName, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (!(getter?.Invoke(null, null) is DXEntityTemplate template)) template = EntityTemplates.Units.get_Ranger();
            var made = 0;
            Rectangle a = cc.CellArea;
            var used = new HashSet<Point>();
            SimRandom.EnterLevelLoad(); // seeded IDs
            try
            {
                for (int r = 2; r <= 12 && made < count; r++)
                    for (int x = a.Left - r; x < a.Right + r && made < count; x++)
                        for (int y = a.Top - r; y < a.Bottom + r && made < count; y++)
                        {
                            if (x > a.Left - r && x < a.Right + r - 1 && y > a.Top - r && y < a.Bottom + r - 1) continue;
                            var p = new Point(x, y);
                            if (!DXWorldGrid.ExistCell(p) || used.Contains(p) || !DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All)) continue;
                            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) used.Add(new Point(x + dx, y + dy));
                            DXEntity u = template.CreateInstance();
                            u.Cell = p;
                            u.AddToScene();
                            made++;
                        }
            }
            finally { SimRandom.ExitLevelLoad(); }
            return (template.Name ?? unitName) + " " + made + "명 소환";
        }

        /// <summary>No damage to an invulnerable settlement's buildings and units (after the other damage rules).</summary>
        [HarmonyPatch(typeof(CLife), "ComputeAppliedDamage")]
        private static class DamagePatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.Low)]
            private static void Postfix(CLife __instance, ref int __result)
            {
                if (__result <= 0) return;
                lock (ExtraStorage) if (Invulnerable.Count == 0) return;
                DXEntity e = __instance.Entity;
                if (e == null || e is Zombie || !(e is ZXEntity z) || z.Team != ZXTeamType.Player) return;
                int s = Settlements.Settlements.Active ? Settlements.Settlements.OwnerOf(e) : 1;
                if (IsInvulnerable(s)) __result = 0;
            }
        }
    }
}
