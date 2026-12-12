using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using DXVision;
using TABMultiplayer.Determinism;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Live desync correction (user, 2026-12-04: "de live-correctie van de desync ... Dat moeten wij ook hebben!"; idea from
    /// Tanaille's TABMP repair). After a state-hash mismatch the host corrects the client's differing state while the game
    /// runs, instead of reloading everyone. The full reload (Session.Resync) stays the fallback for everything this cannot
    /// make equal. Per client, one "episode":
    ///  1. Both see the mismatch at hash tick T. The client sends its hash rows of T in 4096 groups (LFB: one sum per group
    ///     of entities, plus the hash's other values: draw counters, economy numbers, what the economy cannot copy).
    ///  2. The host compares them with its own rows of T and asks for the rows of the differing groups (LFQ); the client
    ///     sends them (LFR: per entity ID its hash part and a "signature" of type, command, order queue and settlement).
    ///  3. The host finds the differing entities. Gives up (full reload) when an entity exists on one PC only, its type,
    ///     command, orders or settlement differ, research/mayors/defeats differ, or there are too many.
    ///  4. The host picks the first boundary B that is not committed yet and tells the client (LFAT) before B's COMMIT. At
    ///     boundary B (main thread, between two ticks, before B's orders: Lockstep.ApplyAtFrameStart) the host takes its
    ///     state of those entities, its economy numbers and its random generators, and sends them (LFD). The client waits at
    ///     B until they are there (Lockstep.ReadyFor), applies them at the same point, and reports (LFA).
    ///  5. Both compare the next state hash after B (tick V, the next multiple of 30). Equal: verified (LFV), no reload.
    ///     Still different: once per episode a second correction starts from the mismatch at V (2026-12-04: entities whose
    ///     rows matched at T can differ in hidden state, such as an idle zombie's look-around, and show up only at V; their
    ///     rows differ now): "LIVE FIX RETRY", steps 1-5 again. Still different after that, or a problem, or 20 s without
    ///     an end: the host gives up (LFX) and reloads everyone, as before.
    /// The host alone decides (its ini LiveDesyncFix); a client always takes part. The desync stays visible: the DESYNC log
    /// line, the runs\desync-... files and the on-screen message are written as before.
    /// Threads: messages arrive on network threads, the hash compare on the logic or a network thread (inside Lockstep's
    /// lock), the state is taken and applied on the main thread between two ticks. Lock order: Lockstep's lock, then Gate;
    /// never call into Lockstep while holding Gate.
    /// </summary>
    internal static class LiveFix
    {
        /// <summary>ini LiveDesyncFix (default on; the host's decides).</summary>
        public static volatile bool Enabled = true;

        private const int Buckets = 4096;
        private const int MaxBuckets = 512;        // more differing groups: a reload is the better answer
        private const int MaxEntities = 2000;      // more differing entities: idem
        private const int MaxMessageChars = 700 * 1024; // a Steam reliable packet carries 1 MB at most
        private const double EpisodeTimeoutSec = 20;
        private const long FixWindowTicks = 3600;  // a 4th desync within 2 minutes of 3 live corrections: reload (they do not hold)
        private const int MaxFixesInWindow = 3;
        private const int HashInterval = 30;

        private const int MaxAttempts = 2;         // a correction whose verification fails is retried once, then the reload

        /// <summary>Retry: the verification of a correction failed and a second correction starts (host), or may (client).</summary>
        public enum Verdict { NotHandled, NewEpisode, Ongoing, Retry }

        /// <summary>One entity's part of a state hash.</summary>
        public struct Row
        {
            public ulong Id;
            public ulong Part;
            public uint Sig;
        }

        /// <summary>What the state hash took besides the entities.</summary>
        public sealed class Header
        {
            public long[] Draws = new long[4];
            public int[] Econ = new int[0];
            public ulong EconRest;
            public ulong Fallen;

            public void Write(BinaryWriter w)
            {
                w.Write(Draws.Length); foreach (long d in Draws) w.Write(d);
                w.Write(Econ.Length); foreach (int v in Econ) w.Write(v);
                w.Write(EconRest);
                w.Write(Fallen);
            }

            public static Header Read(BinaryReader r)
            {
                var h = new Header();
                h.Draws = new long[r.ReadInt32()];
                for (int i = 0; i < h.Draws.Length; i++) h.Draws[i] = r.ReadInt64();
                h.Econ = new int[r.ReadInt32()];
                for (int i = 0; i < h.Econ.Length; i++) h.Econ[i] = r.ReadInt32();
                h.EconRest = r.ReadUInt64();
                h.Fallen = r.ReadUInt64();
                return h;
            }
        }

        private enum Stage { WaitBuckets, WaitRows, Scheduling, Scheduled, Verifying }

        /// <summary>Host: one correction of one client.</summary>
        private sealed class Episode
        {
            public int Player;
            public long T;
            public long FirstT;            // the desync that started the first attempt (T of attempt 1)
            public int Attempt = 1;        // 2: the retry after a failed verification
            public Stage Stage;
            public Row[] Mine;
            public Header MyHeader;
            public HashSet<int> DiffBuckets = new HashSet<int>();
            public List<ulong> Ids = new List<ulong>();
            public string Notes = "";
            public long B = -1, Verify = -1;
            public bool Applied;           // the client reported LFA ok
            public string AppliedText = "";
            public readonly Stopwatch Age = Stopwatch.StartNew();
        }

        private static readonly object Gate = new object();

        // host
        private static readonly Dictionary<int, Episode> Episodes = new Dictionary<int, Episode>();
        private static readonly Dictionary<(int Player, long Tick), string> EarlyBuckets = new Dictionary<(int, long), string>();
        private static readonly Dictionary<int, List<long>> LastFixedAt = new Dictionary<int, List<long>>(); // player -> ticks of verified corrections
        private static bool _gaveUp;   // a reload is coming: further mismatches of this game are quiet
        private static int _fixes, _failures;

        // client
        private static long _cT = -1;            // hash tick of the client's running episode (-1: none)
        private static Row[] _cRows;
        private static readonly Stopwatch CAge = new Stopwatch();
        private static long _cB = -1;            // the boundary the host's state is applied at (-1: none)
        private static byte[] _cData;            // the host's state (empty: cancelled)
        private static volatile bool _cWaiting;  // _cB set and _cData not here yet
        private static long _cVerify = -1;
        private static bool _cGaveUp;            // the host gave up: it reloads the game

        public static int Fixes => _fixes;

        /// <summary>Lockstep.Reset: a new game (also after a reload).</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                Episodes.Clear();
                EarlyBuckets.Clear();
                LastFixedAt.Clear();
                _gaveUp = false;
                _cT = -1; _cRows = null; CAge.Reset();
                _cB = -1; _cData = null; _cWaiting = false; _cVerify = -1; _cGaveUp = false;
                _cAppliedFixes = 0;
            }
        }

        // ================= hash compare (inside Lockstep's lock) =================

        /// <summary>A state-hash mismatch at <paramref name="tick"/> with <paramref name="player"/> (host: a client; client: the host).</summary>
        public static Verdict OnMismatch(long tick, int player)
        {
            try
            {
                return Lockstep.IsHost ? HostMismatch(tick, player) : ClientMismatch(tick);
            }
            catch (Exception ex)
            {
                Log.Error("LiveFix: mismatch handling failed", ex);
                return Verdict.NotHandled;
            }
        }

        /// <summary>The state hashes of <paramref name="tick"/> are equal with <paramref name="player"/>.</summary>
        public static void OnMatch(long tick, int player)
        {
            Episode done = null;
            lock (Gate)
            {
                if (Lockstep.IsHost)
                {
                    if (Episodes.TryGetValue(player, out Episode ep) && ep.Stage == Stage.Verifying && ep.Verify >= 0 && tick >= ep.Verify)
                    {
                        Episodes.Remove(player);
                        if (!LastFixedAt.TryGetValue(player, out List<long> fixedAt)) LastFixedAt[player] = fixedAt = new List<long>();
                        fixedAt.Add(tick);
                        _fixes++;
                        done = ep;
                    }
                }
                else if (_cVerify >= 0 && tick >= _cVerify)
                {
                    Log.Info("Lockstep: LIVE FIX VERIFIED on this PC: the state hash equals the host's again at tick " + tick + " (no reload)");
                    _cVerify = -1;
                    _cT = -1; _cRows = null;
                }
            }
            if (done == null) return;
            string text = "Lockstep: LIVE FIX VERIFIED with player " + done.Player + ": the state hash is equal again at tick " + tick
                          + " (desync at tick " + done.T + (done.Attempt > 1 ? ", retry " + (done.Attempt - 1) + " of the desync at tick " + done.FirstT : "") + ", " + done.Ids.Count + " entities corrected at boundary " + done.B
                          + (done.Notes.Length > 0 ? "; " + done.Notes : "") + (done.AppliedText.Length > 0 ? "; client: " + done.AppliedText : "")
                          + "); no reload, " + _fixes + " live correction(s) this game";
            Log.Info(text);
            ThreadPool.QueueUserWorkItem(_ => Lockstep.SendToPlayer(done.Player, "LFV|" + tick.ToString(CultureInfo.InvariantCulture) + "|ok"));
            int who = done.Player;
            Session.Post(() => Session.LiveFixNote(who, true, "게임을 멈추지 않고 바로잡았습니다"));
        }

        private static Verdict HostMismatch(long tick, int player)
        {
            if (!Enabled) return Verdict.NotHandled;
            string early = null;
            Episode fresh = null;
            string failWhy = null, failShown = null;
            Episode failEp = null;
            bool retry = false;
            lock (Gate)
            {
                if (_gaveUp) return Verdict.Ongoing; // the reload is on its way
                if (Episodes.TryGetValue(player, out Episode ep))
                {
                    if (ep.Stage == Stage.Verifying && ep.Verify >= 0 && tick >= ep.Verify)
                    {
                        // The verification failed. Entities whose hash rows matched at T can still differ in hidden state
                        // (an idle zombie's look-around) and show up only now: one more correction from this mismatch (its
                        // rows now include them), at most MaxAttempts per desync episode; then the full reload.
                        failWhy = "the state hash still differs at tick " + tick + " after the correction at boundary " + ep.B
                                  + (ep.Attempt > 1 ? " (retry " + (ep.Attempt - 1) + " of the desync at tick " + ep.FirstT + ")" : "");
                        failShown = "보정 후에도 틱 " + tick + "의 상태가 여전히 다릅니다"
                                    + (ep.Attempt > 1 ? " (틱 " + ep.FirstT + " 동기화 오류의 재시도 " + (ep.Attempt - 1) + ")" : "");
                        if (ep.Attempt < MaxAttempts && Lockstep.TryGetLiveRows(tick, out Row[] rows2, out Header header2))
                        {
                            fresh = new Episode { Player = player, T = tick, FirstT = ep.FirstT, Attempt = ep.Attempt + 1, Stage = Stage.WaitBuckets, Mine = rows2, MyHeader = header2 };
                            Episodes[player] = fresh;
                            if (EarlyBuckets.TryGetValue((player, tick), out early)) EarlyBuckets.Remove((player, tick));
                            retry = true;
                            Log.Info("Lockstep: LIVE FIX RETRY " + (fresh.Attempt - 1) + " of " + (MaxAttempts - 1) + " with player " + player + ": " + failWhy
                                     + "; a second live correction starts from the mismatch at tick " + tick + " (" + rows2.Length + " entities here), the full reload if it fails too");
                        }
                        else
                        {
                            failEp = ep;
                            if (ep.Attempt < MaxAttempts) failWhy += "; no retry: the hash rows of tick " + tick + " are no longer kept";
                            if (ep.Attempt < MaxAttempts) failShown += ". 틱 " + tick + "의 비교 데이터가 남아 있지 않아 재시도할 수 없습니다";
                        }
                    }
                    else return Verdict.Ongoing;
                }
                else
                {
                    if (!LastFixedAt.TryGetValue(player, out List<long> fixedAt)) LastFixedAt[player] = fixedAt = new List<long>();
                    fixedAt.RemoveAll(t => tick - t >= FixWindowTicks);
                    if (fixedAt.Count >= MaxFixesInWindow)
                    {
                        Log.Info("LiveFix: a new desync with player " + player + " at tick " + tick + " after " + fixedAt.Count
                                 + " live corrections in the last " + FixWindowTicks / 30 + " s: they do not hold, the full reload instead");
                        return Verdict.NotHandled;
                    }
                    if (!Lockstep.TryGetLiveRows(tick, out Row[] mine, out Header header))
                    {
                        Log.Info("LiveFix: the hash rows of tick " + tick + " are no longer kept: the full reload instead");
                        return Verdict.NotHandled;
                    }
                    fresh = new Episode { Player = player, T = tick, FirstT = tick, Stage = Stage.WaitBuckets, Mine = mine, MyHeader = header };
                    Episodes[player] = fresh;
                    if (EarlyBuckets.TryGetValue((player, tick), out early)) EarlyBuckets.Remove((player, tick));
                    Log.Info("Lockstep: LIVE FIX: desync with player " + player + " at tick " + tick + "; waiting for their hash rows ("
                             + mine.Length + " entities here)");
                }
            }
            if (failEp != null)
            {
                Fail(failEp, failWhy, shown: failShown);
                return Verdict.Ongoing;
            }
            if (early != null) { string data = early; ThreadPool.QueueUserWorkItem(_ => Guard(() => OnBuckets(player, tick, data))); }
            return retry ? Verdict.Retry : Verdict.NewEpisode;
        }

        /// <summary>
        /// Client: send our hash rows to the host. The client does not know the host's LiveDesyncFix: the host answers with a
        /// correction (LFAT), or reloads the game. After a correction whose verification failed here, the rows of the new
        /// mismatch go out again at once (the host retries once, or gives up with LFX): Verdict.Retry.
        /// </summary>
        private static Verdict ClientMismatch(long tick)
        {
            Row[] rows;
            Header header;
            bool verifyFailed;
            lock (Gate)
            {
                if (_cGaveUp) return Verdict.Ongoing; // the host reloads the game
                verifyFailed = _cVerify >= 0 && tick >= _cVerify;
                if (!verifyFailed && _cT >= 0 && CAge.Elapsed.TotalSeconds < 60) return Verdict.Ongoing;
                if (!Lockstep.TryGetLiveRows(tick, out rows, out header)) return Verdict.NotHandled;
                _cT = tick;
                _cRows = rows;
                _cVerify = -1;
                CAge.Restart();
            }
            Log.Info("Lockstep: LIVE FIX: desync with the host at tick " + tick + (verifyFailed ? " (the correction did not hold here)" : "")
                     + "; sending our hash rows to the host in groups (" + rows.Length + " entities); the host corrects live or reloads the game");
            ThreadPool.QueueUserWorkItem(_ => Guard(() =>
            {
                ulong[] sums = BucketSums(rows);
                string b64 = Pack(w =>
                {
                    w.Write(tick);
                    header.Write(w);
                    w.Write(sums.Length);
                    foreach (ulong s in sums) w.Write(s);
                });
                Lockstep.SendToPlayer(1, "LFB|" + tick.ToString(CultureInfo.InvariantCulture) + "|" + b64);
            }));
            return verifyFailed ? Verdict.Retry : Verdict.NewEpisode;
        }

        // ================= messages (network threads) =================

        public static void OnMessage(int from, string[] p)
        {
            try
            {
                long n = p.Length > 1 ? long.Parse(p[1], CultureInfo.InvariantCulture) : -1;
                string data = p.Length > 2 ? p[2] : "";
                switch (p[0])
                {
                    case "LFB": if (Lockstep.IsHost) OnBuckets(from, n, data); break;
                    case "LFR": if (Lockstep.IsHost) OnRows(from, n, data); break;
                    case "LFA": if (Lockstep.IsHost) OnApplied(from, n, data, p.Length > 3 ? p[3] : ""); break;
                    case "LFQ": if (!Lockstep.IsHost) OnQuery(n, data); break;
                    case "LFAT":
                        if (Lockstep.IsHost) break;
                        lock (Gate)
                        {
                            _cB = n;
                            _cData = null;
                            _cWaiting = true;
                            _cVerify = (n / HashInterval + 1) * HashInterval;
                        }
                        Log.Info("LiveFix: the host corrects this game's state at boundary " + n + " (desync at tick " + data + "); verified at tick " + ((n / HashInterval + 1) * HashInterval));
                        break;
                    case "LFD":
                        if (Lockstep.IsHost) break;
                        lock (Gate)
                        {
                            if (n != _cB) break;
                            _cData = data == "-" ? new byte[0] : Convert.FromBase64String(data);
                            _cWaiting = false;
                        }
                        Log.Info("LiveFix: the host's state for boundary " + n + " arrived (" + (data == "-" ? "cancelled" : data.Length / 1024 + " KB") + ")");
                        break;
                    case "LFX":
                        if (Lockstep.IsHost) break;
                        lock (Gate)
                        {
                            if (_cWaiting) { _cData = new byte[0]; _cWaiting = false; }
                            _cT = -1; _cRows = null; _cVerify = -1;
                            _cGaveUp = true;
                        }
                        Log.Info("LiveFix: the host gives the live correction up (" + (p.Length > 2 ? string.Join("|", p.Skip(2)) : "") + "); the host reloads the game");
                        break;
                    case "LFV":
                        if (Lockstep.IsHost) break;
                        lock (Gate) { _cT = -1; _cRows = null; }
                        Log.Info("LiveFix: the host confirms the live correction at tick " + n + " (" + data + ")");
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error("LiveFix: bad message " + p[0] + " from player " + from, ex);
                if (Lockstep.IsHost) { Episode ep; lock (Gate) Episodes.TryGetValue(from, out ep); if (ep != null) Fail(ep, "a bad " + p[0] + " message: " + ex.Message, shown: "잘못된 " + p[0] + " 메시지: " + ex.Message); }
            }
        }

        /// <summary>Host: the client's group sums of tick <paramref name="t"/>.</summary>
        private static void OnBuckets(int player, long t, string data)
        {
            Episode ep;
            lock (Gate)
            {
                if (!Episodes.TryGetValue(player, out ep) || ep.T != t || ep.Stage != Stage.WaitBuckets)
                {
                    // Before the host saw the mismatch itself (its own hash of t not computed yet): keep it for then.
                    if (!_gaveUp && Enabled && (ep == null || ep.T < t))
                    {
                        EarlyBuckets[(player, t)] = data;
                        foreach (var k in EarlyBuckets.Keys.Where(k => k.Tick < t - HashInterval * 10).ToList()) EarlyBuckets.Remove(k);
                    }
                    return;
                }
            }
            Header theirs;
            ulong[] sums;
            using (BinaryReader r = Unpack(data))
            {
                long tick = r.ReadInt64();
                theirs = Header.Read(r);
                sums = new ulong[r.ReadInt32()];
                for (int i = 0; i < sums.Length; i++) sums[i] = r.ReadUInt64();
                if (tick != t || sums.Length != Buckets) { Fail(ep, "the client's groups do not fit", shown: "상대 PC의 비교 그룹이 맞지 않습니다"); return; }
            }
            Header mineH = ep.MyHeader;
            if (theirs.EconRest != mineH.EconRest) { Fail(ep, "research, mayors or other one-time commands differ (not corrected live)", shown: "연구, 시장 또는 다른 일회성 명령이 다릅니다 (게임 중에 바로잡을 수 없음)"); return; }
            if (theirs.Fallen != mineH.Fallen) { Fail(ep, "a different set of fallen settlements", shown: "함락된 정착지가 서로 다릅니다"); return; }
            var notes = new List<string>();
            if (!theirs.Draws.SequenceEqual(mineH.Draws))
                notes.Add("random draws differ (ids/random/scene/behaviour here " + string.Join("/", mineH.Draws) + ", there " + string.Join("/", theirs.Draws) + ")");
            if (!theirs.Econ.SequenceEqual(mineH.Econ))
            {
                if (theirs.Econ.Length != mineH.Econ.Length) { Fail(ep, "a different economy layout", shown: "경제 데이터 구성이 다릅니다"); return; }
                notes.Add("economy numbers differ (" + Enumerable.Range(0, mineH.Econ.Length).Count(i => mineH.Econ[i] != theirs.Econ[i]) + " values)");
            }
            ulong[] mine = BucketSums(ep.Mine);
            List<int> diff = Enumerable.Range(0, Buckets).Where(i => mine[i] != sums[i]).ToList();
            if (diff.Count > MaxBuckets) { Fail(ep, diff.Count + " of " + Buckets + " entity groups differ (too many to correct live)", shown: "개체 그룹 " + Buckets + "개 중 " + diff.Count + "개가 다릅니다 (게임 중에 바로잡기에는 너무 많음)"); return; }
            lock (Gate)
            {
                if (!Episodes.TryGetValue(player, out Episode cur) || cur != ep) return;
                ep.Notes = string.Join("; ", notes);
                foreach (int b in diff) ep.DiffBuckets.Add(b);
                ep.Stage = diff.Count == 0 ? Stage.Scheduling : Stage.WaitRows;
            }
            Log.Info("LiveFix: player " + player + ", tick " + t + ": " + diff.Count + " entity group(s) differ" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : ""));
            if (diff.Count == 0) { Schedule(ep); return; }
            string q = Pack(w => { w.Write(diff.Count); foreach (int b in diff) w.Write(b); });
            Lockstep.SendToPlayer(player, "LFQ|" + t.ToString(CultureInfo.InvariantCulture) + "|" + q);
        }

        /// <summary>Client: the host asks for our rows in these groups.</summary>
        private static void OnQuery(long t, string data)
        {
            Row[] rows;
            lock (Gate) rows = _cT == t ? _cRows : null;
            if (rows == null) { Log.Info("LiveFix: the host asks for the rows of tick " + t + ", which are not kept here"); return; }
            var want = new HashSet<int>();
            using (BinaryReader r = Unpack(data))
            {
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) want.Add(r.ReadInt32());
            }
            List<Row> sel = rows.Where(x => want.Contains(Bucket(x.Id))).ToList();
            string b64 = Pack(w =>
            {
                w.Write(sel.Count);
                foreach (Row x in sel) { w.Write(x.Id); w.Write(x.Part); w.Write(x.Sig); }
            });
            Lockstep.SendToPlayer(1, "LFR|" + t.ToString(CultureInfo.InvariantCulture) + "|" + b64);
            Log.Info("LiveFix: sent " + sel.Count + " hash rows of " + want.Count + " group(s) to the host");
        }

        /// <summary>Host: the client's rows of the differing groups.</summary>
        private static void OnRows(int player, long t, string data)
        {
            Episode ep;
            lock (Gate)
                if (!Episodes.TryGetValue(player, out ep) || ep.T != t || ep.Stage != Stage.WaitRows) return;
            var theirs = new Dictionary<ulong, Row>();
            using (BinaryReader r = Unpack(data))
            {
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    var x = new Row { Id = r.ReadUInt64(), Part = r.ReadUInt64(), Sig = r.ReadUInt32() };
                    theirs[x.Id] = x;
                }
            }
            var mine = new Dictionary<ulong, Row>();
            foreach (Row x in ep.Mine) if (ep.DiffBuckets.Contains(Bucket(x.Id))) mine[x.Id] = x;
            List<ulong> onlyHere = mine.Keys.Where(id => !theirs.ContainsKey(id)).OrderBy(id => id).ToList();
            List<ulong> onlyThere = theirs.Keys.Where(id => !mine.ContainsKey(id)).OrderBy(id => id).ToList();
            if (onlyHere.Count + onlyThere.Count > 0)
            {
                Fail(ep, (onlyHere.Count > 0 ? onlyHere.Count + " entities only on the host (" + string.Join(", ", onlyHere.Take(5)) + ")" : "")
                         + (onlyHere.Count > 0 && onlyThere.Count > 0 ? ", " : "")
                         + (onlyThere.Count > 0 ? onlyThere.Count + " only on player " + player + "'s PC (" + string.Join(", ", onlyThere.Take(5)) + ")" : "")
                         + " (the live correction cannot add or remove entities)",
                     shown: (onlyHere.Count > 0 ? "방장에게만 있는 개체 " + onlyHere.Count + "개 (" + string.Join(", ", onlyHere.Take(5)) + ")" : "")
                         + (onlyHere.Count > 0 && onlyThere.Count > 0 ? ", " : "")
                         + (onlyThere.Count > 0 ? "플레이어 " + player + "의 PC에만 있는 개체 " + onlyThere.Count + "개 (" + string.Join(", ", onlyThere.Take(5)) + ")" : "")
                         + " (게임 중 보정으로는 개체를 더하거나 뺄 수 없음)");
                return;
            }
            var ids = new List<ulong>();
            var bad = new List<ulong>();
            foreach (ulong id in mine.Keys.OrderBy(id => id))
            {
                if (mine[id].Part == theirs[id].Part) continue;
                if (mine[id].Sig != theirs[id].Sig) bad.Add(id);
                else ids.Add(id);
            }
            if (bad.Count > 0)
            {
                Fail(ep, bad.Count + " entities differ in type, command, orders or settlement (" + string.Join(", ", bad.Take(5)) + "; not corrected live)",
                    shown: "개체 " + bad.Count + "개의 종류, 명령 또는 정착지가 다릅니다 (" + string.Join(", ", bad.Take(5)) + "; 게임 중에 바로잡을 수 없음)");
                return;
            }
            if (ids.Count > MaxEntities) { Fail(ep, ids.Count + " entities differ (too many to correct live)", shown: "개체 " + ids.Count + "개가 다릅니다 (게임 중에 바로잡기에는 너무 많음)"); return; }
            lock (Gate)
            {
                if (!Episodes.TryGetValue(player, out Episode cur) || cur != ep) return;
                ep.Ids = ids;
                ep.Stage = Stage.Scheduling;
            }
            Log.Info("LiveFix: player " + player + ", tick " + t + ": " + ids.Count + " entities differ in position, angle, life or hidden state ("
                     + string.Join(", ", ids.Take(8)) + (ids.Count > 8 ? ", ..." : "") + ")");
            Schedule(ep);
        }

        /// <summary>Host: fix the boundary and tell the client (outside Gate: Lockstep takes its own lock).</summary>
        private static void Schedule(Episode ep)
        {
            long b = Lockstep.ScheduleLiveFix(ep.Player, ep.T);
            if (b < 0)
            {
                lock (Gate) if (Episodes.TryGetValue(ep.Player, out Episode cur) && cur == ep) Episodes.Remove(ep.Player);
                Log.Info("LiveFix: player " + ep.Player + " is gone; no correction");
                return;
            }
            bool gone;
            lock (Gate)
            {
                gone = !Episodes.TryGetValue(ep.Player, out Episode cur) || cur != ep;
                if (!gone)
                {
                    ep.B = b;
                    ep.Verify = (b / HashInterval + 1) * HashInterval;
                    ep.Stage = Stage.Scheduled;
                }
            }
            if (gone)
            {
                // Given up meanwhile, but the client was told to wait at b: release it.
                Lockstep.SendToPlayer(ep.Player, "LFD|" + b.ToString(CultureInfo.InvariantCulture) + "|-");
                return;
            }
            Log.Info("Lockstep: LIVE FIX: player " + ep.Player + " gets the host's state of " + ep.Ids.Count + " entities (and the economy and random state) at boundary "
                     + ep.B + "; verified with the state hash of tick " + ep.Verify);
        }

        /// <summary>Host: the client applied the state.</summary>
        private static void OnApplied(int player, long b, string ok, string text)
        {
            Episode ep;
            lock (Gate)
            {
                if (!Episodes.TryGetValue(player, out ep) || ep.B != b) return;
                if (ok == "ok") { ep.Applied = true; ep.AppliedText = text; }
            }
            Log.Info("LiveFix: player " + player + " applied the state of boundary " + b + ": " + ok + " - " + text);
            if (ok != "ok") Fail(ep, "player " + player + " could not apply everything: " + text, shown: "플레이어 " + player + "이(가) 보정을 모두 적용하지 못했습니다: " + text);
        }

        // ================= the boundary (main thread, between two ticks) =================

        /// <summary>Lockstep: client waits at this boundary for the host's state.</summary>
        public static bool ClientWaits(long boundary)
        {
            if (!_cWaiting) return false;
            lock (Gate) return _cWaiting && _cB == boundary;
        }

        /// <summary>Lockstep.ApplyAtFrameStart, before the boundary's orders: host takes, client applies.</summary>
        public static void AtBoundary(long k)
        {
            if (Lockstep.IsHost) HostAtBoundary(k);
            else ClientAtBoundary(k);
        }

        private static void HostAtBoundary(long k)
        {
            List<Episode> due;
            lock (Gate)
            {
                if (Episodes.Count == 0) return;
                due = Episodes.Values.Where(e => e.Stage == Stage.Scheduled && e.B == k).OrderBy(e => e.Player).ToList();
                foreach (Episode e in due) e.Stage = Stage.Verifying;
            }
            foreach (Episode ep in due)
            {
                string b64;
                var sw = Stopwatch.StartNew();
                try
                {
                    b64 = Pack(w =>
                    {
                        w.Write(1); // format
                        w.Write(k);
                        int[] econ = Settlements.Economy.LiveFixCapture();
                        w.Write(econ.Length); foreach (int v in econ) w.Write(v);
                        SimRandom.WriteState(w);
                        w.Write(ep.Ids.Count);
                        DXGame g = DXGame.Current;
                        foreach (ulong id in ep.Ids)
                        {
                            byte[] one = LiveFixState.Capture(g.GetEntityByID(id));
                            w.Write(id);
                            w.Write(one.Length);
                            w.Write(one);
                        }
                    });
                }
                catch (Exception ex)
                {
                    Log.Error("LiveFix: taking the state for boundary " + k + " failed", ex);
                    Lockstep.SendToPlayer(ep.Player, "LFD|" + k.ToString(CultureInfo.InvariantCulture) + "|-");
                    Fail(ep, "taking the host's state failed: " + ex.Message, released: true, shown: "방장의 게임 상태를 가져오지 못했습니다: " + ex.Message);
                    continue;
                }
                if (b64.Length > MaxMessageChars)
                {
                    Lockstep.SendToPlayer(ep.Player, "LFD|" + k.ToString(CultureInfo.InvariantCulture) + "|-");
                    Fail(ep, "the state is too big to send live (" + b64.Length / 1024 + " KB)", released: true,
                        shown: "게임 상태가 너무 커서 게임 중에 보낼 수 없습니다 (" + b64.Length / 1024 + " KB)");
                    continue;
                }
                Lockstep.SendToPlayer(ep.Player, "LFD|" + k.ToString(CultureInfo.InvariantCulture) + "|" + b64);
                Log.Info("LiveFix: sent the host's state of boundary " + k + " to player " + ep.Player + " (" + ep.Ids.Count + " entities, "
                         + b64.Length / 1024 + " KB, taken in " + sw.ElapsedMilliseconds + " ms)");
            }
        }

        private static void ClientAtBoundary(long k)
        {
            byte[] data;
            lock (Gate)
            {
                if (_cB != k) return;
                data = _cData;
                _cB = -1;
                _cData = null;
                _cWaiting = false;
            }
            if (data == null || data.Length == 0)
            {
                Log.Info("LiveFix: boundary " + k + ": nothing to apply (" + (data == null ? "the host is gone" : "cancelled by the host") + ")");
                return;
            }
            var sw = Stopwatch.StartNew();
            var res = new LiveFixState.Result();
            string econText = "", rngText = "";
            string error = null;
            try
            {
                using (BinaryReader r = Unpack(data))
                {
                    int format = r.ReadInt32();
                    long b = r.ReadInt64();
                    if (format != 1 || b != k) throw new InvalidDataException("format " + format + " for boundary " + b);
                    var econ = new int[r.ReadInt32()];
                    for (int i = 0; i < econ.Length; i++) econ[i] = r.ReadInt32();
                    econText = Settlements.Economy.LiveFixApply(econ, out int econChanged);
                    if (econText == null) res.Problem("the economy layout differs");
                    else if (econChanged > 0) { res.Values += econChanged; econText = "economy " + econChanged + " (" + econText + ")"; }
                    rngText = SimRandom.ReadState(r);
                    int n = r.ReadInt32();
                    for (int i = 0; i < n; i++)
                    {
                        ulong id = r.ReadUInt64();
                        byte[] one = r.ReadBytes(r.ReadInt32());
                        try { LiveFixState.Apply(id, one, res); }
                        catch (Exception ex) { res.Problem("entity " + id + ": " + ex.Message); }
                    }
                    LiveFixState.ReorderCells(res);
                }
            }
            catch (Exception ex)
            {
                Log.Error("LiveFix: applying the host's state failed", ex);
                error = ex.Message;
            }
            string summary = res.Summary() + (string.IsNullOrEmpty(econText) ? "" : "; " + econText) + (rngText.Length > 0 ? "; random state: " + rngText : "")
                             + " (" + sw.ElapsedMilliseconds + " ms)";
            bool ok = error == null && res.Problems.Count == 0;
            if (ok) Log.Info("Lockstep: LIVE FIX APPLIED at boundary " + k + ": " + summary);
            else Log.Error("Lockstep: LIVE FIX could not apply everything at boundary " + k + ": " + (error ?? string.Join("; ", res.Problems)) + " - " + summary);
            string report = (ok ? summary : (error ?? string.Join("; ", res.Problems.Take(5)))).Replace('|', '/').Replace('\n', ' ');
            Lockstep.SendToPlayer(1, "LFA|" + k.ToString(CultureInfo.InvariantCulture) + "|" + (ok ? "ok" : "fail") + "|" + report);
            if (ok) TestDisturbAfterFix(k);
        }

        private static int _cAppliedFixes; // client: live corrections applied this game (test switch)

        /// <summary>
        /// Test only (ini TestLiveFixDisturb=N, instance 2 as a client): after each of its first N applied corrections the
        /// window disturbs its state again, as hidden state the correction did not take would: the 5 zombies with the highest
        /// IDs turn 18 degrees (their look-around target too, so it stays). N=1: the verification fails once and the retry
        /// must hold; N=2: the retry fails too and the full reload follows. Main thread, between two ticks, on purpose.
        /// </summary>
        private static void TestDisturbAfterFix(long k)
        {
            int n = DeterminismTest.CurrentConfig?.TestLiveFixDisturb ?? 0;
            if (n <= 0 || Instance.Id != 2) return;
            if (++_cAppliedFixes > n) return;
            int turned = 0;
            foreach (var z in DXGame.Current.Entities.OfType<ZX.Entities.Zombie>().Where(z => !z.Disposed).OrderByDescending(z => z.ID).Take(5))
            {
                z.Angle = (z.Angle + 18f) % 360f;
                ZX.Components.CMovable m = z.get_CMovable();
                if (m != null) m._TargetAngle = (m._TargetAngle + 18f) % 360f;
                turned++;
            }
            Log.Info("Test: TestLiveFixDisturb: instance 2 disturbs its state again after live correction " + _cAppliedFixes + " of " + n + " (boundary " + k + ", " + turned + " zombies turned 18 degrees)");
        }

        // ================= giving up =================

        /// <summary>Every 2 s (Lockstep's ping timer): an episode that takes too long is given up.</summary>
        public static void Watch()
        {
            if (!Lockstep.IsHost) return;
            List<Episode> late;
            lock (Gate) late = Episodes.Values.Where(e => e.Age.Elapsed.TotalSeconds > EpisodeTimeoutSec).ToList();
            foreach (Episode ep in late) Fail(ep, "it took longer than " + EpisodeTimeoutSec + " s (stage " + ep.Stage + ")",
                shown: EpisodeTimeoutSec + "초가 넘게 걸렸습니다 (단계 " + ep.Stage + ")");
        }

        /// <summary>Host: give the episode up, release the client if it waits at a boundary, and reload everyone (the old way).</summary>
        /// <param name="why">English, for the log and the client (LFX).</param>
        /// <param name="shown">The reason as shown on screen (Korean); null = <paramref name="why"/>.</param>
        private static void Fail(Episode ep, string why, bool released = false, string shown = null)
        {
            bool release;
            lock (Gate)
            {
                if (!Episodes.TryGetValue(ep.Player, out Episode cur) || cur != ep) return;
                Episodes.Remove(ep.Player);
                _gaveUp = true;
                _failures++;
                release = !released && ep.Stage == Stage.Scheduled && ep.B >= 0; // the client waits at B for data that will not come
                ep.Stage = Stage.Verifying; // HostAtBoundary must not take it any more
            }
            Log.Error("Lockstep: LIVE FIX FAILED with player " + ep.Player + " (desync at tick " + ep.T
                      + (ep.Attempt > 1 ? ", attempt " + ep.Attempt + " of " + MaxAttempts + ", first desync at tick " + ep.FirstT : "") + "): " + why + "; the full reload follows");
            if (release) Lockstep.SendToPlayer(ep.Player, "LFD|" + ep.B.ToString(CultureInfo.InvariantCulture) + "|-");
            Lockstep.SendToPlayer(ep.Player, "LFX|" + ep.T.ToString(CultureInfo.InvariantCulture) + "|" + why.Replace('|', '/'));
            string text = shown ?? why;
            Session.Post(() => Session.LiveFixFailed(ep.Player, ep.T, text));
        }

        // ================= helpers =================

        private static int Bucket(ulong id)
        {
            ulong z = id * 0x9E3779B97F4A7C15UL;
            return (int)(z >> 52) & (Buckets - 1);
        }

        private static ulong[] BucketSums(Row[] rows)
        {
            var sums = new ulong[Buckets];
            foreach (Row x in rows) sums[Bucket(x.Id)] += x.Part ^ ((ulong)x.Sig << 17) ^ x.Id;
            return sums;
        }

        private static string Pack(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                using (var w = new BinaryWriter(gz))
                    write(w);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static BinaryReader Unpack(string b64) => Unpack(Convert.FromBase64String(b64));

        private static BinaryReader Unpack(byte[] gz)
        {
            var ms = new MemoryStream();
            using (var z = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress)) z.CopyTo(ms);
            ms.Position = 0;
            return new BinaryReader(ms);
        }

        private static void Guard(Action a)
        {
            try { a(); }
            catch (Exception ex) { Log.Error("LiveFix failed", ex); }
        }
    }
}
