using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using DXVision;
using TABMultiplayer.Determinism;
using ZX.Components;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Lockstep for up to <see cref="MaxPlayers"/> players through the host (star topology, host relay).
    /// Player 1 is the host; clients get their number from the host (WELCOME).
    ///
    /// Boundaries: player input belongs to a boundary B = the moment between tick B and tick B+1
    /// (DeterministicClock.Ticks == B). Local input made at boundary k is scheduled for B = k + InputDelay.
    /// When a player's clock steps from k to k+1 it "closes" boundary k + InputDelay. Boundaries below InputDelay are
    /// empty for everyone.
    ///  - A client sends its input (IN) and closes (CLOSE) to the host only. It does not apply its own input directly:
    ///    everything it applies comes back from the host.
    ///  - The host collects input of all players. Once every active player (itself included) closed boundary b, it
    ///    commits b: it sends all input of b to every client (IN lines) followed by COMMIT|b. TCP and Steam reliable
    ///    P2P keep the order per link, so a client has all input of b when COMMIT|b arrives.
    ///  - Every player applies boundary b at the start of a frame once it is committed, ordered by (player, sequence).
    /// Every HashInterval ticks each client sends its state hash to the host; the host forwards its own hash to the
    /// clients. Both sides compare; a mismatch is logged as DESYNC.
    ///
    /// Messages (text, one per line/packet):
    ///   HELLO|protocol|build;save|name      client -> host
    ///   REJECT|reason                       host -> client (and close)
    ///   WELCOME|player|expectedPlayers      host -> client
    ///   PLAYERS|1,2,3                       host -> clients: the active players (sent when everyone joined, and on GONE)
    ///   GONE|player                         host -> clients
    ///   IN|boundary|player|seq;event        client -> host (own input) and host -> clients (relay at commit)
    ///   CLOSE|boundary                      client -> host
    ///   COMMIT|boundary                     host -> clients
    ///   HASH|tick|hash                      client -> host, host -> clients (the host's own hash)
    ///   PAUSE|...                           pause vote, relayed by the host (PauseVote)
    ///   PING                                both ways, keep-alive
    /// Transport (ILink): TCP with one text line per message (NetMode host/client, and later LAN/IP sessions), or Steam
    /// P2P (SteamNet; one packet per message), both through Session.
    /// </summary>
    internal static class Lockstep
    {
        public const int ProtocolVersion = 5; // 4: host relay, up to 4 players; 5: up to 8 players (They Hunger, 2026-12-12)
        public const int MaxPlayers = 8;
        private const int HashInterval = 30;
        private const int PingIntervalMs = 2000;
        private const double PeerTimeoutSec = 30;

        public static bool Active { get; private set; }
        public static bool IsHost { get; private set; }

        /// <summary>1 for the host; a client gets its number from WELCOME (0 until then).</summary>
        public static int LocalPlayer { get; private set; }

        /// <summary>
        /// Boundaries below this are empty for everyone. A protocol constant, not the ini's InputDelay: with different
        /// ini values the players disagreed about which early boundaries carry input.
        /// </summary>
        public const int StartDelay = 4;
        private const int MaxDelay = 20;          // 667 ms
        private const double JitterMs = 50;       // margin on top of the round trip (frame steps, network jitter)
        private const double TickMs = 33.333333333333336;

        /// <summary>
        /// Current input delay in ticks: local input made at boundary k is scheduled for k + InputDelay. Adaptive (from the
        /// round trip to the host, or for the host to its slowest client), at least <see cref="MinDelay"/>. It only decides
        /// how early this player closes its boundaries, so each player has its own and it may change any time: the host
        /// commits a boundary once everyone closed it, and everyone applies the same committed input.
        /// </summary>
        public static int InputDelay => _inputDelay;
        /// <summary>Own boundaries closed up to here (an order for a later boundary keeps its tick).</summary>
        public static long ClosedUpTo { get { lock (Sync) return _closedUpTo; } }
        private static volatile int _inputDelay = StartDelay;
        public static int MinDelay { get; private set; } = StartDelay;
        private static int _lowerVotes;

        /// <summary>Test only (ini TestLatencyMs): every outgoing lockstep message waits this long first (round trip = 2x).</summary>
        public static int TestLatencyMs;
        public static long TestLatencyUntilTick;

        /// <summary>ini AdaptiveDelay (default on).</summary>
        public static bool AdaptiveDelay = true;
        public static int Desyncs;
        private static bool _desyncShown; // the desync message (and the host's automatic reload) of this game ran
        private static int _replayIgnored;
        public static long StalledFrames;

        /// <summary>Everyone expected has joined (latched: stays true when players leave later).</summary>
        public static bool Connected => _allJoined;

        /// <summary>No other player is left (everyone else left, or the host is gone for a client).</summary>
        public static bool PeerGone => _allJoined && OtherActivePlayers().Count == 0;

        private sealed class Peer
        {
            public int Player;
            public ILink Link;
            public string Name = "";
            public volatile bool Hello;
            public volatile bool Gone;
            public readonly Stopwatch SinceReceived = Stopwatch.StartNew();
            public volatile int RttMs = -1;  // round trip to this peer (PING/PONG), smoothed; -1 = not measured yet
            public long ClosedUpTo = -1;     // host: the last boundary this client closed
            public long LastClosedSeen = -1;                         // host: ClosedUpTo at the previous check
            public readonly Stopwatch NoProgress = Stopwatch.StartNew(); // host: time since this client's ClosedUpTo last moved
        }

        /// <summary>
        /// Host: drop a client everyone has been waiting for this long, although its connection still answers (a hung or
        /// frozen game). Longer while it has not closed any boundary yet: it may still be loading on a slow PC.
        /// </summary>
        private const double StuckDropSec = 30, StuckWhileLoadingDropSec = 60;

        /// <summary>What the network status line shows for one player.</summary>
        public sealed class PlayerStatus
        {
            public int Player;
            public bool Local, Gone;
            public int RttMs = -1;       // to the host (the host itself: -1)
            public long BehindTicks;     // how far this player's closed input is behind the host's
            public bool Missing;         // the game is waiting for this player's input right now
            public double SilentMs;      // host: time since anything arrived from this player
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly Stopwatch Stall = new Stopwatch(); // running while the clock may not step
        private static readonly Stopwatch LagLog = Stopwatch.StartNew();
        // Client: the host's LAG report (player -> rtt to host, ticks behind).
        private static readonly Dictionary<int, (int Rtt, long Behind, bool Missing)> ReportedLag = new Dictionary<int, (int, long, bool)>();

        /// <summary>How long the game has been waiting for other players' input (0 = running).</summary>
        public static double StalledMs => Stall.Elapsed.TotalMilliseconds;

        private static readonly object Sync = new object();
        // Host: one entry per client. Client: one entry (player 1, the host).
        private static readonly Dictionary<int, Peer> Peers = new Dictionary<int, Peer>();
        private static int _expectedPlayers = 2;
        private static volatile bool _allJoined;
        private static string _saveTag = "";
        private static Timer _pingTimer;
        private static TcpListener _listener;

        // Active player numbers as known locally (host: computed; client: last PLAYERS message).
        private static List<int> _activePlayers = new List<int>();

        private static int _localSeq;
        // boundary -> input events (player, seq, event). Host: collected input. Client: input relayed by the host.
        private static readonly Dictionary<long, List<(int Player, int Seq, InputCapture.InputEvent Event)>> Inputs =
            new Dictionary<long, List<(int, int, InputCapture.InputEvent)>>();
        private static readonly Dictionary<long, HashSet<int>> ClosedBy = new Dictionary<long, HashSet<int>>(); // host
        private static long _appliedBoundary = -1;
        private static long _closedUpTo = -1;    // own boundaries closed up to here
        private static long _committedUpTo = -1; // boundaries committed (host: broadcast; client: COMMIT received)
        private static readonly Dictionary<long, ulong> LocalHashes = new Dictionary<long, ulong>();
        private static readonly Dictionary<(long Tick, int Player), ulong> RemoteHashes = new Dictionary<(long, int), ulong>();

        // ---------------- setup ----------------

        /// <summary>TCP session (tests: NetMode host/client). The host waits for expectedPlayers - 1 clients.</summary>
        public static void Start(string mode, string address, int port, int inputDelay, string saveTag, int expectedPlayers = 2, bool bindAll = false)
        {
            Reset(mode == "host", inputDelay, saveTag, expectedPlayers);
            if (IsHost)
            {
                var t = new Thread(() => AcceptLoop(port, bindAll)) { IsBackground = true, Name = "TABMultiplayer net accept" };
                t.Start();
            }
            else
            {
                var t = new Thread(() => ConnectLoop(address, port)) { IsBackground = true, Name = "TABMultiplayer net connect" };
                t.Start();
            }
            Log.Info("Lockstep: " + mode + " on " + address + ":" + port + ", " + _expectedPlayers + " player(s), input delay "
                     + InputDelay + " ticks, save '" + _saveTag + "', mod build " + BuildInfo.Id);
        }

        /// <summary>
        /// Game started from a Session lobby: the links are already open and the players are known (S.START), so there is
        /// no HELLO/WELCOME. Host: <paramref name="links"/> has one link per client. Client: one link, to player 1.
        /// Incoming game messages are handed over by Session through <see cref="Deliver"/>.
        /// </summary>
        public static void StartSession(bool isHost, int localPlayer, IDictionary<int, ILink> links, IEnumerable<int> players, int inputDelay, string saveTag)
        {
            List<int> all = players.OrderBy(n => n).ToList();
            Reset(isHost, inputDelay, saveTag, all.Count);
            LocalPlayer = localPlayer;
            lock (Sync)
            {
                foreach (var kv in links) Peers[kv.Key] = new Peer { Player = kv.Key, Link = kv.Value, Hello = true };
                _activePlayers = all;
            }
            _allJoined = true;
            Log.Info("Lockstep: session game as player " + localPlayer + " of " + string.Join(",", all) + ", input delay " + InputDelay
                     + " ticks, save '" + _saveTag + "', mod build " + BuildInfo.Id);
        }

        /// <summary>Session: a game message from a player's link.</summary>
        public static void Deliver(int player, string line)
        {
            Peer peer;
            lock (Sync) Peers.TryGetValue(player, out peer);
            if (peer != null) OnMessage(peer, line);
            else if (_unknownDelivered++ < 5)
                Log.Info("Lockstep: game message from player " + player + ", who has no link in this game (active " + Active + "): "
                         + (line.Length <= 40 ? line : line.Substring(0, 40)));
        }

        private static int _unknownDelivered;

        /// <summary>Session: a player's link closed during the game.</summary>
        public static void LinkLost(int player, string reason)
        {
            Peer peer;
            lock (Sync) Peers.TryGetValue(player, out peer);
            if (peer != null) PlayerLost(peer, reason);
        }

        /// <summary>The game itself stands still (in a session only the end screens do that; PauseVote undoes any other pause).</summary>
        private static bool GamePaused()
        {
            try { return DXGame.Current?.Paused == true; } catch { return false; }
        }

        private static void Reset(bool isHost, int inputDelay, string saveTag, int expectedPlayers)
        {
            Stop();
            IsHost = isHost;
            LocalPlayer = isHost ? 1 : 0;
            MinDelay = Math.Max(1, Math.Min(MaxDelay, inputDelay));
            _inputDelay = MinDelay;
            _lowerVotes = 0;
            _saveTag = saveTag ?? "";
            _expectedPlayers = Math.Max(1, Math.Min(MaxPlayers, expectedPlayers));
            lock (Sync)
            {
                Peers.Clear(); Inputs.Clear(); ClosedBy.Clear(); LocalHashes.Clear(); RemoteHashes.Clear();
                _appliedBoundary = -1; _closedUpTo = StartDelay - 1; _committedUpTo = StartDelay - 1;
                _localSeq = 0; Desyncs = 0; StalledFrames = 0; _desyncShown = false; _unknownDelivered = 0;
                lock (Details) { Details.Clear(); _detailFiles = 0; }
                _activePlayers = new List<int>();
                ReportedLag.Clear();
            }
            Stall.Reset();
            _allJoined = false;
            PauseVote.Reset();
            LiveFix.Reset();
            Active = true;
            if (IsHost && _expectedPlayers == 1) MarkAllJoined();
            _pingTimer = new Timer(_ => PingAndWatch(), null, PingIntervalMs, PingIntervalMs);
        }

        /// <summary>
        /// Session reload (/resync): stop this game's lockstep but keep the links open (they belong to the session and
        /// carry the reload); the next StartSession takes them again.
        /// </summary>
        public static void Detach()
        {
            Active = false;
            try { _pingTimer?.Dispose(); } catch { }
            _pingTimer = null;
            lock (Sync) Peers.Clear();
        }

        public static void Stop()
        {
            Active = false;
            try { _pingTimer?.Dispose(); } catch { }
            _pingTimer = null;
            // Take the peers out as well: the next game's Reset calls Stop again, and closing the old game's links a second
            // time then hit the NEW game's Steam links (SteamNet keys its links by Steam ID). Game zips 2026-12-05 19:55-20:04:
            // every Steam game after the first in a process stood still at tick 4-8, nothing received, the player dropped after 30 s.
            List<Peer> peers;
            lock (Sync) { peers = Peers.Values.ToList(); Peers.Clear(); }
            foreach (Peer p in peers)
            {
                try { p.Link?.Close(); } catch { }
            }
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        private static void AcceptLoop(int port, bool bindAll)
        {
            try
            {
                _listener = new TcpListener(bindAll ? IPAddress.Any : IPAddress.Loopback, port);
                _listener.Start();
                Log.Info("Lockstep: waiting for " + (_expectedPlayers - 1) + " client(s) on port " + port);
                while (Active)
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    int number;
                    lock (Sync)
                    {
                        number = Enumerable.Range(2, MaxPlayers - 1).FirstOrDefault(n => !Peers.ContainsKey(n));
                        if (number == 0 || _allJoined)
                        {
                            number = 0;
                        }
                    }
                    if (number == 0)
                    {
                        var refused = new TcpLink(client, _ => { }, _ => { });
                        refused.Send("REJECT|The game is full or has already started.");
                        refused.Close();
                        continue;
                    }
                    var peer = new Peer { Player = number };
                    peer.Link = new TcpLink(client, line => OnMessage(peer, line), reason => PlayerLost(peer, reason));
                    lock (Sync) Peers[number] = peer;
                    Log.Info("Lockstep: client connected from " + client.Client.RemoteEndPoint + " as player " + number);
                }
            }
            catch (Exception ex)
            {
                if (Active) Log.Error("Lockstep: accept failed", ex);
            }
        }

        private static void ConnectLoop(string address, int port)
        {
            try
            {
                TcpClient client;
                while (true)
                {
                    try
                    {
                        client = new TcpClient();
                        client.Connect(address, port);
                        break;
                    }
                    catch
                    {
                        if (!Active) return;
                        Thread.Sleep(500);
                    }
                }
                client.NoDelay = true;
                var host = new Peer { Player = 1 };
                host.Link = new TcpLink(client, line => OnMessage(host, line), reason => PlayerLost(host, reason));
                lock (Sync) Peers[1] = host;
                SendHello(host);
                Log.Info("Lockstep: connected to the host at " + client.Client.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                Log.Error("Lockstep: connect failed", ex);
            }
        }

        private static void SendHello(Peer host) =>
            host.Link.Send("HELLO|" + ProtocolVersion + "|" + BuildInfo.Id + ";" + _saveTag + "|" + Environment.UserName);

        // ---------------- players ----------------

        private static List<int> OtherActivePlayers()
        {
            lock (Sync) return _activePlayers.Where(p => p != LocalPlayer).ToList();
        }

        /// <summary>Active players (local included), as known here.</summary>
        public static List<int> ActivePlayers()
        {
            lock (Sync) return _activePlayers.ToList();
        }

        private static void MarkAllJoined()
        {
            lock (Sync)
            {
                if (_allJoined) return;
                _allJoined = true;
                _activePlayers = new List<int> { 1 };
                _activePlayers.AddRange(Peers.Values.Where(p => !p.Gone).Select(p => p.Player).OrderBy(n => n));
            }
            string list = string.Join(",", ActivePlayers());
            Log.Info("Lockstep: all " + _expectedPlayers + " player(s) joined: " + list);
            Broadcast("PLAYERS|" + list);
        }

        /// <summary>
        /// A player is gone. Host: stop waiting for them, tell the others. Client: the host is gone, continue alone.
        /// Their part of the colony gets no new orders. Safe from any thread; only the first call per player counts.
        /// </summary>
        private static void PlayerLost(Peer peer, string reason)
        {
            lock (Sync)
            {
                if (!Active || peer.Gone) return;
                peer.Gone = true;
                if (!Peers.ContainsKey(peer.Player) || Peers[peer.Player] != peer) return; // a refused or replaced link
                _activePlayers.Remove(peer.Player);
                // Without the host a client cannot reach the other clients either: it is on its own now.
                if (!IsHost) _activePlayers = LocalPlayer > 0 ? new List<int> { LocalPlayer } : new List<int>();
            }
            if (IsHost)
            {
                Log.Info("Lockstep: player " + peer.Player + " left (" + reason + "); the game continues without them");
                Broadcast("GONE|" + peer.Player);
                Broadcast("PLAYERS|" + string.Join(",", ActivePlayers()));
                TryCommit();
            }
            else
            {
                Log.Info("Lockstep: the host left (" + reason + "); the game continues without the others");
            }
            PauseVote.OnPeerLost(peer.Player);
        }

        // ---------------- sending ----------------

        private static void SendTo(Peer peer, string message)
        {
            // Not after Stop/Detach: a tick or timer still running then sent the old game's messages over links that the
            // next game (a reload) already uses.
            if (peer == null || peer.Gone || !Active) return;
            bool late = TestLatencyMs > 0 && (TestLatencyUntilTick <= 0 || DeterministicClock.Ticks < TestLatencyUntilTick);
            // Once the test queue exists everything goes through it (with 0 ms after the latency ends), to keep the order.
            if (late || _delayThread != null) { DelayedSend(peer, message, late ? TestLatencyMs : 0); return; }
            SendNow(peer, message);
        }

        private static void SendNow(Peer peer, string message)
        {
            if (peer == null || peer.Gone) return;
            try { peer.Link?.Send(message); }
            catch (Exception ex)
            {
                // Not inline: SendTo runs inside TryCommit's loop, and PlayerLost commits again.
                string reason = "send failed: " + ex.Message;
                ThreadPool.QueueUserWorkItem(_ => PlayerLost(peer, reason));
            }
        }

        // Test latency: one queue and one thread, so the order of all messages stays the same.
        private static readonly System.Collections.Concurrent.BlockingCollection<(long Due, Peer Peer, string Message)> Delayed =
            new System.Collections.Concurrent.BlockingCollection<(long, Peer, string)>();
        private static Thread _delayThread;

        private static void DelayedSend(Peer peer, string message, int ms)
        {
            if (_delayThread == null)
            {
                lock (Delayed)
                {
                    if (_delayThread == null)
                    {
                        _delayThread = new Thread(() =>
                        {
                            foreach (var item in Delayed.GetConsumingEnumerable())
                            {
                                long wait = item.Due - Clock.ElapsedMilliseconds;
                                if (wait > 0) Thread.Sleep((int)wait);
                                SendNow(item.Peer, item.Message);
                            }
                        }) { IsBackground = true, Name = "TABMultiplayer test latency" };
                        _delayThread.Start();
                    }
                }
            }
            Delayed.Add((Clock.ElapsedMilliseconds + ms, peer, message));
        }

        /// <summary>Host: to every active client. Client: to the host.</summary>
        private static void Broadcast(string message, int exceptPlayer = 0)
        {
            List<Peer> peers;
            lock (Sync) peers = Peers.Values.Where(p => !p.Gone && p.Player != exceptPlayer).ToList();
            foreach (Peer p in peers) SendTo(p, message);
        }

        /// <summary>
        /// PauseVote: a control message for everyone. A client sends it to the host, which relays it to the other
        /// clients; the host sends its own to all clients.
        /// </summary>
        public static void SendControl(string message) => Broadcast(message);

        // ---------------- keep-alive ----------------

        private static void PingAndWatch()
        {
            try
            {
                if (!Active) return;
                List<Peer> peers;
                lock (Sync) peers = Peers.Values.Where(p => !p.Gone).ToList();
                string now = Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
                foreach (Peer p in peers)
                {
                    SendTo(p, "PING|" + now); // answered with PONG|now: the round trip
                    if (p.SinceReceived.Elapsed.TotalSeconds > PeerTimeoutSec)
                    {
                        PlayerLost(p, "nothing received for " + PeerTimeoutSec + " s");
                        continue;
                    }
                    if (!IsHost || !_allJoined) continue;
                    // Stuck: its input has not moved for the limit, and the game now waits for it (a pause stops everyone).
                    bool missing, loading;
                    lock (Sync)
                    {
                        if (p.ClosedUpTo != p.LastClosedSeen) { p.LastClosedSeen = p.ClosedUpTo; p.NoProgress.Restart(); }
                        missing = p.ClosedUpTo <= _committedUpTo && _committedUpTo < _closedUpTo;
                        loading = p.ClosedUpTo < StartDelay;
                    }
                    // Not during a pause (user, 2026-12-03: "building while paused, and player 2 disconnected"): a pause does not
                    // start on the same tick everywhere, so a player who stopped a few ticks before the host looked stuck, and
                    // every pause longer than StuckDropSec dropped them (game zips 17:39 and 18:34: dropped 30 s after pausing).
                    // Neither while the game itself is paused: the victory or defeat screen pauses the game on every PC
                    // (test 2026-12-03: player 2 was dropped 30 s after the GAME WON screen). Only a read of a flag.
                    if (!missing || PauseVote.Paused || GamePaused()) { p.NoProgress.Restart(); continue; }
                    double limit = loading ? StuckWhileLoadingDropSec : StuckDropSec;
                    if (p.NoProgress.Elapsed.TotalSeconds > limit)
                    {
                        PlayerLost(p, "everyone waited " + limit + " s for this player's input" + (loading ? " (still loading)" : "")
                                      + "; the connection still answered");
                        // Close the link too: then that player's game sees the host leave and goes on alone.
                        try { p.Link?.Close(); } catch { }
                    }
                }
                if (_allJoined) AdaptDelay();
                LiveFix.Watch();
                if (IsHost && _allJoined)
                {
                    // Everyone sees everyone's connection: LAG|player:rtt:behind,...
                    List<PlayerStatus> status = Status();
                    Broadcast("LAG|" + string.Join(",", status.Where(s => !s.Local && !s.Gone)
                        .Select(s => s.Player + ":" + s.RttMs + ":" + s.BehindTicks + ":" + (s.Missing ? "1" : "0"))));
                }
                if (LagLog.Elapsed.TotalSeconds >= 30)
                {
                    LagLog.Restart();
                    Log.Info("Lockstep: connection " + string.Join(", ", Status().Where(s => !s.Local).Select(s =>
                        "P" + s.Player + (s.Gone ? " gone" : " " + (s.RttMs < 0 ? "?" : s.RttMs.ToString(CultureInfo.InvariantCulture)) + " ms, " + s.BehindTicks + " ticks behind")))
                        + ", stalled frames " + StalledFrames + ", input delay " + InputDelay);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Lockstep: ping failed", ex);
            }
        }


        /// <summary>
        /// Every ping round (2 s): set the input delay from the measured round trip. A client's input travels to the host
        /// and comes back in COMMIT, so its delay must cover a full round trip; the host uses its slowest client's.
        /// Up at once (too short makes everyone wait every tick), down one tick at a time after 3 lower readings in a row.
        /// </summary>
        private static void AdaptDelay()
        {
            List<int> rtts;
            lock (Sync) rtts = Peers.Values.Where(p => !p.Gone && p.RttMs >= 0).Select(p => p.RttMs).ToList();
            if (!AdaptiveDelay || rtts.Count == 0 || PeerGone) return;
            int rtt = rtts.Max();
            int target = Math.Max(MinDelay, Math.Min(MaxDelay, (int)Math.Ceiling((rtt + JitterMs) / TickMs)));
            int now = _inputDelay;
            int next = now;
            if (target > now) { next = target; _lowerVotes = 0; }
            // Down only with 20 ms extra margin, so a round trip right at a tick edge does not flip it every few seconds.
            else if (Math.Max(MinDelay, (int)Math.Ceiling((rtt + JitterMs + 20) / TickMs)) < now) { if (++_lowerVotes >= 3) { next = now - 1; _lowerVotes = 0; } }
            else _lowerVotes = 0;
            if (next == now) return;
            _inputDelay = next;
            Log.Info("Lockstep: input delay " + now + " -> " + next + " ticks (" + (int)(next * TickMs) + " ms; round trip " + rtt + " ms)");
        }
        // ---------------- receiving ----------------

        private static void OnMessage(Peer from, string line)
        {
            if (from.Gone) return;
            from.SinceReceived.Restart();
            string[] p = line.Split(new[] { '|' }, 4);
            try
            {
                switch (p[0])
                {
                    case "PING": // PING|sender's clock ms (older builds: no value)
                        if (p.Length > 1) SendTo(from, "PONG|" + p[1]);
                        break;
                    case "PONG": // PONG|our clock ms when we sent the PING
                    {
                        int rtt = (int)Math.Max(0, Clock.ElapsedMilliseconds - long.Parse(p[1], CultureInfo.InvariantCulture));
                        from.RttMs = from.RttMs < 0 ? rtt : (from.RttMs * 3 + rtt) / 4;
                        break;
                    }
                    case "LAG": // client: LAG|player:rtt:behind:missing,... (from the host)
                    {
                        var lag = new Dictionary<int, (int, long, bool)>();
                        if (p.Length > 1)
                            foreach (string item in p[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string[] f = item.Split(':');
                                lag[int.Parse(f[0], CultureInfo.InvariantCulture)] = (int.Parse(f[1], CultureInfo.InvariantCulture),
                                    long.Parse(f[2], CultureInfo.InvariantCulture), f.Length > 3 && f[3] == "1");
                            }
                        lock (Sync)
                        {
                            ReportedLag.Clear();
                            foreach (var kv in lag) ReportedLag[kv.Key] = kv.Value;
                        }
                        break;
                    }
                    case "PAUSE":
                        if (IsHost) Broadcast(line, exceptPlayer: from.Player); // relay to the other clients
                        PauseVote.OnMessage(p);
                        break;
                    case "HELLO": // host: HELLO|protocol|build;save|name
                        OnHello(from, p);
                        break;
                    case "REJECT": // client
                        Log.Error("Lockstep: the host refused: " + (p.Length > 1 ? p[1] : "?"));
                        PlayerLost(from, "refused");
                        break;
                    case "WELCOME": // client: WELCOME|player|expected
                        LocalPlayer = int.Parse(p[1], CultureInfo.InvariantCulture);
                        _expectedPlayers = int.Parse(p[2], CultureInfo.InvariantCulture);
                        from.Hello = true;
                        Log.Info("Lockstep: the host welcomed us as player " + LocalPlayer + " of " + _expectedPlayers);
                        break;
                    case "PLAYERS": // client: PLAYERS|1,2,3
                    {
                        var list = p[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
                        lock (Sync) _activePlayers = list;
                        if (!_allJoined)
                        {
                            _allJoined = true;
                            Log.Info("Lockstep: all player(s) joined: " + p[1]);
                        }
                        break;
                    }
                    case "GONE": // client
                        Log.Info("Lockstep: player " + p[1] + " left; the game continues without them");
                        PauseVote.OnPeerLost(int.Parse(p[1], CultureInfo.InvariantCulture));
                        break;
                    case "IN": // IN|boundary|player|seq;event
                    {
                        long b = long.Parse(p[1], CultureInfo.InvariantCulture);
                        int player = int.Parse(p[2], CultureInfo.InvariantCulture);
                        string[] rest = p[3].Split(new[] { ';' }, 2);
                        int seq = int.Parse(rest[0], CultureInfo.InvariantCulture);
                        var ev = InputCapture.InputEvent.Parse(rest[1]);
                        lock (Sync)
                        {
                            if (IsHost)
                            {
                                if (player != from.Player) return; // a client only sends its own input
                                if (b <= _committedUpTo)
                                {
                                    Log.Error("Lockstep: input of player " + player + " for boundary " + b + " arrived after it was committed; dropped");
                                    return;
                                }
                            }
                            Add(b, player, seq, ev);
                        }
                        break;
                    }
                    case "CLOSE": // host: CLOSE|boundary
                    {
                        long b = long.Parse(p[1], CultureInfo.InvariantCulture);
                        lock (Sync)
                        {
                            if (!ClosedBy.TryGetValue(b, out var set)) ClosedBy[b] = set = new HashSet<int>();
                            set.Add(from.Player);
                            if (b > from.ClosedUpTo) from.ClosedUpTo = b;
                        }
                        TryCommit();
                        break;
                    }
                    case "COMMIT": // client: COMMIT|boundary
                    {
                        long b = long.Parse(p[1], CultureInfo.InvariantCulture);
                        lock (Sync) if (b > _committedUpTo) _committedUpTo = b;
                        break;
                    }
                    case "LFB": case "LFQ": case "LFR": case "LFAT": case "LFD": case "LFA": case "LFX": case "LFV":
                        LiveFix.OnMessage(from.Player, p); // live desync correction (LiveFix)
                        break;
                    case "HASH": // HASH|tick|hash
                    {
                        long tick = long.Parse(p[1], CultureInfo.InvariantCulture);
                        ulong h = ulong.Parse(p[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        // Nobody gets more than the input delay ahead in lockstep: a hash this far ahead is the old game's,
                        // sent just before a reload (the tick count starts again at 0), and would fail at that tick later.
                        if (tick > DeterministicClock.Ticks + 300)
                        {
                            Log.Info("Lockstep: ignored player " + from.Player + "'s hash of tick " + tick + " (here tick " + DeterministicClock.Ticks + "): from the game before the reload");
                            break;
                        }
                        lock (Sync)
                        {
                            RemoteHashes[(tick, from.Player)] = h;
                            CompareHash(tick, from.Player);
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Lockstep: bad message from player " + from.Player + ": '" + line + "'", ex);
            }
        }

        private static void OnHello(Peer from, string[] p)
        {
            if (!IsHost) return;
            string[] buildSave = p.Length > 2 ? p[2].Split(new[] { ';' }, 2) : new string[0];
            string theirBuild = buildSave.Length > 0 ? buildSave[0] : "?";
            string theirSave = buildSave.Length > 1 ? buildSave[1] : "";
            from.Name = p.Length > 3 ? p[3] : "";
            string refuse = null;
            if (p[1] != ProtocolVersion.ToString(CultureInfo.InvariantCulture))
                refuse = "Protocol " + p[1] + ", the host needs " + ProtocolVersion + ".";
            else if (theirBuild != BuildInfo.Id)
                refuse = "Different mod build: the host has " + BuildInfo.Id + " (" + BuildInfo.BuiltUtc + " UTC), you have " + theirBuild + ".";
            if (refuse != null)
            {
                Log.Error("Lockstep: refused player " + from.Player + " (" + from.Name + "): " + refuse);
                SendTo(from, "REJECT|" + refuse);
                lock (Sync) Peers.Remove(from.Player); // first, so closing the link is not reported as a player leaving
                from.Gone = true;
                try { from.Link.Close(); } catch { }
                return;
            }
            if (theirSave != _saveTag)
                Log.Error("Lockstep: player " + from.Player + " loaded a different save: '" + theirSave + "' (here '" + _saveTag + "')");
            from.Hello = true;
            SendTo(from, "WELCOME|" + from.Player + "|" + _expectedPlayers);
            Log.Info("Lockstep: hello from player " + from.Player + " (" + from.Name + ", mod build " + theirBuild + ")");
            bool everyone;
            lock (Sync) everyone = Peers.Values.Count(x => x.Hello && !x.Gone) >= _expectedPlayers - 1;
            if (everyone) MarkAllJoined();
        }

        private static void Add(long boundary, int player, int seq, InputCapture.InputEvent ev)
        {
            if (!Inputs.TryGetValue(boundary, out var list)) Inputs[boundary] = list = new List<(int, int, InputCapture.InputEvent)>();
            list.Add((player, seq, ev));
        }

        // ---------------- host: commit ----------------

        /// <summary>Host: commit every boundary that all active players have closed, and send it to the clients.</summary>
        private static void TryCommit()
        {
            if (!IsHost || !_allJoined) return;
            lock (Sync)
            {
                while (true)
                {
                    long b = _committedUpTo + 1;
                    if (b > _closedUpTo) return; // the host itself has not closed it yet
                    ClosedBy.TryGetValue(b, out var closed);
                    foreach (Peer peer in Peers.Values)
                        if (!peer.Gone && (closed == null || !closed.Contains(peer.Player))) return;

                    if (Inputs.TryGetValue(b, out var list))
                    {
                        foreach (var item in list.OrderBy(x => x.Player).ThenBy(x => x.Seq))
                        {
                            string msg = "IN|" + b.ToString(CultureInfo.InvariantCulture) + "|" + item.Player + "|" + item.Seq + ";" + item.Event.Serialize();
                            foreach (Peer peer in Peers.Values) if (!peer.Gone) SendTo(peer, msg);
                        }
                    }
                    string commit = "COMMIT|" + b.ToString(CultureInfo.InvariantCulture);
                    foreach (Peer peer in Peers.Values) if (!peer.Gone) SendTo(peer, commit);
                    ClosedBy.Remove(b);
                    _committedUpTo = b;
                }
            }
        }

        // ---------------- local input ----------------

        /// <summary>Schedule a local input (captured at the current boundary) for boundary Ticks + InputDelay.</summary>
        public static void SubmitLocal(InputCapture.InputEvent ev) => SubmitLocal(ev, DeterministicClock.Ticks + InputDelay);

        /// <summary>Schedule a local input for a given boundary (must not be closed yet).</summary>
        /// <summary>Replay playback: a recorded order of any player, applied at its boundary like a network order.</summary>
        public static void AddReplayOrder(long boundary, int player, int seq, InputCapture.InputEvent ev)
        {
            lock (Sync) Add(boundary, player, seq, ev);
        }

        public static void SubmitLocal(InputCapture.InputEvent ev, long boundary)
        {
            if (Replay.Playing) { if (_replayIgnored++ == 0) Log.Info("Lockstep: own orders are ignored while a replay plays"); return; }
            lock (Sync)
            {
                if (boundary <= _closedUpTo) boundary = _closedUpTo + 1;
                ev.Tick = boundary;
                int seq = _localSeq++;
                // The host collects its own input; a client's input comes back through the host, unless the host is gone.
                // Every PC applies the order from the same text (2026-12-03): the host applied its own order as the captured
                // object while everyone else (and every replay) applied the parsed text, so any value the text does not
                // carry exactly made the ordering PC the odd one out. A copy made from the text is the same everywhere.
                string text = ev.Serialize();
                InputCapture.InputEvent same = InputCapture.InputEvent.Parse(text);
                same.Tick = boundary;
                if (IsHost || PeerGone) Add(boundary, LocalPlayer, seq, same);
                if (!IsHost) Broadcast("IN|" + boundary.ToString(CultureInfo.InvariantCulture) + "|" + LocalPlayer + "|" + seq + ";" + text);
            }
        }

        // ---------------- clock integration ----------------

        /// <summary>Test only (ini TestStallInstance2Every, instance 2): every Nth boundary's orders wait one frame, as when its input came late.</summary>
        public static int TestStallEvery;
        private static long _testStalledAt = -1;
        private static long _testStalls;

        /// <summary>
        /// Frame start: apply all input of boundary Ticks once it is committed. <paramref name="beforeOrders"/> runs right
        /// before the first order of the boundary (not when it has none).
        /// </summary>
        public static void ApplyAtFrameStart(Action beforeOrders)
        {
            long k = DeterministicClock.Ticks;
            if (k <= _appliedBoundary || !ReadyFor(k)) return;
            if (TestStallEvery > 0 && k % TestStallEvery == 0 && _testStalledAt != k)
            {
                // The boundary is here, but this frame runs as if it were not: queue, frame start, no orders, no tick.
                _testStalledAt = k;
                if (++_testStalls % 100 == 1) Log.Info("TestStallInstance2Every: boundary " + k + " waits one frame (" + _testStalls + " so far)");
                return;
            }
            List<(int Player, int Seq, InputCapture.InputEvent Event)> list;
            lock (Sync)
            {
                Inputs.TryGetValue(k, out list);
                Inputs.Remove(k);
                _appliedBoundary = k;
            }
            // Live desync correction: the host takes, a client applies the state for this boundary (between two ticks, before its orders).
            LiveFix.AtBoundary(k);
            if (list == null) return;
            beforeOrders?.Invoke();
            // Orders read DXEntity.Position (distribution over the target, path cell, look-at angle): put every dynamic
            // entity on its deterministic position first, on screen or not.
            DeterministicClock.InterpolateAllPositions(DXGame.Current);
            foreach (var item in list.OrderBy(x => x.Player).ThenBy(x => x.Seq))
            {
                Replay.RecordOrder(k, item.Player, item.Seq, item.Event);
                // Phase C: what an order makes (a building, a queued unit) belongs to that player's settlement.
                int previous = Settlements.Settlements.Swap(Settlements.Settlements.SettlementOfPlayer(item.Player));
                Settlements.Settlements.ApplyingOrder = true;
                InputCapture.OrderPlayer = item.Player;
                try { InputCapture.ApplyNetworkEvent(item.Event, item.Player == LocalPlayer); }
                finally
                {
                    Settlements.Settlements.ApplyingOrder = false;
                    InputCapture.OrderPlayer = 0;
                    Settlements.Settlements.Swap(previous);
                }
            }
        }


        /// <summary>Catch-up: may the clock step once more now (the next boundary applied, or committed so the next frame start applies it)?</summary>
        public static bool NextTickReady()
        {
            long k = DeterministicClock.Ticks;
            return k <= _appliedBoundary || ReadyFor(k);
        }
        private static bool ReadyFor(long boundary)
        {
            if (!_allJoined) return false;
            if (PeerGone) return true; // alone now: only local input
            if (boundary < StartDelay) return true; // initial boundaries are empty for everyone
            if (LiveFix.ClientWaits(boundary)) return false; // the host's correction for this boundary has not arrived yet
            lock (Sync) return boundary <= _committedUpTo;
        }

        /// <summary>
        /// Called by the clock before stepping from Ticks to Ticks+1: allowed only after boundary Ticks has been applied.
        /// Closing our own boundary Ticks + InputDelay happens here too.
        /// </summary>
        public static bool CanStep()
        {
            long k = DeterministicClock.Ticks;
            if (_appliedBoundary < k)
            {
                StalledFrames++;
                if (!Stall.IsRunning) Stall.Restart();
                return false;
            }
            Stall.Reset();
            bool closedNew = false;
            lock (Sync)
            {
                long close = k + InputDelay;
                if (close > _closedUpTo)
                {
                    if (!IsHost)
                        for (long b = _closedUpTo + 1; b <= close; b++) Broadcast("CLOSE|" + b.ToString(CultureInfo.InvariantCulture));
                    _closedUpTo = close;
                    closedNew = true;
                }
            }
            if (closedNew && IsHost) TryCommit();
            return true;
        }

        // ---------------- connection status ----------------

        /// <summary>
        /// Every player of this game with their connection, as known here. Host: measured itself (round trip to each
        /// client; how far each client's closed input is behind its own). Client: its own round trip to the host, and
        /// the host's LAG report for the other clients. Players who left are listed as gone.
        /// </summary>
        public static List<PlayerStatus> Status()
        {
            var list = new List<PlayerStatus>();
            lock (Sync)
            {
                var players = new SortedSet<int>(_activePlayers);
                foreach (Peer peer in Peers.Values) players.Add(peer.Player);
                foreach (int n in ReportedLag.Keys) players.Add(n);
                if (LocalPlayer > 0) players.Add(LocalPlayer);
                foreach (int n in players)
                {
                    var s = new PlayerStatus { Player = n, Local = n == LocalPlayer, Gone = !_activePlayers.Contains(n) };
                    if (IsHost)
                    {
                        if (Peers.TryGetValue(n, out Peer peer))
                        {
                            s.RttMs = peer.RttMs;
                            s.BehindTicks = Math.Max(0, _closedUpTo - peer.ClosedUpTo);
                            // The next boundary to commit needs this player's CLOSE, and it has not come.
                            s.Missing = !peer.Gone && peer.ClosedUpTo <= _committedUpTo && _committedUpTo < _closedUpTo;
                            s.SilentMs = peer.SinceReceived.Elapsed.TotalMilliseconds;
                        }
                    }
                    else if (n == 1)
                    {
                        if (Peers.TryGetValue(1, out Peer host)) s.RttMs = host.RttMs;
                    }
                    else if (ReportedLag.TryGetValue(n, out var lag))
                    {
                        s.RttMs = lag.Rtt;
                        s.BehindTicks = lag.Behind;
                        s.Missing = lag.Missing;
                    }
                    list.Add(s);
                }
            }
            return list;
        }

        // ---------------- state hash ----------------

        /// <summary>End of a logic tick (logic thread): exchange a state hash every HashInterval ticks.</summary>
        public static void OnTickEnd(long tick)
        {
            if (!Active || tick % HashInterval != 0) return;
            bool exchange = !PeerGone, replay = Replay.WantsHashes; // a replay records or verifies its hashes, also alone
            if (!exchange && !replay) return;
            if (exchange && tick % (HashInterval * 10) == 0 && Settlements.Settlements.Active)
            {
                Log.Info("Economy at tick " + tick + ": " + Settlements.Economy.Describe());
                Log.Info("Energy at tick " + tick + ": " + Settlements.EnergyGrids.Describe());
                Settlements.Economy.LogResearchCheck();
            }
            var detail = new HashDetail();
            ulong h = ComputeStateHash(detail);
            KeepDetail(tick, detail);
            if (replay) Replay.OnHash(tick, h, detail.Header ?? "", TemplateSummary(detail));
            Determinism.ReplayFeed.OnHash(tick, h.ToString("x16"));
            if (!exchange) return;
            List<int> compareWith;
            lock (Sync)
            {
                LocalHashes[tick] = h;
                compareWith = IsHost ? Peers.Keys.ToList() : new List<int> { 1 };
                foreach (int player in compareWith) CompareHash(tick, player);
                LocalHashes.Keys.Where(t => t < tick - HashInterval * 20).ToList().ForEach(t => LocalHashes.Remove(t));
            }
            Broadcast("HASH|" + tick.ToString(CultureInfo.InvariantCulture) + "|" + h.ToString("x16"));
        }

        /// <summary>
        /// The end of the DESYNC log line: what happens now. Only the host knows its LiveDesyncFix: a client sends its rows
        /// and waits for the host's answer (a live correction or the reload).
        /// </summary>
        private static string DesyncWhatNext(LiveFix.Verdict live)
        {
            if (IsHost)
                switch (live)
                {
                    case LiveFix.Verdict.NewEpisode: return "; live correction starts";
                    case LiveFix.Verdict.Retry: return "; the live correction did not hold: LIVE FIX RETRY (once)";
                    case LiveFix.Verdict.Ongoing: return "; live correction running (or given up: the reload follows)";
                    default: return LiveFix.Enabled ? "; the full reload follows" : "; live correction off (LiveDesyncFix=false): the full reload follows";
                }
            switch (live)
            {
                case LiveFix.Verdict.NewEpisode: return "; our hash rows go to the host, waiting for the host (a live correction, or a reload)";
                case LiveFix.Verdict.Retry: return "; the live correction did not hold here, waiting for the host (one more live correction, or a reload)";
                case LiveFix.Verdict.Ongoing: return "; waiting for the host";
                default: return "; waiting for the host (a reload)";
            }
        }

        private static void CompareHash(long tick, int player)
        {
            if (!LocalHashes.TryGetValue(tick, out ulong a) || !RemoteHashes.TryGetValue((tick, player), out ulong b)) return;
            RemoteHashes.Remove((tick, player));
            if (a != b)
            {
                Desyncs++;
                LogShipper.OnDesync();
                // Live desync correction (2026-12-04): the host corrects the differing state while the game runs; the full
                // reload stays the fallback. The desync stays loud either way: the log line, the files, the message.
                LiveFix.Verdict live = LiveFix.OnMismatch(tick, player);
                bool started = live == LiveFix.Verdict.NewEpisode || live == LiveFix.Verdict.Retry;
                if (Desyncs <= 3 || started) { long t = tick; ThreadPool.QueueUserWorkItem(_ => WriteDetail(t)); }
                if (Desyncs <= 5 || started)
                    Log.Error("Lockstep: DESYNC at tick " + tick + " with player " + player + " (local " + a.ToString("x16") + ", player " + player + " " + b.ToString("x16") + ")"
                              + DesyncWhatNext(live));
                long t2 = tick; int who = player;
                if (live == LiveFix.Verdict.NewEpisode) Session.Post(() => Session.ShowLiveFix(t2, who)); // loud: on screen too
                else if (live == LiveFix.Verdict.Retry && IsHost) Session.Post(() => Session.LiveFixNote(who, false, "게임 중 보정이 유지되지 않아 한 번 더 시도합니다"));
                else if (live == LiveFix.Verdict.NotHandled && !_desyncShown)
                {
                    _desyncShown = true;
                    Session.Post(() => Session.ShowDesync(t2, who)); // loud: on screen too (the host's automatic reload starts there)
                }
            }
            else
            {
                LiveFix.OnMatch(tick, player);
                if (tick % (HashInterval * 10) == 0)
                    Log.Info("Lockstep: in sync with player " + player + " at tick " + tick
                             + (Settlements.Settlements.Active ? " (owners " + Settlements.Settlements.Summary() + ")" : ""));
            }
        }

        /// <summary>Same state hash as the recorder (entities with CLife: template, position, angle, life) plus the seeded draw counters.</summary>
        private static ulong ComputeStateHash(HashDetail detail = null)
        {
            // The seeded draw counters catch divergence in entities outside this hash (no CLife, e.g. pickable items)
            // and in IDs at once, not only when it reaches a unit (2026-11-29: invisible for 277 ticks).
            ulong sum = Mix(Mix(Mix(Mix(14695981039346656037UL, (uint)SimRandom.IdCalls), (uint)SimRandom.RandomCalls),
                (uint)SimRandom.SceneCalls), (uint)SimRandom.BehaviourCalls);
            // The colony's resources and every entity's command and order queue: a cancelled or extra training changed
            // only these, and the desync showed up ~30 ticks later when the unit appeared (2026-11-29: tick 3663 -> 3690).
            ZX.ZXLevelState colony = ZX.ZXLevelState.get_Current();
            if (colony != null)
                foreach (int v in new[] { colony.Wood, colony.Stone, colony.Iron, colony.Oil, colony.Gold, colony._Colonists })
                    sum = Mix(sum, (uint)v);
            foreach (int v in Settlements.Economy.HashValues()) sum = Mix(sum, (uint)v); // phase C: every settlement's stock
            foreach (int fallen in Settlements.Defeat.FallenList) sum = Mix(sum, 0xFA11u + (uint)fallen);
            if (detail != null)
            {
                detail.Header = "draws ids=" + SimRandom.IdCalls + " random=" + SimRandom.RandomCalls + " scene=" + SimRandom.SceneCalls
                                + " behaviour=" + SimRandom.BehaviourCalls + (colony == null ? "" : " | wood=" + colony.Wood + " stone=" + colony.Stone
                                + " iron=" + colony.Iron + " oil=" + colony.Oil + " gold=" + colony.Gold + " colonists=" + colony._Colonists);
                // For the live correction: what the hash took besides the entities, as values.
                detail.Live = new LiveFix.Header
                {
                    Draws = new[] { SimRandom.IdCalls, SimRandom.RandomCalls, SimRandom.SceneCalls, SimRandom.BehaviourCalls },
                    Econ = Settlements.Economy.LiveFixCapture(),
                    EconRest = Settlements.Economy.LiveFixRestHash(),
                    Fallen = Settlements.Defeat.FallenList.Aggregate(17UL, (acc, s) => acc * 31 + (ulong)s),
                };
            }
            // Speed (2026-12-02): every entity's part on all cores (a sum, so the order does not matter), and the
            // desync-file rows as raw values: on a 512 map at nightmare the text of ~60,000 rows every 30 ticks was a
            // spike of tens of milliseconds, and it is only read after a desync.
            List<DXEntity> list = DXGame.Current.Entities.ToList();
            int n = list.Count;
            if (_hashParts.Length < n) _hashParts = new ulong[n * 2];
            ulong[] parts = _hashParts;
            HashRow[] rows = detail?.Take(n);
            Action<int> part = i =>
            {
                parts[i] = 0;
                if (rows != null) rows[i].Name = null;
                DXEntity e = list[i];
                if (e == null || e.Disposed || e.GetType() == typeof(DXEntity)) return; // plain decoration has no life (speed)
                CLife life = e.GetComponent<CLife>();
                if (life == null) return;
                string name = e.Template?.Name ?? e.GetType().Name;
                ulong h = 14695981039346656037UL;
                foreach (char c in name) { h ^= c; h *= 1099511628211UL; }
                PointF p = e.Position;
                float angle = e.Angle;
                int lifeValue = life.Life;
                h = Mix(h, FloatBits(p.X));
                h = Mix(h, FloatBits(p.Y));
                h = Mix(h, FloatBits(angle));
                h = Mix(h, (uint)lifeValue);
                CCommandable commandable = e.GetComponent<CCommandable>();
                ZX.Commands.ZXCommand command = null;
                int queued = 0;
                if (commandable != null)
                {
                    command = commandable.get_Command();
                    queued = commandable.OrdersQueued?.Count ?? 0;
                    h = Mix(h, (uint)(command?.ID ?? -1));
                    h = Mix(h, (uint)queued);
                }
                int owner = Settlements.Settlements.OwnerOf(e);
                if (owner != 0) h = Mix(h, (uint)owner);
                ulong z = h;
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                parts[i] = z ^ (z >> 31);
                if (rows != null)
                {
                    // Live correction: what it cannot correct (type, command, order queue, settlement) in one number.
                    ulong sig = 14695981039346656037UL;
                    foreach (char c in name) { sig ^= c; sig *= 1099511628211UL; }
                    sig = Mix(Mix(Mix(Mix(sig, commandable != null ? 1u : 0u), (uint)(command?.ID ?? -1)), (uint)queued), (uint)owner);
                    rows[i] = new HashRow
                    {
                        Id = e.ID, Name = name, P = p, Angle = angle, Life = lifeValue, HasCommandable = commandable != null,
                        Command = command?.GetType().Name, Queue = queued, Owner = owner, Part = parts[i], Sig = (uint)(sig ^ (sig >> 32)),
                    };
                }
            };
            if (Determinism.ParallelZombies.Enabled && n >= 4096) Determinism.ParallelZombies.For(n, part);
            else for (int i = 0; i < n; i++) part(i);
            for (int i = 0; i < n; i++) sum += parts[i];
            return sum;
        }

        private static ulong[] _hashParts = new ulong[0];

        /// <summary>Per entity type: "Name=count:hash;..." (sorted), from the hash just computed (replay verification).</summary>
        private static string TemplateSummary(HashDetail detail)
        {
            var per = new SortedDictionary<string, (int Count, ulong Sum)>(StringComparer.Ordinal);
            ulong[] parts = _hashParts;
            for (int i = 0; i < detail.Count && i < parts.Length; i++)
            {
                string name = detail.Rows[i].Name;
                if (name == null) continue;
                per.TryGetValue(name, out var v);
                per[name] = (v.Count + 1, v.Sum + parts[i]);
            }
            return string.Join(";", per.Select(kv => kv.Key + "=" + kv.Value.Count + ":" + kv.Value.Sum.ToString("x16")));
        }

        /// <summary>Replay verification: write this tick's rows now (the same file as a lockstep desync).</summary>
        public static void WriteDetailNow(long tick) => System.Threading.ThreadPool.QueueUserWorkItem(_ => WriteDetail(tick));

        /// <summary>One entity's part of the state hash, as raw values; made into text only for a desync file.</summary>
        private struct HashRow
        {
            public ulong Id;
            public string Name;
            public PointF P;
            public float Angle;
            public int Life;
            public bool HasCommandable;
            public string Command;
            public int Queue;
            public int Owner;
            public ulong Part; // this entity's part of the hash (live correction: which entities differ)
            public uint Sig;   // type, command, queue and settlement only (live correction: can it be corrected)

            public string Text() =>
                Id + " " + Name + " pos " + P.X.ToString("R", CultureInfo.InvariantCulture) + "," + P.Y.ToString("R", CultureInfo.InvariantCulture)
                + " angle " + Angle.ToString("R", CultureInfo.InvariantCulture) + " life " + Life
                + (HasCommandable ? " command " + (Command ?? "-") + " queue " + Queue : "") + (Owner != 0 ? " settlement " + Owner : "");
        }

        // ---------------- desync details ----------------

        /// <summary>What went into the state hash of a tick, kept for the last hashes: written to a file on a desync.</summary>
        private sealed class HashDetail
        {
            public string Header;
            public LiveFix.Header Live;
            public HashRow[] Rows;
            public int Count;

            /// <summary>Room for <paramref name="n"/> rows (an array of an older detail when one is free).</summary>
            public HashRow[] Take(int n)
            {
                lock (RowPool) Rows = RowPool.Count > 0 && RowPool.Peek().Length >= n ? RowPool.Pop() : null;
                if (Rows == null) Rows = new HashRow[n + n / 4];
                Count = n;
                return Rows;
            }

            public IEnumerable<string> Lines()
            {
                for (int i = 0; i < Count; i++) if (Rows[i].Name != null) yield return Rows[i].Text();
            }
        }

        private static readonly Stack<HashRow[]> RowPool = new Stack<HashRow[]>();

        private static readonly Dictionary<long, HashDetail> Details = new Dictionary<long, HashDetail>();
        private static int _detailFiles;

        private static void KeepDetail(long tick, HashDetail d)
        {
            lock (Details)
            {
                Details[tick] = d;
                // The last few hashes only (a remote hash arrives within a second or two): each holds a row per entity.
                foreach (long old in Details.Keys.Where(t => t < tick - HashInterval * 4).ToList())
                {
                    HashRow[] rows = Details[old].Rows;
                    Details.Remove(old);
                    if (rows != null) lock (RowPool) if (RowPool.Count < 6) RowPool.Push(rows);
                }
            }
        }

        // ---------------- live desync correction (LiveFix) ----------------

        /// <summary>A copy of the hash rows of <paramref name="tick"/> (entity ID order) and the hash's other values, while still kept.</summary>
        internal static bool TryGetLiveRows(long tick, out LiveFix.Row[] rows, out LiveFix.Header header)
        {
            rows = null;
            header = null;
            lock (Details)
            {
                if (!Details.TryGetValue(tick, out HashDetail d) || d.Rows == null || d.Live == null) return false;
                var list = new List<LiveFix.Row>(d.Count);
                for (int i = 0; i < d.Count; i++)
                    if (d.Rows[i].Name != null) list.Add(new LiveFix.Row { Id = d.Rows[i].Id, Part = d.Rows[i].Part, Sig = d.Rows[i].Sig });
                list.Sort((x, y) => x.Id.CompareTo(y.Id));
                rows = list.ToArray();
                header = d.Live;
                return true;
            }
        }

        /// <summary>A message to one player's link (the host to a client, a client to the host). Any thread.</summary>
        internal static void SendToPlayer(int player, string message)
        {
            Peer peer;
            lock (Sync) Peers.TryGetValue(player, out peer);
            SendTo(peer, message);
        }

        /// <summary>
        /// Host: pick the first boundary not committed yet for a live correction of <paramref name="player"/> and tell them
        /// (LFAT) before that boundary's COMMIT can go out (same lock, same ordered link): the client then waits at that
        /// boundary for the host's state. -1 when the player is gone.
        /// </summary>
        internal static long ScheduleLiveFix(int player, long hashTick)
        {
            lock (Sync)
            {
                if (!Peers.TryGetValue(player, out Peer peer) || peer.Gone) return -1;
                long b = Math.Max(_closedUpTo, _committedUpTo) + 1;
                SendTo(peer, "LFAT|" + b.ToString(CultureInfo.InvariantCulture) + "|" + hashTick.ToString(CultureInfo.InvariantCulture));
                return b;
            }
        }

        /// <summary>On a desync: the hash parts of that tick into runs/desync-tick-pN.txt (compare the files of two players).</summary>
        private static void WriteDetail(long tick)
        {
            try
            {
                HashDetail d;
                lock (Details) { if (!Details.TryGetValue(tick, out d) || _detailFiles >= 8) return; _detailFiles++; }
                string dir = System.IO.Path.Combine(ModEntry.DataPath, "runs");
                System.IO.Directory.CreateDirectory(dir);
                string file = System.IO.Path.Combine(dir, "desync-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-tick" + tick + "-p" + LocalPlayer + ".txt");
                System.IO.File.WriteAllLines(file, new[] { d.Header }.Concat(d.Lines().OrderBy(r => r, StringComparer.Ordinal)));
                Log.Info("Lockstep: state hash parts of tick " + tick + " written to " + file);
                if (!IsHost) LogShipper.NoteDesyncFile(file); // goes to the host with this client's recording
            }
            catch (Exception ex) { Log.Error("Lockstep: could not write the desync details", ex); }
        }
        /// <summary>The float's bits, as BitConverter.ToUInt32(GetBytes(f)) but without an array per value (speed, 2026-12-03).</summary>
        private static uint FloatBits(float f) => new FloatUnion { F = f }.U;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatUnion
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public float F;
            [System.Runtime.InteropServices.FieldOffset(0)] public uint U;
        }

        private static ulong Mix(ulong h, uint v)
        {
            for (int i = 0; i < 4; i++) { h ^= (byte)(v >> (i * 8)); h *= 1099511628211UL; }
            return h;
        }

        // ---------------- TCP transport ----------------

        /// <summary>One TCP connection: a text line per message, read on its own thread.</summary>
        internal sealed class TcpLink : ILink
        {
            private readonly TcpClient _client;
            private readonly StreamWriter _writer;
            private readonly object _writeLock = new object();
            private readonly string _remote;

            public TcpLink(TcpClient client, Action<string> onMessage, Action<string> onClosed)
            {
                _client = client;
                _remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
                NetworkStream stream = client.GetStream();
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                var reader = new StreamReader(stream, new UTF8Encoding(false));
                var t = new Thread(() =>
                {
                    string reason;
                    try
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null) onMessage(line);
                        reason = "connection closed by " + _remote;
                    }
                    catch (Exception ex)
                    {
                        reason = "connection to " + _remote + " lost: " + ex.Message; // ignored after Stop (we closed it)
                    }
                    // Once, and never out of this thread: an exception thrown here (a handler failing on an old game's link)
                    // would end the whole game process, and a handler that threw inside the loop ran a second time from the catch.
                    try { onClosed(reason); }
                    catch (Exception ex) { Log.Error("Lockstep: close handler of " + _remote + " failed", ex); }
                }) { IsBackground = true, Name = "TABMultiplayer net reader" };
                t.Start();
            }

            public void Send(string line)
            {
                lock (_writeLock) _writer.WriteLine(line); // an IOException means the connection is gone (caller handles it)
            }

            public void Close() => _client.Close();

            public override string ToString() => "TCP " + _remote;
        }
    }
}
