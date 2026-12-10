using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using ZX;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// A "Multiplayer" tab in the game's Options window (user, 2026-12-02): settings about how the game runs on this PC,
    /// not part of a lobby. Each one is written into TABMultiplayer.ini at once and applies from the next game.
    /// </summary>
    internal static class OptionsPage
    {
        private static ZXWindowTab _lastWindow;

        /// <summary>The newest tab window: the Options window right after ShowOptionsWindow made it.</summary>
        [HarmonyPatch(typeof(ZXWindowTab), MethodType.Constructor, typeof(string))]
        private static class WindowPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXWindowTab __instance) => _lastWindow = __instance;
        }

        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.ShowOptionsWindow))]
        private static class OptionsPatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                try { if (_lastWindow != null) AddPage(_lastWindow); }
                catch (Exception ex) { Log.Error("OptionsPage: could not add the Multiplayer tab", ex); }
            }
        }

        /// <summary>ui-check command "options": opens the Options window on its last tab (Multiplayer).</summary>
        internal static void ShowForTest()
        {
            ZXGame.get_Current()?.ShowOptionsWindow();
            if (_lastWindow != null) _lastWindow.TabControl.SelectedIndex = 99; // clamped to the last page
        }

        private static void AddPage(ZXWindowTab window) => Build(window.AddPage("They Hunger").Panel);

        /// <summary>One setting: an ini key, its choices (ini value, label, what it does).</summary>
        private sealed class Row
        {
            public string Label, Key;
            public (string Value, string Text, string Description)[] Choices;
            public Func<Config, int> Current;
        }

        // Labels: [MORE TICKS] or [MORE FPS] says what a choice buys; [STABLE] is the tested, as-the-game choice.
        private static readonly Row[] ThisPc =
        {
            new Row { Label = "자동 업데이트", Key = "AutoUpdate", Current = c => c.AutoUpdate ? 0 : 1, Choices = new[] {
                ("true", "켬 [권장]", "게임을 시작할 때 모드가 새 버전을 알아서 설치합니다."),
                ("false", "끔", "자동 업데이트 없음: 친구가 더 새 빌드면 함께 플레이할 수 없습니다.") } },
            new Row { Label = "게임 기록", Key = "GameZips", Current = c => c.GameZips ? 0 : 1, Choices = new[] {
                ("true", "켬 [권장]", "게임이 끝날 때마다 기록(리플레이)과 로그를 zip으로 game-zips에 남깁니다."),
                ("false", "끔", "게임 후 zip을 만들지 않습니다 (리플레이와 로그는 그대로 남습니다).") } },
        };

        private static readonly Row[] Simulation =
        {
            new Row { Label = "디버그 로그", Key = "DebugLogs", Current = c => c.DebugLogs ? 1 : 0, Choices = new[] {
                ("false", "끔 [틱 더 많이]", "틱마다 기록하지 않아 가장 가볍습니다. 게임 zip에는 리플레이와 로그가 그대로 들어갑니다."),
                ("true", "켬 [틱 더 적게]", "모든 PC가 매 틱의 상태를 기록합니다 (동기화 오류 추적용). 틱마다 15-20 ms와 수백 MB가 듭니다.") } },
        };

        /// <summary>The settings rows on a tab page: in the game's Options window and in the Multiplayer window (user, 2026-12-02).</summary>
        internal static void Build(DXScrollablePanel panel)
        {
            DXObject c = panel.Content;
            float u = DXScene.ScreenVirtualUnit, w = panel.ContentWidth;
            float colW = w * 0.48f, x2 = w * 0.52f, labelW = colW * 0.36f, rowH = u * 22f, descH = u * 30f, step = rowH + descH + u * 8f;

            void Title(string text, float x, float y)
            {
                var t = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_TitleSmall().GetNewStyle(null, ContentAlignment.MiddleLeft),
                    Text = text,
                    MouseClickInteractionEnabled = false,
                };
                t.Width = colW;
                t.SetHeightAutomatically();
                t.Location = new PointF(x, y);
                c.AddObject(t);
            }

            var boxes = new List<(OptionBox Box, Row Row)>();
            void Refresh()
            {
                Config now = Config.Load(ModEntry.DataPath);
                foreach ((OptionBox box, Row row) in boxes)
                {
                    int i = Math.Max(0, Math.Min(row.Choices.Length - 1, row.Current(now)));
                    box.Set(row.Choices.Select(ch => ch.Text).ToList(), i, true, true, row.Choices[i].Description);
                }
            }
            float Column(Row[] rows, float x, float y)
            {
                foreach (Row row in rows)
                {
                    Row r = row;
                    var box = new OptionBox(c, x, y, colW, labelW, rowH, r.Label, i =>
                    {
                        Config.SetValue(ModEntry.DataPath, r.Key, r.Choices[i].Value);
                        Refresh();
                        if (rows == Simulation && Net.Session.IsHost && Net.Session.Current == Net.Session.Phase.Lobby)
                            MultiplayerMenu.PushGameOptions(); // the open lobby gets the host's new choice at once
                    }, descH);
                    boxes.Add((box, r));
                    y += step;
                }
                return y;
            }

            float top = u * 5f;
            Title("이 PC", 0, top);
            Title("게임 (방장이 정함)", x2, top);
            float y1 = Column(ThisPc, 0, top + u * 32f);
            float y2 = Column(Simulation, x2, top + u * 32f);

            var hostNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "이 설정은 모두가 같아야 합니다: 내가 방장이면 내 설정이 게임의 모든 플레이어에게 "
                       + "적용됩니다. 참가한 플레이어의 설정은 쓰이지 않습니다.",
                MouseClickInteractionEnabled = false,
                ColorHue = Color.LightGray,
            };
            hostNote.Width = colW;
            hostNote.SetHeightAutomatically();
            hostNote.Location = new PointF(x2, y2);
            c.AddObject(hostNote);

            var note = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "바꾼 설정은 다음 게임부터 적용됩니다. 맵, 모드, 자원은 방장이 방에서 정합니다.",
                MouseClickInteractionEnabled = false,
                ColorHue = Color.LightGray,
            };
            note.Width = colW;
            note.SetHeightAutomatically();
            note.Location = new PointF(x2, y2 + hostNote.Height + u * 12f); // the left column is full
            c.AddObject(note);

            // Where game zips are also copied to (user, 2026-12-02: a network drive such as W:\). Saved as typed.
            float yz = note.Location.Y + note.Height + u * 16f;
            var zipLabel = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.MiddleLeft),
                Text = "게임 zip 복사 위치",
                MouseClickInteractionEnabled = false,
            };
            zipLabel.Width = labelW;
            zipLabel.Height = u * 22f;
            zipLabel.Location = new PointF(x2, yz);
            c.AddObject(zipLabel);
            var zipField = new TextField(colW - labelW, u * 22f, Config.Load(ModEntry.DataPath).GameZipFolder ?? "", "폴더, 예: W:\\ (비우면 안 함)") { MaxLength = 120 };
            zipField.Object.Location = new PointF(x2 + labelW, yz);
            c.AddObject(zipField.Object);
            zipField.ChangedText += f => Config.SetValue(ModEntry.DataPath, "GameZipFolder", f.Value);
            var zipNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "모든 게임 zip은 " + (ModEntry.IsWorkshopCopy ? "Documents\\My Games\\They Are Billions\\TheyHunger" : "Mods\\TheyHunger") + "\\game-zips에 보관되고, 여기에도 복사됩니다 (예: 네트워크 드라이브).",
                MouseClickInteractionEnabled = false,
                ColorHue = Color.LightGray,
            };
            zipNote.Width = colW;
            zipNote.SetHeightAutomatically();
            zipNote.Location = new PointF(x2, yz + u * 28f);
            c.AddObject(zipNote);

            // Host: where the other players' logs go live during a game (user, 2026-12-06; Net.LiveLog). Saved as typed.
            float yl = zipNote.Location.Y + zipNote.Height + u * 12f;
            var liveLabel = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.MiddleLeft),
                Text = "실시간 로그 위치",
                MouseClickInteractionEnabled = false,
            };
            liveLabel.Width = labelW;
            liveLabel.Height = u * 22f;
            liveLabel.Location = new PointF(x2, yl);
            c.AddObject(liveLabel);
            var liveField = new TextField(colW - labelW, u * 22f, Config.Load(ModEntry.DataPath).LiveLogFolder ?? "", "폴더, 또는 off (비우면 자동)") { MaxLength = 120 };
            liveField.Object.Location = new PointF(x2 + labelW, yl);
            c.AddObject(liveField.Object);
            liveField.ChangedText += f => Config.SetValue(ModEntry.DataPath, "LiveLogFolder", f.Value);
            var liveNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "방장: 플레이하는 동안 다른 플레이어들의 로그와 게임마다 합친 로그 하나를 여기에 씁니다 (내 PC 사본은 client-logs). 비우면 위의 zip 폴더, 없으면 W:\\.",
                MouseClickInteractionEnabled = false,
                ColorHue = Color.LightGray,
            };
            liveNote.Width = colW;
            liveNote.SetHeightAutomatically();
            liveNote.Location = new PointF(x2, yl + u * 28f);
            c.AddObject(liveNote);

            Refresh();
        }
    }
}
