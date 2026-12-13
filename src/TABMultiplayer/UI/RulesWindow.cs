using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Settlements;
using ZX;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// They Hunger's rules in a window (user 2026-12-11: "a key the game does not use shows the rules"): F1, which the game
    /// leaves free (only Ctrl+F1 and Alt+F1 are its debug keys). In a They Hunger game and on the main menu; F1 again or
    /// Close shuts it. The numbers are this game's (HungerRules, ZombieBase.Schedule), or the lobby's on the main menu.
    ///
    /// UI only: it reads the rules the game started with, never the simulation's entities, and sends no order.
    /// </summary>
    internal static class RulesWindow
    {
        private static ZXWindowTab _window;

        public static bool IsOpen => _window != null;

        [HarmonyPatch(typeof(DXGame), "ProcessKeyDown")]
        private static class KeyDownPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXKeys key)
            {
                if (key != DXKeys.F1) return true;
                try
                {
                    DXInputState input = DXInputState.Current;
                    if (input != null && (input.IsKeyPressed(DXKeys.Control) || input.IsKeyPressed(DXKeys.Menu) || input.IsKeyPressed(DXKeys.Shift))) return true;
                    if (InGameChat.IsOpen || TextField.HasLiveFocus) return true;
                    if (_window != null) { Close(); return false; }
                    if (DXModalScreen.IsInModal || !Wanted()) return true;
                    Show();
                    return false;
                }
                catch (Exception ex) { Log.Error("RulesWindow: F1 failed", ex); return true; }
            }
        }

        /// <summary>A They Hunger game, or the main menu.</summary>
        private static bool Wanted() =>
            ZXSystem_GameLevel.get_Current() != null ? Founding.Enabled : ZXGame.get_Current()?.CurrentGameSystem is ZXSystem_StartScreen;

        public static void Show()
        {
            if (_window != null) return;
            try
            {
                bool inGame = ZXSystem_GameLevel.get_Current() != null && Founding.Enabled;
                int final = inGame ? GameEnd.FinalDay : Net.Session.FinalDay;
                int tough = inGame ? HungerRules.ToughPerDay : Net.Session.ToughPerDay;
                int waves = inGame ? HungerRules.WavePercent : Net.Session.WavePercent;
                _window = new ZXWindowTab("They Hunger 규칙 (F1)");
                _window.Center = DXScene.Current.RootObject.Center;
                Page(_window.AddPage("규칙").Panel, RulesText(final, tough, waves, inGame));
                Page(_window.AddPage("웨이브").Panel, WavesText(final, tough, waves));
                Page(_window.AddPage("경제와 강화").Panel, EconomyText());
                _window.AddButton(ZXWindow.TButtonPosition.Center, "닫기", null, DXKeys.Escape, 0).Activated += _ => Close();
                _window.Show(null, ZXWindowAnimationType.Blend);
                Log.Info("RulesWindow: opened (final day " + final + ", +" + tough + "% a day, waves " + waves + "%)");
            }
            catch (Exception ex)
            {
                Log.Error("RulesWindow: could not open", ex);
                _window = null;
            }
        }

        /// <summary>Test (ui command "rulespage N").</summary>
        public static void SelectPage(int page)
        {
            if (_window != null) _window.TabControl.SelectedIndex = page;
        }

        public static void Close()
        {
            ZXWindowTab w = _window;
            _window = null;
            if (w == null) return;
            try { w.Hide(null); } catch (Exception ex) { Log.Error("RulesWindow: closing failed", ex); }
        }

        /// <summary>Sections: a line starting with "# " is a heading, the others are text.</summary>
        private static void Page(DXScrollablePanel panel, string text)
        {
            DXObject c = panel.Content;
            float u = DXScene.ScreenVirtualUnit, w = panel.ContentWidth - u * 10f, y = u * 6f;
            foreach (string block in text.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string body = block;
                if (body.StartsWith("# ", StringComparison.Ordinal))
                {
                    int nl = body.IndexOf('\n');
                    string title = nl < 0 ? body.Substring(2) : body.Substring(2, nl - 2);
                    body = nl < 0 ? "" : body.Substring(nl + 1);
                    var t = new DXTextObject
                    {
                        TextRenderer = TextTemplates.Interface.get_TitleSmall().GetNewStyle(null, ContentAlignment.MiddleLeft),
                        Text = title,
                        MouseClickInteractionEnabled = false,
                        ColorHue = Color.Gold,
                    };
                    t.Width = w;
                    t.SetHeightAutomatically();
                    t.Location = new PointF(u * 5f, y);
                    c.AddObject(t);
                    y += t.Height + u * 4f;
                }
                if (body.Length == 0) continue;
                var b = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                    Text = body,
                    MouseClickInteractionEnabled = false,
                };
                b.Width = w;
                b.SetHeightAutomatically();
                b.Location = new PointF(u * 5f, y);
                c.AddObject(b);
                y += b.Height + u * 14f;
            }
        }

        private static string RulesText(int final, int tough, int waves, bool inGame) =>
            "# 목표\n" +
            "· 맵 한가운데 좀비 기지에서 웨이브가 계속 나옵니다. 내 본부(지휘본부)를 지키며 버티세요.\n" +
            "· " + final + "일에 최종 웨이브가 옵니다. 그 뒤 " + GameEnd.HoldHours + "시간 동안 본부가 남아 있으면 생존(승리)입니다.\n" +
            "· 본부가 부서진 플레이어만 탈락합니다. 그 정착지로 가던 좀비는 남은 정착지로 갑니다. 모두 탈락하면 게임이 끝납니다." +
            "\n\n# 시작\n" +
            "· 시작 유닛이 맵 가운데 근처에 나옵니다. 절벽과 바위로 둘러싸인 명당으로 데려가 본부를 지으세요.\n" +
            "· 명당마다 자원 양은 같습니다. 입구가 좁은 곳을 벽으로 막으세요.\n" +
            "· 플레이어끼리는 영향을 주지 않습니다 (자원 주기, 공격 없음). 웨이브는 정착지마다 똑같이 옵니다." +
            "\n\n# " + (inGame ? "이번 게임 규칙 (방장이 정함)" : "방 규칙 (방장이 정함)") + "\n" +
            "· 최종 웨이브: " + final + "일\n" +
            "· 웨이브 규모와 좀비 체력은 첫 웨이브(" + HungerRules.GrowthFromDay + "일)부터 늘어납니다. 강한 좀비 종류는 " + HungerRules.SpecialsFromDay + "일부터 섞입니다.\n" +
            "· 좀비 체력: " + (tough == 0 ? "게임 그대로" : WallLevels.ToughEveryDays + "일마다 오르고 오름폭도 점점 커집니다 (30일 " + HungerRules.ToughAt(30, tough, final) + "%, 최종일 " + HungerRules.ToughAt(final, tough, final) + "%)") + "\n" +
            "· 좀비 공격력: " + HungerRules.AttackFromDay + "일부터 " + HungerRules.AttackEveryHours + "시간마다 +" + HungerRules.AttackStepPercent + "% (최종일 +" + HungerRules.ZombieAttackOnDay(final) + "%)\n" +
            "· 웨이브 규모: x" + (waves / 100f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + (HungerRules.EarlyText(final, tough, waves) == "" ? "" : "\n· " + HungerRules.EarlyText(final, tough, waves)) +
            "\n\n# 단축키\n" +
            "· F1: 이 창   · Enter: 채팅   · Alt + 클릭: 지도에 위치 표시(핑)\n" +
            "· Alt 한 번: 건물과 유닛 체력바 항상 보이기/끄기   · Ctrl+F10: 개발자 모드 (테스트 도구, 여럿이면 방장만)";

        private static string WavesText(int final, int tough, int waves)
        {
            ZombieBase.Schedule d = ZombieBase.Schedule.For(final);
            return "# 웨이브\n" +
                   "· " + ZombieBase.FirstWaveDay + "일부터 " + ZombieBase.WaveEveryH + "시간마다 옵니다. 1시간 전에 알림과 미니맵 해골이 뜹니다. 게임 음악은 없습니다.\n" +
                   "· 날이 갈수록 강한 좀비가 섞입니다: 군인·러너 " + d.Soldiers + "일, 좀비 무리 " + d.Horde + "일, 뚱보·하피 " + d.Strong + "일, 독 좀비 " + d.Venom
                   + "일, 정예 " + d.Elite + "일, 변이체(하루 한 번부터) " + d.RegularMutant + "일, 거대 좀비(하루 한 번부터) " + d.RegularGiant + "일부터.\n" +
                   "· 특수 좀비는 날이 갈수록 많아집니다: 뚱보 " + d.Fat + "일부터 웨이브마다 더, 변이체 " + d.MoreMutants + "일부터 하루 두 번 더, 거대 좀비는 최종일까지 하루 4마리로.\n" +
                   "· " + HungerRules.SpecialsFromDay + "일 전에는 기본 웨이브만 옵니다 (규모는 " + HungerRules.GrowthFromDay + "일부터 늘어남).\n" +
                   "· 좀비 수는 최종일까지 늘어 처음의 약 4배가 됩니다. 중반에 붙는 무리는 더 빨리 늘어납니다.\n" +
                   "· 웨이브 좀비는 모두 뛰는 좀비만큼 빠르게 옵니다 (거대 좀비와 변이체 제외)." +
                   "\n\n# 보스 웨이브\n" +
                   "· " + d.FirstBoss + "일부터 " + d.BossEvery + "일마다 (8시간 전부터 카운트다운). 정예와 일반 좀비 큰 무리, " + d.Mutant + "일부터 변이체, " + d.BossGiant + "일부터 거대 좀비 여럿도 함께 옵니다.\n" +
                   "· 올 때마다 더 커집니다." +
                   "\n\n# 최종 웨이브\n" +
                   "· " + final + "일, 12시간 전 카운트다운. 거대 좀비 3, 변이체 2와 큰 무리.\n" +
                   "· " + GameEnd.HoldHours + "시간을 더 버티면 게임이 끝나고 결과 표가 나옵니다." +
                   "\n\n# 좀비 체력과 규모\n" +
                   "· 좀비 체력: " + (tough == 0 ? "게임 그대로" : WallLevels.ToughEveryDays + "일마다 오르고 오름폭도 점점 커집니다 (30일 " + HungerRules.ToughAt(30, tough, final) + "%, 최종일 " + HungerRules.ToughAt(final, tough, final) + "%)") + ". 화면 위 웨이브 줄과 좀비 정보 창에 오늘 값이 나옵니다.\n" +
                   "· 좀비 공격력: " + HungerRules.AttackFromDay + "일부터 " + HungerRules.AttackEveryHours + "시간마다 +" + HungerRules.AttackStepPercent + "%씩 오릅니다 (30일 +"
                   + HungerRules.ZombieAttackOnDay(30) + "%, 50일 +" + HungerRules.ZombieAttackOnDay(50) + "%, 최종일 +" + HungerRules.ZombieAttackOnDay(final) + "%). 벽을 강화하는 것만으로는 끝까지 버틸 수 없습니다.\n" +
                   "· 웨이브 규모 x" + (waves / 100f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ": 모든 웨이브의 좀비 수에 곱합니다.\n" +
                   (HungerRules.EarlyText(final, tough, waves) == "" ? "" : "· " + HungerRules.EarlyText(final, tough, waves) + "\n") +
                   "· 화면 위 웨이브 줄: 다음 웨이브까지 남은 시간, 다음 보스 웨이브, 최종 웨이브 날짜.";
        }

        private static string EconomyText() =>
            "# 시작 자원\n" +
            "· 본부를 지으면 금 300, 돌 20, 인구·일꾼 50, 식량 80, 금을 뺀 자원 저장 한도 300으로 시작하고, 본부 옆에 베테랑 레인저 " + StartKit.Rangers + "명이 옵니다.\n" +
            "· 명당 입구에 돌벽이 자동으로 세워집니다 (최소 " + StartKit.EntranceWalls + "개, 입구가 넓으면 다 막힐 만큼 더). 드나들려면 벽 일부를 허물고 성문을 지으세요." +
            "\n\n# 자원\n" +
            "· 나무, 돌, 철 칸 한 칸이 보통 게임의 4칸만큼 생산합니다. 금광은 없습니다.\n" +
            "· 방설정의 자원 배율이 x1보다 낮으면 자원 수입(금, 나무, 돌, 철, 석유)만 줄어듭니다. 식량, 에너지, 일꾼, 저장량은 그대로입니다.\n" +
            "· 자원 배율은 건물 생산량에 바로 들어갑니다. 상단 바와 건물 정보에 보이는 생산량이 실제로 들어오는 양입니다. 건물·군대 유지비는 줄지 않습니다.\n" +
            "· 건물 사이 간격 제한이 없습니다 (풍차끼리 4칸 등). 좀비가 가까이 있어도 지을 수 있습니다.\n" +
            "· 발전된 풍차, 발전소, 발전된 채석장, 발전된 농장은 없습니다. 대신 풍차, 채석장, 농장을 레벨업하세요.\n" +
            "· 명당마다 석유 시추 자리가 2곳 있습니다.\n" +
            "· 집은 텐트만 지을 수 있습니다. 나무집, 석조집, 어부의 집, 침묵의 탐망기는 이 모드에서 쓰지 않습니다." +
            "\n\n# 건물 레벨업\n" +
            "· 경제 건물을 선택하면 레벨업 버튼이 있습니다. 같은 종류의 건물은 레벨 하나를 함께 씁니다.\n" +
            "· 레벨마다 생산 +40% (3레벨 x1.8, 6레벨 x3). 레벨에 끝이 없습니다. 선택 정보 창에 레벨과 늘어난 값이 나옵니다.\n" +
            "· 비용: 건설비 x 지금 레벨 (석유는 그 1/5). 건물이나 유닛 수가 늘어도 비용은 같습니다. 텐트 레벨이 오르면 일꾼과 금이 늘어납니다. 레벨업과 강화는 식량을 더 먹지 않습니다." +
            "\n\n# 벽 강화\n" +
            "· 본부의 벽 강화 버튼. 단계마다 벽과 성문의 내구도 +40%.\n" +
            "· 벽과 성문은 " + WallRules.HealEveryTicks / WallRules.TicksPerSecond + "초마다 저절로 내구도가 가득 찹니다. 대신 직접 수리할 수 없습니다.\n" +
            "· 좀비에게 부서진 벽 자리에는 " + WallRules.BlockTicks / WallRules.TicksPerSecond + "초 동안 아무것도 지을 수 없습니다.\n" +
            "· 다른 건물은 좀비가 옆에 있어도 수리할 수 있습니다." +
            "\n\n# 유닛 카드\n" +
            "· 본부를 선택하면 카드 뽑기 버튼이 있습니다. 카드 3장 중 하나를 고르면 그 유닛 종류(레인저, 군인, 저격수, 루시퍼, 타나토스, 타이탄, 돌연변이)가 정착지 전체에서 강해집니다.\n" +
            "· 능력치: 공격력, 공격 속도, 사거리(드물게, 종류마다 최대 +" + UnitCards.RangeCap + "%). 어떤 유닛이 나올지는 운입니다.\n" +
            "· 등급: 커먼(흰색), 언커먼(초록), 레어(파랑), 에픽(보라), 유니크(노랑), 레전더리(빨강). 높을수록 드물고 강합니다.\n" +
            "· 뽑기: 금 " + UnitCards.DrawGoldBase + "부터 뽑을 때마다 +" + UnitCards.DrawGoldStep + ".\n" +
            "· 리롤: 나무 " + UnitCards.RerollBase[0] + ", 돌 " + UnitCards.RerollBase[1] + ", 철 " + UnitCards.RerollBase[2] + ", 석유 " + UnitCards.RerollBase[3] +
            "부터 리롤할 때마다 2배. 카드를 고르면 다음 뽑기의 리롤은 처음 값으로 돌아갑니다.\n" +
            "· 카드 창이 열려 있어도 게임은 멈추지 않습니다. 나중에를 누르면 카드는 그대로 남고, 본부의 카드 선택 버튼으로 다시 열 수 있습니다.";
    }
}
