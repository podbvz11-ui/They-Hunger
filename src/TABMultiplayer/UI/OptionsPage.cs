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
            new Row { Label = "Auto update", Key = "AutoUpdate", Current = c => c.AutoUpdate ? 0 : 1, Choices = new[] {
                ("true", "On [RECOMMENDED]", "At game start the mod installs a newer release by itself."),
                ("false", "Off", "No automatic updates: a game with friends on a newer build is refused.") } },
            new Row { Label = "Game recording", Key = "GameZips", Current = c => c.GameZips ? 0 : 1, Choices = new[] {
                ("true", "On [RECOMMENDED]", "After every game: a zip with the recording (replay) and the logs, in game-zips."),
                ("false", "Off", "No zip after a game (the replay and logs are still kept).") } },
        };

        private static readonly Row[] Simulation =
        {
            new Row { Label = "Debug logs", Key = "DebugLogs", Current = c => c.DebugLogs ? 1 : 0, Choices = new[] {
                ("false", "Off [MORE TICKS]", "No recording per tick, the lightest load. The game zip still has the replay and logs."),
                ("true", "On [FEWER TICKS]", "Every PC records every tick's state (to find a desync). Costs 15-20 ms per tick and hundreds of MB.") } },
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
            Title("This PC", 0, top);
            Title("Game (host's choice)", x2, top);
            float y1 = Column(ThisPc, 0, top + u * 32f);
            float y2 = Column(Simulation, x2, top + u * 32f);

            var hostNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "These must be the same for everyone: when you host, yours go to every player "
                       + "of the game. A joining player's own choice here does not count.",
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
                Text = "Changes apply from the next game. Map, mode and resources are chosen by the host in the lobby.",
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
                Text = "Copy game zips to",
                MouseClickInteractionEnabled = false,
            };
            zipLabel.Width = labelW;
            zipLabel.Height = u * 22f;
            zipLabel.Location = new PointF(x2, yz);
            c.AddObject(zipLabel);
            var zipField = new TextField(colW - labelW, u * 22f, Config.Load(ModEntry.DataPath).GameZipFolder ?? "", "folder, e.g. W:\\ (empty: none)") { MaxLength = 120 };
            zipField.Object.Location = new PointF(x2 + labelW, yz);
            c.AddObject(zipField.Object);
            zipField.ChangedText += f => Config.SetValue(ModEntry.DataPath, "GameZipFolder", f.Value);
            var zipNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "Every game zip is kept in " + (ModEntry.IsWorkshopCopy ? "Documents\\My Games\\They Are Billions\\TheyHunger" : "Mods\\TheyHunger") + "\\game-zips and also copied here (for example a network drive).",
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
                Text = "Live logs to",
                MouseClickInteractionEnabled = false,
            };
            liveLabel.Width = labelW;
            liveLabel.Height = u * 22f;
            liveLabel.Location = new PointF(x2, yl);
            c.AddObject(liveLabel);
            var liveField = new TextField(colW - labelW, u * 22f, Config.Load(ModEntry.DataPath).LiveLogFolder ?? "", "folder, or off (empty: auto)") { MaxLength = 120 };
            liveField.Object.Location = new PointF(x2 + labelW, yl);
            c.AddObject(liveField.Object);
            liveField.ChangedText += f => Config.SetValue(ModEntry.DataPath, "LiveLogFolder", f.Value);
            var liveNote = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = "Host: the other players' logs and one merged log per game are written here while you play (local copy in client-logs). Empty: the zip folder above, else W:\\.",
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
