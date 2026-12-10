using System;
using System.Globalization;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Net;
using ZX;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// The multiplayer screen, opened from "Multiplayer" in the main menu (below "Survival Game"). Built from the
    /// game's own widgets, like TABModLoader's Mod Manager: a tabbed window with
    ///  - Find game: lobbies found on the LAN (Steam lobbies later), Refresh, Join, and connect by IP address and port;
    ///  - Host game: your name, port, LAN/internet or this PC only, Create lobby;
    ///  - Lobby: 4 player slots (name, colour, team, ready; the host opens/closes/kicks), the save game (host chooses),
    ///    chat, Ready / Start, Leave.
    /// All objects are created once; Refresh() updates texts and visibility from Session (Session.Changed).
    /// The window closes by itself when the game starts.
    /// </summary>
    internal static class MultiplayerMenu
    {
        private const int PageFind = 0, PageHost = 1, PageLobby = 2, PageFeedback = 4;

        private static ZXWindowTab _window;
        private static Session.Phase _lastPhase = Session.Phase.Idle;
        private static float U => DXScene.ScreenVirtualUnit;

        // Find
        private static DXListView _games;
        /// <summary>One row of the game list: a LAN lobby or a Steam lobby.</summary>
        private sealed class Entry
        {
            public LanDiscovery.Game Lan;
            public SteamNet.Found Steam;
            public string Name => Lan?.Name ?? Steam.Name;
            public bool Locked => Lan?.Locked ?? Steam.Locked;
            public bool SameBuild => Lan?.SameBuild ?? Steam.SameBuild;
            public bool Joinable => Lan?.Joinable ?? Steam.Joinable;
            public string Build => Lan?.Build ?? Steam.Build;
            public string Players => Lan != null ? Lan.Players + "/" + Lan.MaxPlayers : Steam.Players + "/" + Steam.MaxPlayers;
            public string Save => Lan?.Save ?? Steam.Save;
            public string Where => Lan != null ? "LAN " + Lan.Address : Steam.Friend ? "Steam friend" : "Steam (public)";
            public string Mode => Lan?.Mode ?? Steam.Mode;
            /// <summary>What is played: the save, or "New map: ..." (Steam), plus rules that differ from the game's own.</summary>
            public string Game
            {
                get
                {
                    string start = Lan != null ? (Lan.Start.Length > 0 ? Lan.Start : Save) : Steam.Start.Length > 0 ? Steam.Start : Save;
                    string rules = Lan?.Rules ?? Steam.Rules;
                    return rules.Length > 0 ? start + " (" + rules + ")" : start;
                }
            }
            public string Phase => Lan?.Phase ?? Steam.Phase;
            public string Status => !SameBuild ? "other version" : Phase == "InGame" || Phase == "Starting" ? "playing" : Joinable ? "open" : "full";
        }

        private static List<Entry> _found = new List<Entry>();
        private static List<LanDiscovery.Game> _lanResult;
        private static List<SteamNet.Found> _steamResult;
        private static DXTextObject _findStatus;
        private static TextField _ipField, _portField, _joinPasswordField;
        private static bool _searching;
        private static string _statusBeforeSearch = ""; // e.g. why we left the lobby, kept in front of the search result

        // Host
        private static TextField _nameField, _hostPortField, _hostPasswordField;
        private static OptionBox _scopeBox, _steamBox;
        private static ZXButtonScreen _inviteButton;
        private static bool _hostOnNetwork = true;
        private static SteamNet.LobbyKind _steamKind = SteamNet.LobbyKind.FriendsOnly;

        // Lobby
        private static DXTextObject _lobbyTitle, _lobbyStatus, _saveText, _mapDetails, _teamHeader;
        private static readonly DXTextObject[] _slotName = new DXTextObject[4], _slotReady = new DXTextObject[4];
        private static readonly OptionBox[] _slotColor = new OptionBox[4], _slotTeam = new OptionBox[4];
        private static readonly ZXButtonScreen[] _slotAction = new ZXButtonScreen[4];
        private static DXListView _saves;
        private static List<string> _saveNames = new List<string>();
        private static readonly DXTextObject[] _chatLines = new DXTextObject[4];
        private static TextField _chatField;
        private static ZXButtonSteam _readyStartButton, _leaveButton; // in the window's own button bar: always visible

        // Feedback
        private static TextField _feedbackField;
        private static OptionBox _feedbackLogsBox;
        private static DXTextObject _feedbackStatus;
        private static ZXButtonScreen _feedbackSend;
        private static bool _feedbackLogs = true;

        // ================= main menu button =================

        [HarmonyPatch(typeof(ZXSystem_StartScreen), nameof(ZXSystem_StartScreen.OnLoad))]
        private static class MainMenuPatch
        {
            private static readonly AccessTools.FieldRef<ZXSystem_StartScreen, DXGridLayout> Menu =
                AccessTools.FieldRefAccess<ZXSystem_StartScreen, DXGridLayout>("_OMainGameMenu");

            [HarmonyPostfix]
            private static void Postfix(ZXSystem_StartScreen __instance)
            {
                try
                {
                    var button = new ZXButtonLink("They Hunger");
                    if (__instance._ButtonContinue != null) button.TextRenderer = __instance._ButtonContinue.TextRenderer; // same size as the other entries
                    button.Activated += _ => Show();
                    // The normal main menu is a list per category (Main: New Game, Continue, -, Options, Mods, More, -, Exit);
                    // UpdateMenu rebuilds the grid from it. Put Multiplayer right after Continue, like AoE2's main menu.
                    var categories = __instance._MenuCategories;
                    if (categories != null && categories.TryGetValue(ZXSystem_StartScreen.TMenuCategory.Main, out var main))
                    {
                        int index = main.IndexOf(__instance._ButtonContinue);
                        main.Insert(index >= 0 ? index + 1 : Math.Min(1, main.Count), button);
                        __instance.UpdateMenu(ZXSystem_StartScreen.TMenuCategory.Main);
                        return;
                    }
                    // Editor builds show one flat menu: add it at the end.
                    Menu(__instance)?.AddRow(button);
                }
                catch (Exception ex)
                {
                    Log.Error("UI: could not add the Multiplayer button to the main menu", ex);
                }
            }
        }

        // ================= window =================

        public static void Show()
        {
            if (_window != null) return;
            try
            {
                _window = new ZXWindowTab("They Hunger");
                _window.Center = DXScene.Current.RootObject.Center;
                CreateFindPage(_window.AddPage("Find game").Panel);
                CreateHostPage(_window.AddPage("Host game").Panel);
                CreateLobbyPage(_window.AddPage("Lobby").Panel);
                OptionsPage.Build(_window.AddPage("Options").Panel); // the same rows as Options > Multiplayer (user, 2026-12-02)
                CreateFeedbackPage(_window.AddPage("Feedback").Panel); // user, 2026-12-09
                _window.AddButton(ZXWindow.TButtonPosition.Left, "Close", null, DXKeys.Escape, -120).Activated += _ => Close(leave: true);
                // Lobby: Ready / Start and Leave in the window's button bar, so they never scroll away (user, 2026-12-02).
                _leaveButton = _window.AddButton(ZXWindow.TButtonPosition.Center, "Leave", null, DXKeys.None, 0);
                _leaveButton.Activated += _ => Session.Leave("left the lobby");
                _readyStartButton = _window.AddButton(ZXWindow.TButtonPosition.Right, "Ready", null, DXKeys.None, 0);
                _readyStartButton.Activated += _ => ReadyOrStart();
                _lastPhase = Session.Current;
                Session.Changed += Refresh;
                _window.Show(null, ZXWindowAnimationType.Blend);
                Refresh();
                if (Session.Current == Session.Phase.Idle) Search();
                Log.Info("UI: multiplayer screen opened");
            }
            catch (Exception ex)
            {
                Log.Error("UI: could not open the multiplayer screen", ex);
                _window = null;
            }
        }

        private static void Close(bool leave)
        {
            if (_window == null) return;
            Session.Changed -= Refresh;
            TextField.ClearFocus();
            if (leave && (Session.Current == Session.Phase.Lobby || Session.Current == Session.Phase.Connecting)) Session.Leave("closed the multiplayer screen");
            ZXWindowTab w = _window;
            _window = null;
            try { w.Hide(null); } catch (Exception ex) { Log.Error("UI: closing failed", ex); }
        }

        private static void SelectPage(int page)
        {
            try { if (_window.TabControl.SelectedIndex != page) _window.TabControl.SelectedIndex = page; }
            catch (Exception ex) { Log.Error("UI: page switch failed", ex); }
        }

        // ================= building blocks =================

        private static DXTextObject Label(DXObject parent, float x, float y, float w, string text, bool title = false, ContentAlignment align = ContentAlignment.MiddleLeft)
        {
            var t = new DXTextObject
            {
                TextRenderer = (title ? TextTemplates.Interface.get_TitleSmall() : TextTemplates.Interface.get_NormalBig()).GetNewStyle(null, align),
                Text = text,
                Clip = true,
                // Labels take no clicks: an empty one lay over the middle of the Map and Size buttons, so those buttons
                // only reacted at their top and bottom edge (user, 2026-12-02).
                MouseClickInteractionEnabled = false,
            };
            t.Width = w;
            t.SetHeightAutomatically();
            t.Location = new PointF(x, y);
            parent.AddObject(t);
            return t;
        }

        private static ZXButtonScreen Button(DXObject parent, float x, float y, float w, string text, Action onClick)
        {
            var b = new ZXButtonScreen(text)
            {
                TextRenderer = TextTemplates.Interface.get_ButtonGreen(),
                Height = U * 22f,
                Width = w,
            };
            b.Update();
            b.Location = new PointF(x, y);
            parent.AddObject(b);
            b.Activated += _ =>
            {
                try { onClick(); }
                catch (Exception ex) { Log.Error("UI: button '" + text + "' failed", ex); }
            };
            return b;
        }

        private static TextField Field(DXObject parent, float x, float y, float w, string value, string placeholder)
        {
            var f = new TextField(w, U * 22f, value, placeholder);
            f.Object.Location = new PointF(x, y);
            parent.AddObject(f.Object);
            return f;
        }

        private static void SetText(ZXButtonScreen b, string text)
        {
            if (b.Text == text) return;
            b.Text = text;
            b.Update();
        }

        private static DXListView List(DXObject parent, float x, float y, float w, float h, params (string Title, float Width)[] columns)
        {
            var list = new DXListView
            {
                Size = new SizeF(w, h),
                Location = new PointF(x, y),
                Border = ZXPalette.ShaderBorderControlFine,
                ColumnsRowVisible = true,
                ColumnsRowHeight = U * 26f,
            };
            list.GridRows.DefaultRowHeight = U * 22f;
            list.GridRows.DefaultRowFitToContent = false;
            list.GridRows.DefaultColFitToContent = false;
            list.GridCols.DefaultRowHeight = U * 26f;
            list.OSelector.Image = DXImage.FromColor(ZXPalette.ColorBackgroundControlSelected);
            list.OIluminator.Image = DXImage.FromColor(ZXPalette.ColorBackgroundControlIlluminated);
            list.OSelector.BlendMode = DXObject.TBlendMode.Add;
            list.OIluminator.BlendMode = DXObject.TBlendMode.Add;
            ZXPalette.SetScrollbarStyle(list.VerticalScrollbar);
            foreach (var (title, width) in columns)
            {
                list.AddColumn(TextTemplates.Interface.get_TitleSmall().CreateObject(title, ContentAlignment.MiddleLeft));
                list.Cols.Last().Width = width;
                list.Cols.Last().Align = DXGridLayout.TAlignment.Fill;
                list.ColsInHeader.Last().Width = width;
            }
            parent.AddObject(list);
            return list;
        }

        /// <summary>A list cell in the smaller font, for two lines per row.</summary>
        private static DXTextObject SmallCell(string text, Color? color = null)
        {
            var t = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_Normal().GetNewStyle(null, ContentAlignment.MiddleLeft),
                Text = text,
                Clip = true,
            };
            if (color.HasValue) t.ColorHue = color.Value;
            t.SetHeightAutomatically();
            return t;
        }

        private static DXTextObject Cell(string text, Color? color = null)
        {
            var t = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, ContentAlignment.MiddleLeft),
                Text = text,
                Clip = true,
            };
            if (color.HasValue) t.ColorHue = color.Value;
            t.SetHeightAutomatically();
            return t;
        }

        internal static string PlayerName()
        {
            if (_nameField != null && _nameField.Value.Trim().Length > 0) return _nameField.Value.Trim();
            try { return Steamworks.SteamFriends.GetPersonaName(); }
            catch { return Environment.UserName; }
        }

        private static int ParsePort(TextField f) =>
            int.TryParse(f.Value.Trim(), out int p) && p > 0 && p < 65536 ? p : Session.DefaultPort;

        // ================= Find game =================

        private static void CreateFindPage(DXScrollablePanel panel)
        {
            try
            {
                string kind = Config.Load(ModEntry.DataPath).SteamLobby;
                _steamKind = kind == "public" ? SteamNet.LobbyKind.Public : kind == "off" ? SteamNet.LobbyKind.Off : SteamNet.LobbyKind.FriendsOnly;
            }
            catch { }
            DXObject c = panel.Content;
            float w = panel.ContentWidth, y = U * 5f;
            Label(c, 0, y, w, "Open games", title: true);
            Label(c, 0, y + U * 4f, w, "Your mod: " + BuildInfo.Display(), align: ContentAlignment.MiddleRight).ColorHue = Color.LightGray;
            y += U * 30f;
            float listH = panel.Height - U * 175f;
            _games = List(c, 0, y, w, listH, ("Host", 19f), ("Slots", 10f), ("Mode", 12f), ("Game", 33f), ("Status", 11f), ("Where", 15f));
            _games.RowActivated += _ => JoinSelected();
            y += listH + U * 8f;
            Button(c, 0, y, U * 120f, "Refresh", Search);
            Button(c, U * 130f, y, U * 120f, "Join", JoinSelected);
            _findStatus = Label(c, U * 260f, y, w - U * 260f, "");
            y += U * 40f;
            Label(c, 0, y, w, "Connect directly (IP address and port)", title: true);
            y += U * 30f;
            _ipField = Field(c, 0, y, U * 220f, "", "IP address, e.g. 192.168.1.20");
            _ipField.Allowed = ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == ':';
            _portField = Field(c, U * 230f, y, U * 80f, Session.DefaultPort.ToString(), "port");
            _portField.Allowed = char.IsDigit;
            _portField.MaxLength = 5;
            _ipField.Submitted += _ => ConnectDirect();
            _portField.Submitted += _ => ConnectDirect();
            Button(c, U * 320f, y, U * 120f, "Connect", ConnectDirect);
            y += U * 30f;
            Label(c, 0, y + U * 2f, U * 220f, "Password (if the game has one)");
            _joinPasswordField = Field(c, U * 230f, y, U * 210f, "", "password");
            _joinPasswordField.MaxLength = 32;
            _joinPasswordField.Masked = true;
            _joinPasswordField.Submitted += _ => ConnectDirect();
        }

        // ================= Feedback =================

        /// <summary>
        /// Feedback to the developer (user, 2026-12-09): a line of text and, by default, the logs, sent to Discord (Net/Feedback).
        /// </summary>
        private static void CreateFeedbackPage(DXScrollablePanel panel)
        {
            DXObject c = panel.Content;
            float w = panel.ContentWidth, y = U * 5f;
            Label(c, 0, y, w, "Send feedback", title: true);
            y += U * 30f;
            Label(c, 0, y, w, "Found a bug, or have an idea? Tell the developer. Your message goes to the mod's Discord.");
            y += U * 26f;
            Label(c, 0, y, w, "Describe what happened and what you expected (at most " + Feedback.MaxTextChars + " characters).");
            y += U * 30f;
            _feedbackField = Field(c, 0, y, w, "", "Type your feedback here, then click Send");
            _feedbackField.MaxLength = Feedback.MaxTextChars;
            _feedbackField.ShowLastChars = Math.Max(20, (int)(w / (U * 8f)) - 6);
            _feedbackField.Submitted += _ => SendFeedback();
            y += U * 36f;
            _feedbackLogsBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "Attach logs", i => { _feedbackLogs = i == 0; RefreshFeedback(); }, descriptionHeight: U * 40f);
            y += U * 70f;
            _feedbackSend = Button(c, 0, y, U * 120f, "Send", SendFeedback);
            _feedbackStatus = Label(c, U * 130f, y, w - U * 130f, "");
            RefreshFeedback();
        }

        private static void SendFeedback()
        {
            if (_feedbackField == null) return;
            Feedback.Send(_feedbackField.Value, PlayerName(), _feedbackLogs);
            RefreshFeedback();
        }

        /// <summary>Main thread: the status of a send on its background thread (from the test poll, every 300 ms).</summary>
        private static void RefreshFeedback()
        {
            if (_window == null || _feedbackStatus == null) return;
            try
            {
                _feedbackLogsBox.Set(new[] { "Yes (recommended)", "No" }, _feedbackLogs ? 0 : 1, true, true,
                    _feedbackLogs ? "Attached: your mod log, the game's log (ZXLog.txt) and your last game zip. They show your Steam name and those of your fellow players."
                                  : "Only your message and your player name are sent.");
                if (Feedback.TakeSentOk()) _feedbackField.SetValue("");
                string status = Feedback.Status;
                if (_feedbackStatus.Text != status) _feedbackStatus.Text = status;
                SetText(_feedbackSend, Feedback.Busy ? "Sending..." : "Send");
            }
            catch (Exception ex) { Log.Error("UI: feedback page refresh failed", ex); }
        }

        /// <summary>LAN and Steam searches run at the same time; the list fills when both answered.</summary>
        private static void Search()
        {
            if (_searching) return;
            _searching = true;
            _lanResult = null;
            _steamResult = SteamNet.Ready ? null : new List<SteamNet.Found>();
            _findStatus.Text = SteamNet.Ready ? "Searching the network and Steam..." : "Searching the network...";
            LanDiscovery.SearchAsync(games => { _lanResult = games; FillGames(); });
            if (SteamNet.Ready) SteamNet.Search(lobbies => { _steamResult = lobbies; FillGames(); });
        }

        private static void FillGames()
        {
            if (_lanResult == null || _steamResult == null) return;
            _searching = false;
            // Joinable games first (same version, open), then those being played, then other versions; friends before strangers.
            // One row per game: a game answers on every network card (and on 127.0.0.1 on the same PC), and a hosted Steam
            // lobby is the same game again. Keep the first LAN answer per host and port; drop a LAN row whose Steam lobby
            // (same host name and version) is in the list (Steam shows more and joins without an address).
            var lan = _lanResult.GroupBy(g => g.Name + "|" + g.TcpPort + "|" + g.Build).Select(g => g.First())
                .Where(g => !_steamResult.Any(s => s.Name == g.Name && s.Build == g.Build)).ToList();
            _found = _steamResult.Select(s => new Entry { Steam = s }).Concat(lan.Select(g => new Entry { Lan = g }))
                .OrderBy(e => e.Joinable ? 0 : e.SameBuild ? 1 : 2).ThenBy(e => e.Steam != null && !e.Steam.Friend ? 1 : 0).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _lastSearch.Restart();
            if (_window == null) return;
            _games.DeleteAllRows();
            foreach (Entry e in _found)
            {
                Color color = e.Joinable ? Color.White : Color.Gray;
                Color status = e.Status == "open" ? Color.LightGreen : e.Status == "other version" ? Color.Salmon : Color.Khaki;
                _games.AddRow(Cell(e.Name + (e.Locked ? " [password]" : ""), color), Cell(e.Players, color), Cell(e.Mode, color), Cell(e.Game, color),
                    Cell(e.Status, status), Cell(e.Where, color));
            }
            _games.Update();
            // Keep the player's choice when the list refreshes itself.
            int keep = _selectedKey == null ? -1 : _found.FindIndex(e => Key(e) == _selectedKey);
            if (keep >= 0) _games.SelectedIndex = keep; else if (_found.Count > 0) _games.SelectedIndex = 0;
            int open = _found.Count(e => e.Joinable), publicSteam = _found.Count(e => e.Steam != null && !e.Steam.Friend), friends = _found.Count(e => e.Steam != null && e.Steam.Friend), onLan = _found.Count(e => e.Lan != null);
            _findStatus.Text = _statusBeforeSearch + (_found.Count == 0 ? "No games found yet. Host one (Steam lobby: Public, so anyone can find it), or connect by IP address."
                : open + " open - Steam " + publicSteam + ", friends " + friends + ", network " + onLan + " (refreshes itself)");
            _statusBeforeSearch = "";
        }

        private const int AutoRefreshSec = 15;
        private static readonly System.Diagnostics.Stopwatch _lastSearch = new System.Diagnostics.Stopwatch();
        private static string _selectedKey;
        private static string Key(Entry e) => e.Steam != null ? "steam:" + e.Steam.Lobby.m_SteamID : "lan:" + e.Lan.Address + ":" + e.Lan.TcpPort;

        /// <summary>The Find page refreshes itself while it is open (main thread, every frame through the test poll).</summary>
        private static void AutoRefresh()
        {
            if (_window == null || _searching || Session.Current != Session.Phase.Idle) return;
            try { if (_window.TabControl.SelectedIndex != PageFind) return; } catch { return; }
            int sel = _games?.SelectedIndex ?? -1;
            if (sel >= 0 && sel < _found.Count) _selectedKey = Key(_found[sel]);
            if (_lastSearch.IsRunning && _lastSearch.Elapsed.TotalSeconds < AutoRefreshSec) return;
            _lastSearch.Restart();
            Search();
        }

        private static void JoinSelected()
        {
            int i = _games.SelectedIndex;
            if (i < 0 || i >= _found.Count) { _findStatus.Text = "Select a game first."; return; }
            Entry e = _found[i];
            if (!e.SameBuild) { _findStatus.Text = "That game runs another build of They Hunger (" + e.Build + ")."; return; }
            if (!e.Joinable) { _findStatus.Text = "That game is full or has started."; return; }
            if (e.Locked && _joinPasswordField.Value.Length == 0) { _findStatus.Text = "That game has a password: type it in the Password field first."; return; }
            if (e.Steam != null) SteamNet.JoinLobby(e.Steam.Lobby, PlayerName(), _joinPasswordField.Value);
            else Session.Join(PlayerName(), e.Lan.Address, e.Lan.TcpPort, _joinPasswordField.Value);
        }

        private static void ConnectDirect()
        {
            string address = _ipField.Value.Trim();
            int port = ParsePort(_portField);
            int colon = address.LastIndexOf(':');
            if (colon > 0 && int.TryParse(address.Substring(colon + 1), out int p)) { port = p; address = address.Substring(0, colon); }
            if (address.Length == 0) { _findStatus.Text = "Type an IP address first."; return; }
            TextField.ClearFocus();
            Session.Join(PlayerName(), address, port, _joinPasswordField.Value);
        }

        // ================= Host game =================

        private static int _resourceChoice;   // index in ResourceBoost.Choices (x1 by default)

        private static void CreateHostPage(DXScrollablePanel panel)
        {
            DXObject c = panel.Content;
            float w = panel.ContentWidth, y = U * 5f;
            Label(c, 0, y, w, "Host a game", title: true);
            Label(c, 0, y + U * 4f, w, "Your mod: " + BuildInfo.Display(), align: ContentAlignment.MiddleRight).ColorHue = Color.LightGray;
            y += U * 35f;
            Label(c, 0, y + U * 2f, U * 150f, "Your name");
            _nameField = Field(c, U * 160f, y, U * 250f, PlayerName(), "name");
            _nameField.MaxLength = 24;
            y += U * 32f;
            Label(c, 0, y + U * 2f, U * 150f, "Port (TCP)");
            _hostPortField = Field(c, U * 160f, y, U * 80f, Session.DefaultPort.ToString(), "port");
            _hostPortField.Allowed = char.IsDigit;
            _hostPortField.MaxLength = 5;
            y += U * 32f;
            _scopeBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "Who can join", i => { _hostOnNetwork = i == 0; Refresh(); });
            y += U * 32f;
            Label(c, 0, y + U * 2f, U * 150f, "Password");
            _hostPasswordField = Field(c, U * 160f, y, U * 250f, "", "optional: leave empty for an open game");
            _hostPasswordField.MaxLength = 32;
            _hostPasswordField.Masked = true;
            y += U * 32f;
            _steamBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "Steam lobby", i =>
            {
                _steamKind = i == 0 ? SteamNet.LobbyKind.FriendsOnly : i == 1 ? SteamNet.LobbyKind.Public : SteamNet.LobbyKind.Off;
                // Remembered for the next time (user, 2026-12-04: a lobby browser where strangers find each other's games).
                try { Config.SetValue(ModEntry.DataPath, "SteamLobby", _steamKind == SteamNet.LobbyKind.Public ? "public" : _steamKind == SteamNet.LobbyKind.Off ? "off" : "friends"); } catch { }
                Refresh();
            });
            y += U * 32f;
            Label(c, 0, y + U * 2f, w, "Map, mode, resources and debug logs are set in the lobby. Load game: continue one of your recent games.").ColorHue = Color.LightGray;
            y += U * 40f;
            Label(c, 0, y, w,
                "LAN / internet: players on your network find the game under Find game. Over the internet they connect to your\n" +
                "public IP address; forward the TCP port on your router. Windows may ask once to allow the game through the firewall.\n" +
                "This PC only: for testing with several game windows on one computer.");
            y += U * 75f;
            Button(c, 0, y, U * 160f, "Create lobby", () =>
            {
                TextField.ClearFocus();
                PushGameOptions(force: true);
                if (Session.Host(PlayerName(), ParsePort(_hostPortField), _hostOnNetwork, _hostPasswordField.Value))
                {
                    SteamNet.HostLobby(SteamNet.Ready ? _steamKind : SteamNet.LobbyKind.Off);
                    Session.SetFixedMap(); // a game starts on They Hunger's map; a save is one click away
                }
            });
            // A saved game straight away: the lobby opens on "Continue a save" with the list of recent games (user, 2026-12-03).
            Button(c, U * 170f, y, U * 160f, "Load game", () =>
            {
                TextField.ClearFocus();
                PushGameOptions(force: true);
                if (Session.Host(PlayerName(), ParsePort(_hostPortField), _hostOnNetwork, _hostPasswordField.Value))
                {
                    SteamNet.HostLobby(SteamNet.Ready ? _steamKind : SteamNet.LobbyKind.Off);
                    string save = DefaultSave();
                    if (save != null) Session.SetSave(save); else Session.SetFixedMap();
                }
            });
        }

        // ================= Lobby =================

        private static void CreateLobbyPage(DXScrollablePanel panel)
        {
            DXObject c = panel.Content;
            float w = panel.ContentWidth, y = U * 5f;
            _lobbyTitle = Label(c, 0, y, w, "Not in a lobby", title: true);
            y += U * 30f;
            // Players: # | player | colour | settlement | ready | host action (fractions of the page width).
            float cNum = 0, cName = w * 0.04f, cColor = w * 0.36f, cTeam = w * 0.53f, cReady = w * 0.69f, cAction = w * 0.81f;
            Label(c, cNum, y, w * 0.04f, "#");
            Label(c, cName, y, w * 0.31f, "Player");
            Label(c, cColor, y, w * 0.15f, "Colour");
            _teamHeader = Label(c, cTeam, y, w * 0.15f, "Settlement");
            Label(c, cReady, y, w * 0.11f, "Ready");
            y += U * 22f;
            for (int i = 0; i < 4; i++)
            {
                int slot = i + 1;
                Label(c, cNum, y + U * 2f, w * 0.04f, slot.ToString());
                _slotName[i] = Label(c, cName, y + U * 2f, w * 0.31f, "");
                _slotColor[i] = new OptionBox(c, cColor, y, w * 0.15f, 0, U * 22f, "", pick => PickColor(slot, pick));
                _slotTeam[i] = new OptionBox(c, cTeam, y, w * 0.14f, 0, U * 22f, "", pick => PickTeam(slot, pick));
                _slotReady[i] = Label(c, cReady, y + U * 2f, w * 0.11f, "");
                _slotAction[i] = Button(c, cAction, y, w * 0.19f, "", () => SlotAction(slot));
                y += U * 24f;
            }
            y += U * 6f;
            // Game settings (user, 2026-12-02: more information than fitted; drop-downs; descriptions not cut off): two
            // columns of drop-downs, each with a line under it about the current choice. Right: map preview and chat. The
            // page scrolls when a small screen needs it.
            float rightW = w * 0.29f, optW = w - rightW - U * 10f, gap = U * 12f, colW = (optW - gap) / 2f;
            float rowH = U * 22f, descH = U * 25f, step = rowH + descH + U * 4f, labelW = colW * 0.34f, y0 = y;
            float x1 = 0, x2 = colW + gap;
            OptionBox Option(float x, int row, string label, Action<int> pick) => new OptionBox(c, x, y0 + row * step, colW, labelW, rowH, label, pick, descH, smallLabel: true);
            _optMode = Option(x1, 0, "Mode", i => { if (Session.IsHost) Session.SetGameMode((Session.GameMode)i); });
            _optStart = Option(x1, 1, "Start", PickStart);
            _optResources = Option(x1, 2, "Resources", i => { _resourceChoice = i; PushGameOptions(); });
            _optVeterancy = Option(x1, 3, "Veterancy", i => Session.SetExpertVeterancy(i == 1));
            _optMap = Option(x2, 0, "Map", i => ChangeMap(m => m.Theme = NewMapGame.Themes()[i]));
            _optSize = Option(x2, 1, "Size", i => ChangeMap(m => m.Size = i));
            _optDays = Option(x2, 2, "Days", i => ChangeMap(m => m.Duration = i));
            _optInfected = Option(x2, 3, "Infected", i => ChangeMap(m => m.Infected = i));
            // A save instead of a new map: the host's list takes the place of the four map settings; clients read its name.
            _saveText = Label(c, x2, y0 + U * 2f, colW, "");
            _mapDetails = Label(c, x2, y0 + U * 26f, colW, "");
            _saves = List(c, x2, y0, colW, 4 * step - U * 8f, ("Recent games", 100f));
            _saves.GridRows.DefaultRowHeight = U * 54f; // three lines per game
            _saves.SelectedItemChanged += _ =>
            {
                int i = _saves.SelectedIndex;
                if (Session.IsHost && i >= 0 && i < _saveNames.Count && _saveNames[i] != Session.SaveName) Session.SetSave(_saveNames[i]);
            };
            // Right: the map preview on top, the chat below it.
            float rx = w - rightW, previewH = U * 96f;
            MapPreview.Create(c, new RectangleF(rx, y0, rightW, previewH), new RectangleF(rx, y0, rightW, previewH));
            float chatTop = y0 + previewH + U * 6f;
            for (int i = 0; i < _chatLines.Length; i++) _chatLines[i] = Label(c, rx, chatTop + i * U * 19f, rightW, "");
            _chatField = Field(c, rx, chatTop + _chatLines.Length * U * 19f + U * 4f, rightW, "", "message, Enter sends");
            _chatField.MaxLength = 120;
            _chatField.Submitted += f => { Session.Chat(f.Value); f.SetValue(""); };
            // Bottom row: Ready/Start | Leave | Invite Steam friends | status; at the page bottom, or under the settings.
            float bottom = Math.Max(panel.Height - U * 28f, y0 + 5 * step);
            _inviteButton = Button(c, 0, bottom, w * 0.25f, "Invite Steam friends", SteamNet.Invite);
            _lobbyStatus = Label(c, w * 0.27f, bottom + U * 2f, w * 0.73f, "");
        }

        private static OptionBox _optMode, _optStart, _optResources, _optVeterancy, _optMap, _optSize, _optDays, _optInfected;
        private const int PageOptions = 3;

        /// <summary>
        /// Host: the resource multiplier and debug logs (lobby) and the simulation choices of Options > Multiplayer (far zombies,
        /// physics every 2nd tick) to the session, and from there to everyone.
        /// </summary>
        internal static void PushGameOptions(bool force = false)
        {
            if (!force && !Session.IsHost) return;
            Config c = Config.Load(ModEntry.DataPath);
            Session.SetGameOptions(Settlements.ResourceBoost.Choices[_resourceChoice], c.DebugLogs, c.PerfFarZombies);
            Refresh();
        }

        private static void PickStart(int i)
        {
            if (!Session.IsHost || (i == 0) == (Session.Mode != "save")) return;
            ToggleNewMapOrSave();
        }

        private static void PickColor(int slot, int color)
        {
            if (slot != Session.LocalPlayer) return;
            Session.Slot s = Session.Slots[slot - 1];
            if (Session.Slots.Any(o => o != s && o.Taken && o.Color == color)) { _lobbyStatus.Text = Session.ColorNames[color] + " is taken."; Refresh(); return; }
            Session.SetColorTeam(color, s.Team);
        }

        private static void PickTeam(int slot, int index)
        {
            if (slot != Session.LocalPlayer) return;
            Session.SetColorTeam(Session.Slots[slot - 1].Color, index + 1);
        }

        /// <summary>Settlement numbers 1..players in the lobby (at least 2), or the save's settlements.</summary>
        private static int SettlementChoices() =>
            Math.Max(Math.Max(2, Session.Slots.Count(o => o.Taken)), Session.Mode == "save" && Session.SaveInfo != null ? Session.SaveInfo.Count : 0);

        /// <summary>Host: start on a new map, or continue a multiplayer save (the newest one; the list picks another).</summary>
        private static void ToggleNewMapOrSave()
        {
            if (!Session.IsHost) return;
            if (Session.Mode == "save") { Session.SetFixedMap(); return; }
            string save = DefaultSave();
            if (save == null) { _lobbyStatus.Text = "No multiplayer saves yet."; return; }
            Session.SetSave(save);
        }

        private static void CycleMode()
        {
            if (!Session.IsHost) return;
            Session.SetGameMode((Session.GameMode)(((int)Session.Kind + 1) % Session.GameModeNames.Length));
        }

        /// <summary>Host: change one of the new-map settings (and switch to a new map).</summary>
        private static void ChangeMap(Action<NewMapGame.Settings> change)
        {
            if (!Session.IsHost) return;
            NewMapGame.Settings m = NewMapGame.Settings.Parse(Session.MapSettings.Serialize(false));
            change(m);
            Session.SetNewMap(m);
        }

        /// <summary>The newest normal save (not the game's automatic _Crash/_Backup copies).</summary>
        private static string DefaultSave() =>
            SaveGames().FirstOrDefault(n => !n.EndsWith("_Crash") && !n.EndsWith("_Backup") && !n.EndsWith("~")) ?? SaveGames().FirstOrDefault();

        private static IEnumerable<string> SaveGames()
        {
            try
            {
                return new DirectoryInfo(Session.MultiplayerFolder()).GetFiles("*.zxsav")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Select(f => Path.GetFileNameWithoutExtension(f.Name))
                    .Where(n => !n.EndsWith("_Crash") && !n.EndsWith("_Backup") && !n.EndsWith("~")) // the game's automatic copies
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Error("UI: could not list save games", ex);
                return new List<string>();
            }
        }

        private static void FillSaves()
        {
            List<string> names = SaveGames().ToList();
            if (names.SequenceEqual(_saveNames)) return;
            _saveNames = names;
            _saves.DeleteAllRows();
            string folder = Session.MultiplayerFolder();
            foreach (string n in names)
            {
                // Per game: who played (in the colour of the first player), the colony day and when it was last saved.
                Net.SavedGameInfo.Info info = Net.SavedGameInfo.Read(folder, n);
                Color? who = info.Players.Count > 0 ? SlotColor(info.Players[0].Color) : (Color?)null;
                string played = info.Saved == default ? "" : info.Saved.Date == DateTime.Today ? "today " + info.Saved.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : info.Saved.Date == DateTime.Today.AddDays(-1) ? "yesterday " + info.Saved.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : info.Saved.ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
                // Three short lines (the column is narrow): the save, who played, then day, last played and mode.
                string third = string.Join(" - ", new[] { info.Day > 0 ? "day " + info.Day.ToString(CultureInfo.InvariantCulture) : "", played, info.Mode }.Where(s => s.Length > 0));
                _saves.AddRow(SmallCell(n + "\n" + (info.Players.Count > 0 ? info.PlayersText : "players unknown") + "\n" + third, who));
            }
            _saves.Update();
        }

        private static void CycleColor(int slot)
        {
            if (slot != Session.LocalPlayer) return;
            Session.Slot s = Session.Slots[slot - 1];
            for (int step = 1; step <= Session.ColorNames.Length; step++)
            {
                int color = (s.Color + step) % Session.ColorNames.Length;
                if (!Session.Slots.Any(o => o != s && o.Taken && o.Color == color)) { Session.SetColorTeam(color, s.Team); return; }
            }
        }

        private static void CycleTeam(int slot)
        {
            if (slot != Session.LocalPlayer) return;
            Session.Slot s = Session.Slots[slot - 1];
            // Settlement numbers 1..players in the lobby (at least 2), so two players don't see "No. 3".
            int n = Math.Max(Math.Max(2, Session.Slots.Count(o => o.Taken)), Session.Mode == "save" && Session.SaveInfo != null ? Session.SaveInfo.Count : 0);
            Session.SetColorTeam(s.Color, s.Team >= n ? 1 : s.Team + 1);
        }

        private static void SlotAction(int slot)
        {
            if (!Session.IsHost || slot == 1) return;
            Session.Slot s = Session.Slots[slot - 1];
            if (s.Taken) Session.Kick(slot);
            else Session.SetSlotOpen(slot, !s.Open);
        }

        private static void ReadyOrStart()
        {
            if (Session.IsHost) Session.StartWithCountdown();
            else if (Session.Current == Session.Phase.Lobby && Session.LocalPlayer >= 1) Session.SetReady(!Session.Slots[Session.LocalPlayer - 1].Ready);
        }

        // Blue, Green, Yellow, Purple (Session.ColorNames); never red, that is the zombies.
        internal static Color SlotColor(int color) => SlotColors[Math.Max(0, color) % SlotColors.Length];

        private static readonly Color[] SlotColors ={ Color.FromArgb(90, 150, 255), Color.FromArgb(110, 220, 110), Color.FromArgb(240, 220, 80), Color.FromArgb(190, 120, 255) };

        // ================= test hook =================

        private static readonly System.Diagnostics.Stopwatch TestPoll = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>
        /// Test hook: uicmd[.iN].trigger in the mod folder holds one command per line, run as if the player clicked:
        /// show | close | page N | refresh | feedbacktext text | feedbacklogs on/off | feedbacksend | host [name] | hostlocal [name] | join address[:port] | ready | start | chat text.
        /// </summary>
        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class TestPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (TestPoll.ElapsedMilliseconds < 300) return;
                TestPoll.Restart();
                try
                {
                    AutoRefresh();
                    RefreshFeedback();
                    string path = Path.Combine(ModEntry.DataPath, "uicmd" + Instance.FileSuffix + ".trigger");
                    if (!File.Exists(path)) return;
                    string[] lines = File.ReadAllLines(path);
                    File.Delete(path);
                    foreach (string raw in lines) RunTestCommand(raw.Trim());
                }
                catch (Exception ex)
                {
                    Log.Error("UI: test command failed", ex);
                }
            }
        }

        private static void RunTestCommand(string line)
        {
            if (line.Length == 0) return;
            Log.Info("UI: test command '" + line + "'");
            string[] p = line.Split(new[] { ' ' }, 2);
            string arg = p.Length > 1 ? p[1].Trim() : "";
            switch (p[0].ToLowerInvariant())
            {
                case "show": Show(); break;
                case "close": Close(leave: true); break;
                case "page": if (_window != null) SelectPage(int.Parse(arg)); break;
                case "refresh": Search(); break;
                case "host":
                case "hostlocal":
                    if (arg.Length > 0) _nameField?.SetValue(arg);
                    if (Session.Host(PlayerName(), Session.DefaultPort, p[0] == "host", _hostPasswordField?.Value ?? ""))
                    {
                        SteamNet.HostLobby(SteamNet.Ready ? _steamKind : SteamNet.LobbyKind.Off);
                        Session.SetFixedMap(); // same default as the Create lobby button
                    }
                    break;
                case "loadgame": // the Load game button, on this PC only
                    if (Session.Host(PlayerName(), Session.DefaultPort, false, _hostPasswordField?.Value ?? ""))
                    {
                        string save = DefaultSave();
                        if (save != null) Session.SetSave(save); else Session.SetFixedMap();
                    }
                    break;
                case "join":
                    _ipField?.SetValue(arg);
                    ConnectDirect();
                    break;
                case "ready": ReadyOrStart(); break;
                case "start": Session.StartWithCountdown(); break;
                case "chat": Session.Chat(arg); break;
                case "slot": SlotAction(int.Parse(arg)); break;
                case "color": CycleColor(Session.LocalPlayer); break;
                case "team": CycleTeam(Session.LocalPlayer); break;
                case "mode": CycleMode(); break;
                case "leave": Session.Leave("left the lobby"); break;
                case "save": Session.SetSave(arg); break;
                case "newmap": Session.SetNewMap(NewMapGame.Settings.Parse(arg)); break; // newmap theme,duration,infected
                case "map": Session.SetFixedMap(); break; // They Hunger's map
                case "maptheme": ChangeMap(m => { List<ZXMapThemeType> t = NewMapGame.Themes(); m.Theme = t[(t.IndexOf(m.Theme) + 1) % t.Count]; }); break;
                case "hostpw": _hostPasswordField?.SetValue(arg); break;
                case "steam": _steamKind = arg == "off" ? SteamNet.LobbyKind.Off : arg == "public" ? SteamNet.LobbyKind.Public : SteamNet.LobbyKind.FriendsOnly; Refresh(); break;
                case "invite": SteamNet.Invite(); break;
                case "options": OptionsPage.ShowForTest(); break; // the game's Options window on its Multiplayer tab
                case "telescope": TelescopeWarning.Ask(() => Log.Info("UI: telescope warning answered yes")); break;
                case "demolish": DemolishConfirm.Ask(4, () => Log.Info("UI: demolish question answered yes"), () => Log.Info("UI: demolish question answered no")); break;
                case "exitdesktop": Log.Info("UI: test exit to desktop (as the main menu button)"); DXGame.Current.Dispose(); break;
                case "pw": _joinPasswordField?.SetValue(arg); break;
                case "feedbacktext": if (_window != null) SelectPage(PageFeedback); _feedbackField?.SetValue(arg); break;
                case "feedbacklogs": _feedbackLogs = arg != "off"; RefreshFeedback(); break;
                case "feedbacksend": SendFeedback(); break;
                case "probe":
                case "click":
                case "tap":
                {
                    string[] xy = arg.Split(' ');
                    HoverTest.Probe(float.Parse(xy[0], CultureInfo.InvariantCulture), float.Parse(xy[1], CultureInfo.InvariantCulture), p[0] != "probe", p[0] == "tap");
                    break;
                }
            }
        }

        // ================= refresh =================

        private static readonly string[] ModeDescriptions =
        {
            "Everyone plays one shared colony: one economy, army and research.",
            "Each settlement is its own colony (own economy, army, research); all against the zombies.",
            "Each settlement is its own colony, and the settlements fight each other as well.",
        };

        /// <summary>The lobby's game settings: items, current choices, who may change them, and what each choice means.</summary>
        private static void RefreshOptions(bool inLobby, bool newMap)
        {
            bool host = inLobby && Session.IsHost;
            NewMapGame.Settings m = Session.MapSettings;
            int size = m.Size < 0 ? 1 : m.Size;
            int cells = NewMapGame.Sizes[size].Cells;
            List<ZXMapThemeType> themes = NewMapGame.Themes();
            float[] choices = Settlements.ResourceBoost.Choices;
            int resources = Math.Max(0, Array.IndexOf(choices, Session.ResourceFactor));
            string Factor(float f) => f.ToString("0.#", CultureInfo.InvariantCulture);

            bool fixedMap = Session.Mode == "map";
            _optMode.Set(Session.GameModeNames, (int)Session.Kind, host && !fixedMap, inLobby,
                fixedMap ? "They Hunger: every player defends a stronghold of their own against the zombies."
                    : ModeDescriptions[Math.Max(0, Math.Min(ModeDescriptions.Length - 1, (int)Session.Kind))]);
            // They Hunger plays one map (user, 2026-12-10); a random map stays for tests (ini AutoSessionSave=newmap, the "newmap" command).
            _optStart.Set(new[] { FixedMapGame.Title + " map", "Continue a save" }, Session.Mode == "save" ? 1 : 0, host, inLobby,
                Session.Mode == "save" ? "Continue a game from the multiplayer save folder (list on the right)."
                    : newMap ? "A new random map (test), made from the settings on the right." : FixedMapGame.Describe() + ".");
            _optResources.Set(choices.Select(f => Settlements.ResourceBoost.Label(f) + (f == 1f ? " (the game's own)" : "")).ToList(), resources, host, inLobby,
                Session.ResourceFactor == 1f ? "Income, storage and start stock as in the game."
                    : "Income, storage, food, energy, workers and start stock x" + Factor(Session.ResourceFactor) + ".");
            _optVeterancy.Set(new[] { "Normal", "Expert (5 ranks)" }, Session.ExpertVeterancy ? 1 : 0, host, inLobby,
                Session.ExpertVeterancy ? "Army units climb 5 ranks with kills, each much harder to reach, each with a big bonus. Chevrons show the rank."
                    : "Veterans as in the game: one rank.");
            bool mapRows = inLobby && newMap;
            _optMap.Set(themes.Select(NewMapGame.ThemeName).ToList(), Math.Max(0, themes.IndexOf(m.Theme)), host, mapRows, NewMapGame.ThemeDescription(m.Theme));
            _optSize.Set(NewMapGame.Sizes.Select(s => s.Label + " (" + s.Cells + ")").ToList(), size, host, mapRows,
                cells + " x " + cells + " cells" + (size == 0 ? ", the game's own size." : size == 1 ? ": room for every settlement." : ": the largest map, the heaviest for the PC."));
            _optDays.Set(NewMapGame.Durations.Select(d => d.Label).ToList(), m.Duration, host, mapRows,
                "The final swarm comes at the end of day " + NewMapGame.Durations[m.Duration].Label.Split(' ')[0] + ".");
            _optInfected.Set(NewMapGame.InfectedLevels.Select(l => l.Label).ToList(), m.Infected, host, mapRows,
                "Zombies on the map: " + (NewMapGame.InfectedLevels[m.Infected].Factor * 100f).ToString("0") + "% of the game's base number (\"high\" = 100%).");
        }

        private static void Refresh()
        {
            if (_window == null) return;
            try
            {
                Session.Phase previous = _lastPhase;
                _lastPhase = Session.Current;
                if (Session.Current >= Session.Phase.Starting && previous < Session.Phase.Starting)
                {
                    Close(leave: false); // the game is loading
                    return;
                }
                // Back from a lobby (kicked, left, or the host closed it): the Find list still showed the old lobbies.
                if (Session.Current == Session.Phase.Idle && previous == Session.Phase.Lobby)
                {
                    _statusBeforeSearch = string.IsNullOrEmpty(Session.Status) ? "" : Session.Status.TrimEnd('.') + ". ";
                    Search();
                }
                _scopeBox.Set(new[] { "LAN / internet", "This PC only" }, _hostOnNetwork ? 0 : 1, true, true);
                _steamBox.Set(SteamNet.Ready ? new[] { "Friends only", "Public (anyone can find it)", "Off" } : new[] { "Steam not available" },
                    !SteamNet.Ready ? 0 : _steamKind == SteamNet.LobbyKind.FriendsOnly ? 0 : _steamKind == SteamNet.LobbyKind.Public ? 1 : 2, SteamNet.Ready, true);
                _inviteButton.Visible = Session.Current == Session.Phase.Lobby && SteamNet.InLobby;
                if (Session.IsHost) // a chosen save sets its own multiplier; the lobby shows the session's options
                {
                    int i = Array.IndexOf(Settlements.ResourceBoost.Choices, Session.ResourceFactor);
                    if (i >= 0) _resourceChoice = i;

                }
                bool inLobby = Session.Current == Session.Phase.Lobby;
                if (Session.Current == Session.Phase.Connecting) _findStatus.Text = Session.Status;
                else if (Session.Current == Session.Phase.Idle && !string.IsNullOrEmpty(Session.Status)) _findStatus.Text = Session.Status;

                _lobbyTitle.Text = !inLobby ? "Not in a lobby: find or host a game first."
                    : Session.IsHost ? "Your lobby (port " + Session.TcpPort + (Session.HasPassword ? ", password" : "") + ", " + (BuildInfo.Release ?? "build " + BuildInfo.Id) + ")"
                    : "Lobby of " + Session.Slots[0].Name + " (you are player " + Session.LocalPlayer + ")";
                bool ownStrongholds = Session.Mode == "map"; // every player their own settlement: no choice
                _teamHeader.Visible = Session.SettlementsOn && !ownStrongholds;
                int settlements = SettlementChoices();
                for (int i = 0; i < 4; i++)
                {
                    Session.Slot s = Session.Slots[i];
                    bool me = inLobby && s.Player == Session.LocalPlayer;
                    _slotName[i].Text = !inLobby ? "" : s.Taken ? s.Name + (me ? " (you)" : "") + (s.Player == 1 ? " [host]" : "") : s.Open ? "(open)" : "(closed)";
                    _slotName[i].ColorHue = s.Taken ? SlotColors[s.Color % SlotColors.Length] : Color.Gray;
                    _slotColor[i].Set(Session.ColorNames, s.Color % Session.ColorNames.Length, me, inLobby && s.Taken);
                    // Phase C: the same number = a shared settlement.
                    _slotTeam[i].Set(Enumerable.Range(1, Math.Max(settlements, s.Team)).Select(n => "No. " + n).ToList(), Math.Max(0, s.Team - 1), me,
                        inLobby && s.Taken && Session.SettlementsOn && !ownStrongholds);
                    _slotReady[i].Text = inLobby && s.Taken ? (s.Player == 1 ? "host" : s.Ready ? "ready" : "not ready") : "";
                    _slotReady[i].ColorHue = s.Ready ? Color.LightGreen : Color.Salmon;
                    bool hostAction = inLobby && Session.IsHost && s.Player != 1;
                    _slotAction[i].Visible = hostAction;
                    if (hostAction) SetText(_slotAction[i], s.Taken ? "Kick" : s.Open ? "Close slot" : "Open slot");
                }
                bool newMap = Session.Mode == "newmap";
                bool hostControls = inLobby && Session.IsHost;
                // New map: four settings (map, size, days, infected). A save: the host's list in their place, or its name for clients.
                RefreshOptions(inLobby, newMap);
                bool isSave = Session.Mode == "save";
                _saveText.Text = inLobby && Session.Mode == "map" ? "Map: " + FixedMapGame.Title + " (512 x 512)" :inLobby && isSave && !hostControls ? "Save: " + (string.IsNullOrEmpty(Session.SaveName) ? "(none chosen)" : Session.SaveName) : "";
                _mapDetails.Text = "";
                _saves.Visible = hostControls && isSave;
                if (hostControls)
                {
                    FillSaves();
                    int sel = !isSave ? -1 : _saveNames.IndexOf(Session.SaveName);
                    if (sel >= 0 && _saves.SelectedIndex != sel) _saves.SelectedIndex = sel;
                }
                List<string> chat = Session.ChatLines;
                for (int i = 0; i < _chatLines.Length; i++)
                {
                    int index = chat.Count - _chatLines.Length + i;
                    _chatLines[i].Text = inLobby && index >= 0 ? chat[index] : "";
                }
                _chatField.Object.Visible = inLobby;
                MapPreview.Update(inLobby, Session.IsHost);
                _readyStartButton.Visible = inLobby;
                _leaveButton.Visible = inLobby;
                if (inLobby)
                {
                    if (Session.IsHost)
                    {
                        string why = Session.CannotStartReason();
                        _readyStartButton.Text = "Start game";
                        _lobbyStatus.Text = why ?? "Everyone is ready.";
                    }
                    else
                    {
                        bool ready = Session.Slots[Session.LocalPlayer - 1].Ready;
                        _readyStartButton.Text = ready ? "Not ready" : "Ready";
                        _lobbyStatus.Text = ready ? "Waiting for the host to start." : "Press Ready when you are.";
                    }
                }
                else _lobbyStatus.Text = "";
                SelectPage(inLobby ? PageLobby : _window.TabControl.SelectedIndex == PageLobby ? PageFind : _window.TabControl.SelectedIndex);
            }
            catch (Exception ex)
            {
                Log.Error("UI: refresh failed", ex);
            }
        }
    }
}
