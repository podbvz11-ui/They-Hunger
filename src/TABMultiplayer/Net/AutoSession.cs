using System.Diagnostics;
using System.Linq;
using ZX;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Unattended lobby for tests (no UI): "AutoSession = auto" makes instance 1 host and the other instances join
    /// 127.0.0.1 (AutoSessionAddress/AutoSessionPort). Clients mark themselves ready; the host chooses AutoSessionSave
    /// and starts once AutoSessionPlayers players are in the lobby and ready. From there the normal session code runs:
    /// save transfer, S.START, level load, Lockstep.StartSession. Combine with AutoRun (any value) so AutoRunner keeps
    /// the heartbeat for run-tests.ps1 and closes the game when the recording is done.
    /// </summary>
    internal static class AutoSession
    {
        private static string _role = "";   // "", "host", "join"
        private static int _players = 2;
        private static string _save = "";
        private static string _address = "127.0.0.1";
        private static int _port = Session.DefaultPort;
        private static bool _opened, _started;
        private static bool _searching;
        private static int _games = 1, _gamesStarted;
        private static readonly Stopwatch MenuIdle = new Stopwatch();
        private static readonly Stopwatch Retry = new Stopwatch();

        public static bool Enabled => _role.Length > 0;

        /// <summary>Test (TestRejoinAtTick): join the host again, as a player who lost the connection would.</summary>
        public static void RejoinForTest()
        {
            // AutoSessionAddress=lan: a lobby in game no longer answers the LAN search as joinable; join the address it found.
            if (_address.ToLowerInvariant() == "lan")
            {
                if (_lanAddress == null) { Log.Info("AutoSession: rejoin test: no LAN lobby address known"); return; }
                Log.Info("AutoSession: rejoin test joins the LAN lobby at " + _lanAddress + ":" + _lanPort + " again");
                Session.Join("Instance " + Instance.Id, _lanAddress, _lanPort);
                return;
            }
            Session.Join("Instance " + Instance.Id, _address, _port);
        }

        private static string _lanAddress;
        private static int _lanPort;

        public static void Configure(Config config)
        {
            string mode = (config.AutoSession ?? "").Trim().ToLowerInvariant();
            if (mode == "auto") mode = Instance.Id == 1 ? "host" : "join";
            _role = mode == "host" || mode == "join" ? mode : "";
            if (!Enabled) return;
            _players = config.AutoSessionPlayers;
            _save = config.AutoSessionSave;
            _address = config.AutoSessionAddress;
            _port = config.AutoSessionPort;
            config.AutoSessionRange(out _first, out int last);
            _games = last - _first + 1;
            if (_role == "host") { try { System.IO.File.Delete(GameFile); } catch { } }
            if (_first > 1 || last < config.AutoSessionGames) Log.Info("AutoSession: this instance plays the host's games " + _first + " to " + last);
            Log.Info("AutoSession: " + _role + (_role == "host" ? " for " + _players + " player(s), save '" + _save + "'" : " " + _address) + ", port " + _port);
        }

        private static int _first = 1;
        private static string GameFile => System.IO.Path.Combine(ModEntry.DataPath, "autosession-game.txt");
        private static int _waitLogged;

        /// <summary>
        /// AutoSessionInstanceGames (client): join only the host's games in this instance's range, e.g. a fresh process
        /// (game 1 here) with a host in its game 2. The host writes its lobby's game number when it opens it; a file
        /// older than this process is from an earlier batch.
        /// </summary>
        private static bool HostGameIsOurs()
        {
            int wanted = _first + _gamesStarted;
            if (wanted == 1 && _first == 1) return true; // the normal case: no plan, or this instance starts with game 1
            int n = 0;
            try
            {
                if (System.IO.File.GetLastWriteTime(GameFile) > Process.GetCurrentProcess().StartTime)
                    int.TryParse(System.IO.File.ReadAllText(GameFile).Trim(), out n);
            }
            catch { }
            if (n == wanted) return true;
            if (_waitLogged != wanted) { _waitLogged = wanted; Log.Info("AutoSession: waiting for the host's game " + wanted + " (its lobby is game " + n + ")"); }
            return false;
        }

        /// <summary>Main thread, every frame (from Session's frame hook).</summary>
        public static void Frame()
        {
            if (!Enabled) return;
            ZXGame zx = ZXGame.get_Current();
            bool menuIdle = zx?.CurrentGameSystem is ZXSystem_StartScreen && !zx.ChangingScene && !zx.IsLoading;
            if (!menuIdle) { MenuIdle.Reset(); return; }
            if (!MenuIdle.IsRunning) MenuIdle.Start();
            if (MenuIdle.Elapsed.TotalSeconds < 3) return;
            if (_started)
            {
                // AutoSessionGames: back on the main menu with the session closed, the next game in the same process.
                if (_gamesStarted >= _games || Session.Current != Session.Phase.Idle) return;
                _started = false;
                _opened = false;
                Retry.Reset();
                Log.Info("AutoSession: game " + _gamesStarted + " of " + _games + " is over, " + (_role == "host" ? "hosting" : "joining") + " the next one in this process");
                return;
            }

            if (_role == "host")
            {
                if (!_opened)
                {
                    try { Config cfg = Config.Load(ModEntry.DataPath); Session.SetGameOptions(cfg.AutoSessionResources, true, cfg.AutoSessionPerformance || cfg.PerfFarZombies); } catch { }
                    // AutoSessionAddress=lan: a real LAN lobby (all interfaces, LAN discovery answers), as a player hosts one.
                    _opened = Session.Host("Instance " + Instance.Id, _port, bindAll: _address.ToLowerInvariant() == "lan");
                    // "newmap[:theme,duration,infected]" starts on a new random map instead of a save game.
                    // AutoSessionGames: "a|b|..." gives each game its own save or map (e.g. another theme in game 2).
                    string[] saves = _save.Split('|');
                    string save = saves[_gamesStarted % saves.Length].Trim();
                    if (_opened && save == "map") Session.SetFixedMap(); // They Hunger's map
                    else if (_opened && save.StartsWith("newmap")) Session.SetNewMap(NewMapGame.Settings.Parse(save.Length > 7 ? save.Substring(7) : ""));
                    else if (_opened) Session.SetSave(save);
                    if (_opened) { try { if (Config.Load(ModEntry.DataPath).AutoSessionVeterancy) Session.SetExpertVeterancy(true); } catch { } }
                    if (_opened) { try { string[] h = Config.Load(ModEntry.DataPath).AutoSessionHunger.Split(','); if (h.Length == 3) Session.SetHungerRules(int.Parse(h[0]), int.Parse(h[1]), int.Parse(h[2])); } catch { } }
                    // AutoSessionInstanceGames: tell the clients which of the host's games this lobby is.
                    if (_opened) { try { System.IO.File.WriteAllText(GameFile, (_gamesStarted + 1).ToString()); } catch { } }
                    return;
                }
                if (Session.Slots.Count(s => s.Taken) >= _players && Session.CannotStartReason() == null)
                {
                    _started = true;
                    _gamesStarted++;
                    Log.Info("AutoSession: everyone is ready, starting game " + _gamesStarted + " of " + _games);
                    Session.Start();
                }
                return;
            }

            // join: connect (again after a failure, e.g. the host was not listening yet), then stay ready
            if (Session.Current == Session.Phase.Idle && !_searching && (!Retry.IsRunning || Retry.Elapsed.TotalSeconds > 2))
            {
                Retry.Restart();
                if (!HostGameIsOurs()) return;
                if (_address.ToLowerInvariant() == "lan")
                {
                    // Find the lobby like a player would: LAN search, first joinable lobby with our build.
                    _searching = true;
                    LanDiscovery.SearchAsync(games =>
                    {
                        _searching = false;
                        LanDiscovery.Game g = games.FirstOrDefault(x => x.Joinable);
                        if (g != null) { _lanAddress = g.Address; _lanPort = g.TcpPort; Session.Join("Instance " + Instance.Id, g.Address, g.TcpPort); }
                    });
                    return;
                }
                Session.Join("Instance " + Instance.Id, _address, _port);
                return;
            }
            if (Session.Current == Session.Phase.Lobby && Session.LocalPlayer > 0 && !Session.Slots[Session.LocalPlayer - 1].Ready
                && Session.Slots[Session.LocalPlayer - 1].Taken && (!Retry.IsRunning || Retry.Elapsed.TotalSeconds > 1))
            {
                Retry.Restart();
                Session.SetReady(true);
            }
            if (Session.Current >= Session.Phase.Starting) { _started = true; _gamesStarted++; Log.Info("AutoSession: game " + _gamesStarted + " of " + _games + " starting"); }
        }
    }
}
