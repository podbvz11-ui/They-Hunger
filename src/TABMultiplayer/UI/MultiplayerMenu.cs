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
            public string Where => Lan != null ? "LAN " + Lan.Address : Steam.Friend ? "스팀 친구" : "스팀 (공개)";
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
            /// <summary>Status for the screen (Status stays the English key the colour logic compares).</summary>
            public string StatusText => Status == "other version" ? "다른 버전" : Status == "playing" ? "게임 중" : Status == "open" ? "참가 가능" : Status == "full" ? "가득 참" : Status;
        }

        /// <summary>Korean names of Session.GameModeNames (those stay English: lobby data, LAN answer, .zxmp files).</summary>
        /// <summary>
        /// The Game column for the screen: the host's lobby text (Session.StartDescription + SteamNet.RulesText) comes over the
        /// network as it is; its English fixed parts are shown in Korean here.
        /// </summary>
        private static string GameText(string game) =>
            (game ?? "").Replace(FixedMapGame.Title + " map", FixedMapGame.Title + " 맵").Replace("New map: ", "새 맵: ")
                .Replace("Expert veterancy", "전문가 베테랑").Replace("resources x", "자원 x");

        internal static string ModeText(string mode) =>
            mode == "One settlement" ? "단일 정착지" : mode == "Co-op" ? "협동" : mode == "Versus" ? "대전" : mode;

        /// <summary>Korean names of Session.ColorNames, by colour index.</summary>
        internal static string[] ColorTexts => Session.ColorDisplayNames;

        internal static string ColorText(int color) =>
            color >= 0 && color < ColorTexts.Length ? ColorTexts[color] : color >= 0 && color < Session.ColorNames.Length ? Session.ColorNames[color] : "?";

        /// <summary>The mod's build for people, in Korean ("build-..." / "dev build ..." from BuildInfo).</summary>
        internal static string BuildText(string s) =>
            s == null ? "" : s.StartsWith("build-", StringComparison.Ordinal) ? "빌드 " + s.Substring(6) : s.Replace("dev build ", "개발 빌드 ");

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
        private static readonly DXTextObject[] _slotName = new DXTextObject[Session.MaxPlayers], _slotReady = new DXTextObject[Session.MaxPlayers];
        private static readonly OptionBox[] _slotColor = new OptionBox[Session.MaxPlayers], _slotTeam = new OptionBox[Session.MaxPlayers];
        private static readonly ZXButtonScreen[] _slotAction = new ZXButtonScreen[Session.MaxPlayers];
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
                CreateFindPage(_window.AddPage("방 찾기").Panel);
                CreateHostPage(_window.AddPage("방 만들기").Panel);
                CreateLobbyPage(_window.AddPage("방").Panel);
                OptionsPage.Build(_window.AddPage("설정").Panel); // the same rows as Options > Multiplayer (user, 2026-12-02)
                CreateFeedbackPage(_window.AddPage("의견 보내기").Panel); // user, 2026-12-09
                _window.AddButton(ZXWindow.TButtonPosition.Left, "닫기", null, DXKeys.Escape, -120).Activated += _ => Close(leave: true);
                // Lobby: Ready / Start and Leave in the window's button bar, so they never scroll away (user, 2026-12-02).
                _leaveButton = _window.AddButton(ZXWindow.TButtonPosition.Center, "나가기", null, DXKeys.None, 0);
                _leaveButton.Activated += _ => Session.Leave("방에서 나감");
                _readyStartButton = _window.AddButton(ZXWindow.TButtonPosition.Right, "준비 완료", null, DXKeys.None, 0);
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
            if (leave && (Session.Current == Session.Phase.Lobby || Session.Current == Session.Phase.Connecting)) Session.Leave("멀티플레이 화면을 닫음");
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
            Label(c, 0, y, w, "열린 방", title: true);
            Label(c, 0, y + U * 4f, w, "내 모드: " + BuildText(BuildInfo.Display()), align: ContentAlignment.MiddleRight).ColorHue = Color.LightGray;
            y += U * 30f;
            float listH = panel.Height - U * 175f;
            _games = List(c, 0, y, w, listH, ("방장", 19f), ("인원", 10f), ("모드", 12f), ("게임", 33f), ("상태", 11f), ("위치", 15f));
            _games.RowActivated += _ => JoinSelected();
            y += listH + U * 8f;
            Button(c, 0, y, U * 120f, "새로고침", Search);
            Button(c, U * 130f, y, U * 120f, "참가", JoinSelected);
            _findStatus = Label(c, U * 260f, y, w - U * 260f, "");
            y += U * 40f;
            Label(c, 0, y, w, "직접 연결 (IP 주소와 포트)", title: true);
            y += U * 30f;
            _ipField = Field(c, 0, y, U * 220f, "", "IP 주소, 예: 192.168.1.20");
            _ipField.Allowed = ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == ':';
            _portField = Field(c, U * 230f, y, U * 80f, Session.DefaultPort.ToString(), "포트");
            _portField.Allowed = char.IsDigit;
            _portField.MaxLength = 5;
            _ipField.Submitted += _ => ConnectDirect();
            _portField.Submitted += _ => ConnectDirect();
            Button(c, U * 320f, y, U * 120f, "연결", ConnectDirect);
            y += U * 30f;
            Label(c, 0, y + U * 2f, U * 220f, "비밀번호 (있는 방만)");
            _joinPasswordField = Field(c, U * 230f, y, U * 210f, "", "비밀번호");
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
            Label(c, 0, y, w, "의견 보내기", title: true);
            y += U * 30f;
            Label(c, 0, y, w, "버그를 찾았거나 아이디어가 있나요? 개발자에게 알려 주세요. 메시지는 모드의 디스코드로 갑니다.");
            y += U * 26f;
            Label(c, 0, y, w, "무슨 일이 있었고 무엇을 기대했는지 적어 주세요 (최대 " + Feedback.MaxTextChars + "자).");
            y += U * 30f;
            _feedbackField = Field(c, 0, y, w, "", "여기에 의견을 입력하고 보내기를 누르세요");
            _feedbackField.MaxLength = Feedback.MaxTextChars;
            _feedbackField.ShowLastChars = Math.Max(20, (int)(w / (U * 8f)) - 6);
            _feedbackField.Submitted += _ => SendFeedback();
            y += U * 36f;
            _feedbackLogsBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "로그 첨부", i => { _feedbackLogs = i == 0; RefreshFeedback(); }, descriptionHeight: U * 40f);
            y += U * 70f;
            _feedbackSend = Button(c, 0, y, U * 120f, "보내기", SendFeedback);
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
                _feedbackLogsBox.Set(new[] { "예 (권장)", "아니요" }, _feedbackLogs ? 0 : 1, true, true,
                    _feedbackLogs ? "첨부: 모드 로그, 게임 로그(ZXLog.txt), 마지막 게임 zip. 여기에는 내 스팀 이름과 함께한 플레이어들의 이름이 들어 있습니다."
                                  : "메시지와 플레이어 이름만 보냅니다.");
                if (Feedback.TakeSentOk()) _feedbackField.SetValue("");
                string status = Feedback.Status;
                if (_feedbackStatus.Text != status) _feedbackStatus.Text = status;
                SetText(_feedbackSend, Feedback.Busy ? "보내는 중..." : "보내기");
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
            _findStatus.Text = SteamNet.Ready ? "네트워크와 스팀에서 찾는 중..." : "네트워크에서 찾는 중...";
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
                _games.AddRow(Cell(e.Name + (e.Locked ? " [비밀번호]" : ""), color), Cell(e.Players, color), Cell(ModeText(e.Mode), color), Cell(GameText(e.Game), color),
                    Cell(e.StatusText, status), Cell(e.Where, color));
            }
            _games.Update();
            // Keep the player's choice when the list refreshes itself.
            int keep = _selectedKey == null ? -1 : _found.FindIndex(e => Key(e) == _selectedKey);
            if (keep >= 0) _games.SelectedIndex = keep; else if (_found.Count > 0) _games.SelectedIndex = 0;
            int open = _found.Count(e => e.Joinable), publicSteam = _found.Count(e => e.Steam != null && !e.Steam.Friend), friends = _found.Count(e => e.Steam != null && e.Steam.Friend), onLan = _found.Count(e => e.Lan != null);
            _findStatus.Text = _statusBeforeSearch + (_found.Count == 0 ? "아직 찾은 방이 없습니다. 방을 만들거나(스팀 방: 공개로 하면 누구나 찾을 수 있음) IP 주소로 연결하세요."
                : "참가 가능 " + open + " - 스팀 " + publicSteam + ", 친구 " + friends + ", 네트워크 " + onLan + " (자동 새로고침)");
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
            if (i < 0 || i >= _found.Count) { _findStatus.Text = "먼저 방을 고르세요."; return; }
            Entry e = _found[i];
            if (!e.SameBuild) { _findStatus.Text = "그 방은 다른 버전의 They Hunger를 씁니다 (" + BuildText(e.Build) + ")."; return; }
            if (!e.Joinable) { _findStatus.Text = "그 방은 가득 찼거나 이미 시작했습니다."; return; }
            if (e.Locked && _joinPasswordField.Value.Length == 0) { _findStatus.Text = "비밀번호가 있는 방입니다: 먼저 비밀번호 칸에 입력하세요."; return; }
            if (e.Steam != null) SteamNet.JoinLobby(e.Steam.Lobby, PlayerName(), _joinPasswordField.Value);
            else Session.Join(PlayerName(), e.Lan.Address, e.Lan.TcpPort, _joinPasswordField.Value);
        }

        private static void ConnectDirect()
        {
            string address = _ipField.Value.Trim();
            int port = ParsePort(_portField);
            int colon = address.LastIndexOf(':');
            if (colon > 0 && int.TryParse(address.Substring(colon + 1), out int p)) { port = p; address = address.Substring(0, colon); }
            if (address.Length == 0) { _findStatus.Text = "먼저 IP 주소를 입력하세요."; return; }
            TextField.ClearFocus();
            Session.Join(PlayerName(), address, port, _joinPasswordField.Value);
        }

        // ================= Host game =================

        private static int _resourceChoice = Array.IndexOf(Settlements.ResourceBoost.Choices, 1f); // index in ResourceBoost.Choices (x1 by default)

        private static void CreateHostPage(DXScrollablePanel panel)
        {
            DXObject c = panel.Content;
            float w = panel.ContentWidth, y = U * 5f;
            Label(c, 0, y, w, "방 만들기", title: true);
            Label(c, 0, y + U * 4f, w, "내 모드: " + BuildText(BuildInfo.Display()), align: ContentAlignment.MiddleRight).ColorHue = Color.LightGray;
            y += U * 35f;
            Label(c, 0, y + U * 2f, U * 150f, "내 이름");
            _nameField = Field(c, U * 160f, y, U * 250f, PlayerName(), "이름");
            _nameField.MaxLength = 24;
            y += U * 32f;
            Label(c, 0, y + U * 2f, U * 150f, "포트 (TCP)");
            _hostPortField = Field(c, U * 160f, y, U * 80f, Session.DefaultPort.ToString(), "포트");
            _hostPortField.Allowed = char.IsDigit;
            _hostPortField.MaxLength = 5;
            y += U * 32f;
            _scopeBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "참가 범위", i => { _hostOnNetwork = i == 0; Refresh(); });
            y += U * 32f;
            Label(c, 0, y + U * 2f, U * 150f, "비밀번호");
            _hostPasswordField = Field(c, U * 160f, y, U * 250f, "", "선택: 비워 두면 누구나 참가");
            _hostPasswordField.MaxLength = 32;
            _hostPasswordField.Masked = true;
            y += U * 32f;
            _steamBox = new OptionBox(c, 0, y, U * 410f, U * 160f, U * 22f, "스팀 방", i =>
            {
                _steamKind = i == 0 ? SteamNet.LobbyKind.FriendsOnly : i == 1 ? SteamNet.LobbyKind.Public : SteamNet.LobbyKind.Off;
                // Remembered for the next time (user, 2026-12-04: a lobby browser where strangers find each other's games).
                try { Config.SetValue(ModEntry.DataPath, "SteamLobby", _steamKind == SteamNet.LobbyKind.Public ? "public" : _steamKind == SteamNet.LobbyKind.Off ? "off" : "friends"); } catch { }
                Refresh();
            });
            y += U * 32f;
            Label(c, 0, y + U * 2f, w, "맵, 모드, 자원, 게임 규칙(최종일, 좀비 체력, 웨이브 규모)은 방에서 정합니다. 불러오기: 최근 게임 중 하나를 이어서 합니다.").ColorHue = Color.LightGray;
            y += U * 40f;
            Label(c, 0, y, w,
                "LAN / 인터넷: 같은 네트워크의 플레이어는 방 찾기에서 이 방을 찾습니다. 인터넷으로는 내 공인 IP 주소로\n" +
                "연결하며, 공유기에서 TCP 포트를 포트포워딩해야 합니다. 윈도우가 방화벽 허용을 한 번 물어볼 수 있습니다.\n" +
                "이 PC만: 한 컴퓨터에서 게임 창 여러 개로 테스트할 때 씁니다.");
            y += U * 75f;
            Button(c, 0, y, U * 160f, "방 만들기", () =>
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
            Button(c, U * 170f, y, U * 160f, "불러오기", () =>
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
            _lobbyTitle = Label(c, 0, y, w, "방에 들어가 있지 않음", title: true);
            y += U * 30f;
            // Players: # | player | colour | settlement | ready | host action (fractions of the page width).
            float cNum = 0, cName = w * 0.04f, cColor = w * 0.36f, cTeam = w * 0.53f, cReady = w * 0.69f, cAction = w * 0.81f;
            Label(c, cNum, y, w * 0.04f, "#");
            Label(c, cName, y, w * 0.31f, "플레이어");
            Label(c, cColor, y, w * 0.15f, "색");
            _teamHeader = Label(c, cTeam, y, w * 0.15f, "정착지");
            Label(c, cReady, y, w * 0.11f, "준비");
            y += U * 22f;
            for (int i = 0; i < Session.MaxPlayers; i++)
            {
                int slot = i + 1;
                Label(c, cNum, y + U * 1f, w * 0.04f, slot.ToString());
                _slotName[i] = Label(c, cName, y + U * 1f, w * 0.31f, "");
                _slotColor[i] = new OptionBox(c, cColor, y, w * 0.15f, 0, U * 20f, "", pick => PickColor(slot, pick));
                _slotTeam[i] = new OptionBox(c, cTeam, y, w * 0.14f, 0, U * 20f, "", pick => PickTeam(slot, pick));
                _slotReady[i] = Label(c, cReady, y + U * 1f, w * 0.11f, "");
                _slotAction[i] = Button(c, cAction, y, w * 0.19f, "", () => SlotAction(slot));
                _slotAction[i].Height = U * 20f;
                _slotAction[i].Update();
                y += U * 21f; // 8 players (2026-12-12): rows a little closer so the settings stay in view
            }
            y += U * 6f;
            // Game settings (user, 2026-12-02: more information than fitted; drop-downs; descriptions not cut off): two
            // columns of drop-downs, each with a line under it about the current choice. Right: map preview and chat. The
            // page scrolls when a small screen needs it.
            float rightW = w * 0.29f, optW = w - rightW - U * 10f, gap = U * 12f, colW = (optW - gap) / 2f;
            // descH: three lines (user 2026-12-11 evening: the expert veterancy's line was cut off at two).
            float rowH = U * 22f, descH = U * 38f, step = rowH + descH + U * 4f, labelW = colW * 0.34f, y0 = y;
            float x1 = 0, x2 = colW + gap;
            OptionBox Option(float x, int row, string label, Action<int> pick) => new OptionBox(c, x, y0 + row * step, colW, labelW, rowH, label, pick, descH, smallLabel: true);
            _optMode = Option(x1, 0, "모드", i => { if (Session.IsHost) Session.SetGameMode((Session.GameMode)i); });
            _optStart = Option(x1, 1, "시작", PickStart);
            _optResources = Option(x1, 2, "자원", i => { _resourceChoice = i; PushGameOptions(); });
            _optVeterancy = Option(x1, 3, "베테랑", i => Session.SetExpertVeterancy(i == 1));
            _optMap = Option(x2, 0, "맵", i => ChangeMap(m => m.Theme = NewMapGame.Themes()[i]));
            _optSize = Option(x2, 1, "크기", i => ChangeMap(m => m.Size = i));
            _optDays = Option(x2, 2, "기간", i => ChangeMap(m => m.Duration = i));
            _optInfected = Option(x2, 3, "감염체", i => ChangeMap(m => m.Infected = i));
            // They Hunger's map: its rules take the place of the new-map rows (user 2026-12-11).
            _optFinal = Option(x2, 1, "최종일", i => Session.SetHungerRules(Settlements.HungerRules.FinalDays[i], Session.ToughPerDay, Session.WavePercent));
            _optTough = Option(x2, 2, "좀비 체력", i => Session.SetHungerRules(Session.FinalDay, Settlements.HungerRules.ToughChoices[i], Session.WavePercent));
            _optWaves = Option(x2, 3, "웨이브 규모", i => Session.SetHungerRules(Session.FinalDay, Session.ToughPerDay, Settlements.HungerRules.WaveChoices[i]));
            // A save instead of a new map: the host's list takes the place of the four map settings; clients read its name.
            _saveText = Label(c, x2, y0 + U * 2f, colW, "");
            _mapDetails = Label(c, x2, y0 + U * 26f, colW, "");
            _saves = List(c, x2, y0, colW, 4 * step - U * 8f, ("최근 게임", 100f));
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
            _chatField = Field(c, rx, chatTop + _chatLines.Length * U * 19f + U * 4f, rightW, "", "메시지 (Enter로 보내기)");
            _chatField.MaxLength = 120;
            _chatField.Submitted += f => { Session.Chat(f.Value); f.SetValue(""); };
            // Bottom row: Ready/Start | Leave | Invite Steam friends | status; at the page bottom, or under the settings.
            float bottom = Math.Max(panel.Height - U * 28f, y0 + 4 * step + U * 2f);
            _inviteButton = Button(c, 0, bottom, w * 0.25f, "스팀 친구 초대", SteamNet.Invite);
            _lobbyStatus = Label(c, w * 0.27f, bottom + U * 2f, w * 0.73f, "");
        }

        private static OptionBox _optMode, _optStart, _optResources, _optVeterancy, _optMap, _optSize, _optDays, _optInfected, _optFinal, _optTough, _optWaves;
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
            if (Session.Slots.Any(o => o != s && o.Taken && o.Color == color)) { _lobbyStatus.Text = ColorText(color) + "은(는) 이미 다른 플레이어가 쓰고 있습니다."; Refresh(); return; }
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
            if (save == null) { _lobbyStatus.Text = "아직 멀티플레이 저장 파일이 없습니다."; return; }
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
                string played = info.Saved == default ? "" : info.Saved.Date == DateTime.Today ? "오늘 " + info.Saved.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : info.Saved.Date == DateTime.Today.AddDays(-1) ? "어제 " + info.Saved.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : info.Saved.ToString("M월 d일 HH:mm", CultureInfo.InvariantCulture);
                // Three short lines (the column is narrow): the save, who played, then day, last played and mode.
                string third = string.Join(" - ", new[] { info.Day > 0 ? info.Day.ToString(CultureInfo.InvariantCulture) + "일째" : "", played, ModeText(info.Mode) }.Where(s => s.Length > 0));
                _saves.AddRow(SmallCell(n + "\n" + (info.Players.Count > 0 ? info.PlayersText : "플레이어 정보 없음") + "\n" + third, who));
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

        // Session.ColorNames (Blue, Green, Yellow, Purple, Cyan, Orange, Pink, White); never red, that is the zombies.
        internal static Color SlotColor(int color) => SlotColors[Math.Max(0, color) % SlotColors.Length];

        private static readonly Color[] SlotColors =
        {
            Color.FromArgb(90, 150, 255), Color.FromArgb(110, 220, 110), Color.FromArgb(240, 220, 80), Color.FromArgb(190, 120, 255),
            Color.FromArgb(70, 225, 235), Color.FromArgb(255, 160, 60), Color.FromArgb(255, 130, 200), Color.FromArgb(235, 235, 235),
        };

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
                case "key": // a key press through the engine's own path (DXGame.ProcessKeyDown/Up), e.g. "key F1" (RulesWindow)
                {
                    var key = (DXKeys)Enum.Parse(typeof(DXKeys), arg, true);
                    AccessTools.Method(typeof(DXGame), "ProcessKeyDown").Invoke(DXGame.Current, new object[] { key });
                    AccessTools.Method(typeof(DXGame), "ProcessKeyUp").Invoke(DXGame.Current, new object[] { key });
                    break;
                }
                case "rulespage": RulesWindow.SelectPage(int.Parse(arg)); break;
                case "selectzombie": // the first wave zombie, selected and in view (the selection panel's life)
                {
                    var z = DXGame.Current.EntitiesOfType(typeof(ZX.Entities.Zombie)).OfType<ZX.Entities.Zombie>()
                        .Where(x => !x.Disposed && x.AttackCommandCenter && x.get_CSelectable() != null).OrderBy(x => x.ID).FirstOrDefault();
                    if (z == null) { Log.Info("UI: no wave zombie to select"); break; }
                    ZX.Components.CSelectable.UnSelectAll();
                    z.get_CSelectable().Selected = true;
                    ZX.ZXSystem_GameLevel.get_Current()?.OnSelectionChanged();
                    ZX.ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(z.Cell, 30);
                    Log.Info("UI: selected " + z.Template?.Name + " #" + z.ID + ", life " + z.get_CLife()?.Life + ", toughness " + Settlements.WallLevels.ZombiePercent() + "%");
                    break;
                }
                case "select": // the player's first entity of a template ("select WareHouse"), selected and in view (the selection panel)
                {
                    int own = Settlements.Founding.SettlementOf(Net.Lockstep.LocalPlayer);
                    var e = DXGame.Current.EntitiesOfType(typeof(ZX.Entities.ZXEntity)).OfType<ZX.Entities.ZXEntity>()
                        .Where(x => !x.Disposed && x.Team == ZXTeamType.Player && x.Template?.Name == arg && x.get_CSelectable() != null
                                    && (!Settlements.Settlements.Active || Settlements.Settlements.OwnerOf(x) == own))
                        .OrderBy(x => x.ID).FirstOrDefault();
                    if (e == null) { Log.Info("UI: nothing named " + arg + " to select"); break; }
                    ZX.Components.CSelectable.UnSelectAll();
                    e.get_CSelectable().Selected = true;
                    ZX.ZXSystem_GameLevel.get_Current()?.OnSelectionChanged(); // what a click does: the panel shows the entity
                    ZX.ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(e.Cell, 30);
                    Log.Info("UI: selected " + arg + " #" + e.ID);
                    break;
                }
                case "veterancy": Session.SetExpertVeterancy(arg != "off"); break; // host: the lobby's veterancy choice
                case "resources": // host: the lobby's resource multiplier, "resources 0.5"
                {
                    int i = Array.IndexOf(Settlements.ResourceBoost.Choices, float.Parse(arg, CultureInfo.InvariantCulture));
                    if (i < 0) { Log.Info("UI: no resource choice " + arg); break; }
                    _resourceChoice = i;
                    PushGameOptions();
                    break;
                }
                case "dev": // developer mode: "dev" opens the window, "dev N [arg]" sends tool N's order
                {
                    if (string.IsNullOrEmpty(arg)) { DevMode.Show(); break; }
                    string[] d = arg.Split(' ');
                    DevMode.TestSend(int.Parse(d[0]), d.Length > 1 ? int.Parse(d[1]) : 0);
                    break;
                }
                case "hunger": // host: They Hunger's rules "finalDay tough waves"
                {
                    string[] h = arg.Split(' ');
                    Session.SetHungerRules(int.Parse(h[0]), int.Parse(h[1]), int.Parse(h[2]));
                    break;
                }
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
            "모두가 정착지 하나를 함께 운영합니다: 경제, 군대, 연구를 공유합니다.",
            "정착지마다 따로 운영합니다 (경제, 군대, 연구가 각자). 모두 함께 좀비와 싸웁니다.",
            "정착지마다 따로 운영하며, 정착지끼리도 서로 싸웁니다.",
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
            _optMode.Set(Session.GameModeNames.Select(ModeText).ToList(), (int)Session.Kind, host && !fixedMap, inLobby,
                fixedMap ? "They Hunger: 플레이어마다 자기 명당을 좀비로부터 지킵니다."
                    : ModeDescriptions[Math.Max(0, Math.Min(ModeDescriptions.Length - 1, (int)Session.Kind))]);
            // They Hunger plays one map (user, 2026-12-10); a random map stays for tests (ini AutoSessionSave=newmap, the "newmap" command).
            _optStart.Set(new[] { FixedMapGame.Title + " 맵", "저장된 게임 이어하기" }, Session.Mode == "save" ? 1 : 0, host, inLobby,
                Session.Mode == "save" ? "저장된 게임을 이어서 합니다. 규칙: " + Settlements.HungerRules.Summary(Session.FinalDay, Session.ToughPerDay, Session.WavePercent) + "."
                    : newMap ? "오른쪽 설정으로 만드는 새 무작위 맵 (테스트용)." : FixedMapGame.Describe() + ".");
            _optResources.Set(choices.Select(f => Settlements.ResourceBoost.Label(f) + (f == 1f ? " (게임 기본)" : "")).ToList(), resources, host, inLobby,
                Session.ResourceFactor == 1f ? "수입, 저장량, 시작 자원이 게임 그대로입니다."
                    : Session.ResourceFactor < 1f ? "자원 수입(금, 나무, 돌, 철, 석유) x" + Factor(Session.ResourceFactor) + ". 식량, 에너지, 일꾼, 저장량은 그대로입니다."
                    : "수입, 저장량, 식량, 에너지, 일꾼, 시작 자원 x" + Factor(Session.ResourceFactor) + ".");
            _optVeterancy.Set(new[] { "기본", "전문가 (5계급)" }, Session.ExpertVeterancy ? 1 : 0, host, inLobby,
                Session.ExpertVeterancy ? "병사가 처치로 5계급까지 오릅니다. 높은 계급일수록 오르기 어렵고 보너스가 큽니다."
                    : "베테랑은 게임 그대로: 한 계급.");
            bool mapRows = inLobby && newMap;
            _optMap.Set(themes.Select(NewMapGame.ThemeName).ToList(), Math.Max(0, themes.IndexOf(m.Theme)), host, mapRows, NewMapGame.ThemeDescription(m.Theme));
            _optSize.Set(NewMapGame.Sizes.Select(s => s.Label + " (" + s.Cells + ")").ToList(), size, host, mapRows,
                cells + " x " + cells + " 칸" + (size == 0 ? ", 게임 기본 크기." : size == 1 ? ": 모든 정착지가 들어갈 공간." : ": 가장 큰 맵, PC 부담이 가장 큽니다."));
            _optDays.Set(NewMapGame.Durations.Select(d => d.Label).ToList(), m.Duration, host, mapRows,
                "마지막 웨이브는 " + NewMapGame.DurationDays(m.Duration) + "일째 끝에 옵니다.");
            _optInfected.Set(NewMapGame.InfectedLevels.Select(l => l.Label).ToList(), m.Infected, host, mapRows,
                "맵의 좀비: 게임 기본 수의 " + (NewMapGame.InfectedLevels[m.Infected].Factor * 100f).ToString("0") + "% (\"많음\" = 100%).");

            // They Hunger's rules: on its map (a save keeps its own, shown under "시작").
            bool rules = inLobby && fixedMap;
            int[] days = Settlements.HungerRules.FinalDays, tough = Settlements.HungerRules.ToughChoices, waves = Settlements.HungerRules.WaveChoices;
            _optFinal.Set(days.Select(Settlements.HungerRules.FinalDayLabel).ToList(), Math.Max(0, Array.IndexOf(days, Session.FinalDay)), host, rules,
                Session.FinalDay + "일에 최종 웨이브. 웨이브 일정도 이 날에 맞춥니다.");
            _optTough.Set(tough.Select(Settlements.HungerRules.ToughLabel).ToList(), Math.Max(0, Array.IndexOf(tough, Session.ToughPerDay)), host, rules,
                Session.ToughPerDay == 0 ? "좀비 체력이 게임 그대로입니다."
                    : Settlements.WallLevels.ToughEveryDays + "일마다 오르고 오름폭도 커집니다: 30일 " + Settlements.HungerRules.ToughAt(30, Session.ToughPerDay, Session.FinalDay)
                      + "%, 최종일 " + Settlements.HungerRules.ToughAt(Session.FinalDay, Session.ToughPerDay, Session.FinalDay) + "%.");
            _optWaves.Set(waves.Select(Settlements.HungerRules.WaveLabel).ToList(), Math.Max(0, Array.IndexOf(waves, Session.WavePercent)), host, rules,
                "모든 웨이브의 좀비 수 x" + (Session.WavePercent / 100f).ToString("0.##", CultureInfo.InvariantCulture) + ".");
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
                _scopeBox.Set(new[] { "LAN / 인터넷", "이 PC만" }, _hostOnNetwork ? 0 : 1, true, true);
                _steamBox.Set(SteamNet.Ready ? new[] { "친구만", "공개 (누구나 찾을 수 있음)", "끔" } : new[] { "스팀 사용 불가" },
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

                _lobbyTitle.Text = !inLobby ? "방에 들어가 있지 않음: 먼저 방을 찾거나 만드세요."
                    : Session.IsHost ? "내 방 (포트 " + Session.TcpPort + (Session.HasPassword ? ", 비밀번호" : "") + ", " + BuildText(BuildInfo.Release ?? "build-" + BuildInfo.Id) + ")"
                    : Session.Slots[0].Name + "의 방 (나는 " + Session.LocalPlayer + "번 플레이어)";
                bool ownStrongholds = Session.Mode == "map"; // every player their own settlement: no choice
                _teamHeader.Visible = Session.SettlementsOn && !ownStrongholds;
                int settlements = SettlementChoices();
                for (int i = 0; i < Session.MaxPlayers; i++)
                {
                    Session.Slot s = Session.Slots[i];
                    bool me = inLobby && s.Player == Session.LocalPlayer;
                    _slotName[i].Text = !inLobby ? "" : s.Taken ? s.Name + (me ? " (나)" : "") + (s.Player == 1 ? " [방장]" : "") : s.Open ? "(열림)" : "(닫힘)";
                    _slotName[i].ColorHue = s.Taken ? SlotColors[s.Color % SlotColors.Length] : Color.Gray;
                    _slotColor[i].Set(Enumerable.Range(0, Session.ColorNames.Length).Select(ColorText).ToList(), s.Color % Session.ColorNames.Length, me, inLobby && s.Taken);
                    // Phase C: the same number = a shared settlement.
                    _slotTeam[i].Set(Enumerable.Range(1, Math.Max(settlements, s.Team)).Select(n => n + "번").ToList(), Math.Max(0, s.Team - 1), me,
                        inLobby && s.Taken && Session.SettlementsOn && !ownStrongholds);
                    _slotReady[i].Text = inLobby && s.Taken ? (s.Player == 1 ? "방장" : s.Ready ? "준비 완료" : "준비 안 됨") : "";
                    _slotReady[i].ColorHue = s.Ready ? Color.LightGreen : Color.Salmon;
                    bool hostAction = inLobby && Session.IsHost && s.Player != 1;
                    _slotAction[i].Visible = hostAction;
                    if (hostAction) SetText(_slotAction[i], s.Taken ? "내보내기" : s.Open ? "자리 닫기" : "자리 열기");
                }
                bool newMap = Session.Mode == "newmap";
                bool hostControls = inLobby && Session.IsHost;
                // New map: four settings (map, size, days, infected). A save: the host's list in their place, or its name for clients.
                RefreshOptions(inLobby, newMap);
                bool isSave = Session.Mode == "save";
                _saveText.Text = inLobby && Session.Mode == "map" ? "맵: " + FixedMapGame.Title + " (512 x 512)" :inLobby && isSave && !hostControls ? "저장된 게임: " + (string.IsNullOrEmpty(Session.SaveName) ? "(선택 안 됨)" : Session.SaveName) : "";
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
                        _readyStartButton.Text = "게임 시작";
                        _lobbyStatus.Text = why ?? "모두 준비되었습니다.";
                    }
                    else
                    {
                        bool ready = Session.Slots[Session.LocalPlayer - 1].Ready;
                        _readyStartButton.Text = ready ? "준비 취소" : "준비 완료";
                        _lobbyStatus.Text = ready ? "방장이 시작하기를 기다리는 중입니다." : "준비되면 준비 완료를 누르세요.";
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
