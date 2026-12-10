using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Finding lobbies on the local network. A hosting player answers on UDP <see cref="Port"/>; a searching player
    /// broadcasts a question and collects the answers for a moment.
    ///   question: TABMP?|1
    ///   answer:   TABMP!|1|name|tcpPort|players|maxPlayers|build|phase|save|locked(0/1)|mode|start|rules
    /// The responder listens in the same scope as the lobby: the whole network (LAN/IP hosting) or only this PC (tests
    /// with several windows; the searcher also asks 127.0.0.1, because a broadcast does not reach the own PC's loopback).
    /// </summary>
    internal static class LanDiscovery
    {
        public const int Port = 27751;
        private const string Question = "TABMP?|1";

        public sealed class Game
        {
            public string Address = "";
            public int TcpPort;
            public string Name = "";
            public int Players;
            public int MaxPlayers;
            public string Build = "";
            public string Phase = "";
            public string Save = "", Mode = "", Start = "", Rules = "";
            public bool Locked;

            public bool SameBuild => Build == BuildInfo.Id;
            public bool Joinable => SameBuild && Phase == "Lobby" && Players < MaxPlayers;

            public override string ToString() =>
                Name + " @ " + Address + ":" + TcpPort + " (" + Players + "/" + MaxPlayers + ", " + Phase + ", build " + Build + ", save '" + Save + "')";
        }

        // ---------------- host: answer questions ----------------

        private static UdpClient _responder;
        private static int _generation;

        public static void StartResponder(bool bindAll)
        {
            StopResponder();
            int gen = ++_generation;
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(bindAll ? IPAddress.Any : IPAddress.Loopback, Port));
                IgnoreConnectionReset(udp);
                _responder = udp;
            }
            catch (Exception ex)
            {
                Log.Error("LAN: could not listen on UDP port " + Port + " (other players on the network will not see this lobby)", ex);
                return;
            }
            new Thread(() =>
            {
                while (gen == _generation)
                {
                    try
                    {
                        var from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data = _responder.Receive(ref from);
                        if (Encoding.UTF8.GetString(data) != Question) continue;
                        byte[] answer = Encoding.UTF8.GetBytes(Session.LanAnswer());
                        _responder.Send(answer, answer.Length, from);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // an earlier answer found nobody listening any more (the searcher had stopped): keep answering
                    }
                    catch (Exception ex)
                    {
                        if (gen == _generation) Log.Error("LAN: responder failed", ex);
                        return;
                    }
                }
            }) { IsBackground = true, Name = "TABMultiplayer LAN responder" }.Start();
            Log.Info("LAN: answering lobby searches on UDP " + (bindAll ? "*" : "127.0.0.1") + ":" + Port);
        }

        /// <summary>
        /// Windows reports an ICMP "port unreachable" for an earlier UDP send as an error on the NEXT receive
        /// (WSAECONNRESET). Seen 2026-11-29: the responder's answer reached a searcher that had already closed, the
        /// next Receive threw, and the responder thread ended, so the lobby no longer showed up in LAN searches.
        /// SIO_UDP_CONNRESET = false switches that report off.
        /// </summary>
        private static void IgnoreConnectionReset(UdpClient udp)
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); }
            catch { } // not on this platform: the catch in the responder loop still keeps it alive
        }

        public static void StopResponder()
        {
            _generation++;
            try { _responder?.Close(); } catch { }
            _responder = null;
        }

        // ---------------- searching ----------------

        /// <summary>Search for <paramref name="milliseconds"/> and return the lobbies that answered (blocking; use a thread).</summary>
        public static List<Game> Search(int milliseconds = 1500)
        {
            var found = new Dictionary<string, Game>();
            try
            {
                using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
                {
                    udp.EnableBroadcast = true;
                    IgnoreConnectionReset(udp);
                    byte[] q = Encoding.UTF8.GetBytes(Question);
                    foreach (IPAddress target in Targets())
                    {
                        try { udp.Send(q, q.Length, new IPEndPoint(target, Port)); }
                        catch (Exception ex) { Log.Info("LAN: could not ask " + target + ": " + ex.Message); }
                    }
                    var watch = Stopwatch.StartNew();
                    while (watch.ElapsedMilliseconds < milliseconds)
                    {
                        udp.Client.ReceiveTimeout = Math.Max(1, milliseconds - (int)watch.ElapsedMilliseconds);
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data;
                        try { data = udp.Receive(ref from); }
                        catch (SocketException) { break; } // timeout
                        Game g = Parse(Encoding.UTF8.GetString(data), from.Address);
                        if (g != null) found[g.Address + ":" + g.TcpPort] = g;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("LAN: search failed", ex);
            }
            List<Game> list = found.Values.OrderBy(g => g.Name).ToList();
            Log.Info("LAN: found " + list.Count + " lobby/lobbies" + (list.Count > 0 ? ": " + string.Join("; ", list) : ""));
            return list;
        }

        /// <summary>Search on a background thread; <paramref name="done"/> runs on the main thread.</summary>
        public static void SearchAsync(Action<List<Game>> done, int milliseconds = 1500)
        {
            new Thread(() =>
            {
                List<Game> result = Search(milliseconds);
                Session.Post(() => done(result));
            }) { IsBackground = true, Name = "TABMultiplayer LAN search" }.Start();
        }

        /// <summary>The general broadcast, each network's own broadcast address, and this PC.</summary>
        private static IEnumerable<IPAddress> Targets()
        {
            var targets = new List<IPAddress> { IPAddress.Broadcast, IPAddress.Loopback };
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (UnicastIPAddressInformation ip in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily != AddressFamily.InterNetwork || ip.IPv4Mask == null || IPAddress.IsLoopback(ip.Address)) continue;
                        byte[] a = ip.Address.GetAddressBytes(), m = ip.IPv4Mask.GetAddressBytes();
                        var b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                        targets.Add(new IPAddress(b));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Info("LAN: could not list network interfaces: " + ex.Message);
            }
            return targets.Distinct();
        }

        private static Game Parse(string answer, IPAddress from)
        {
            string[] p = answer.Split('|');
            if (p.Length < 9 || p[0] != "THGR!") return null;
            int I(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
            return new Game
            {
                Address = from.ToString(),
                Name = p[2],
                TcpPort = I(p[3]),
                Players = I(p[4]),
                MaxPlayers = I(p[5]),
                Build = p[6],
                Phase = p[7],
                Save = p[8],
                Locked = p.Length > 9 && p[9] == "1",
                Mode = p.Length > 10 ? p[10] : "",
                Start = p.Length > 11 ? p[11] : "",
                Rules = p.Length > 12 ? p[12] : "",
            };
        }
    }
}
