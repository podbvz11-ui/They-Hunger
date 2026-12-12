using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using ZX;
using ZX.GameSystems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// The end of a They Hunger game (user 2026-12-10: no winner, only those whose Command Center falls drop out; the game
    /// ends when everyone has fallen or at a set day). The final wave (ZombieBase, "Final wave") comes on day
    /// <see cref="FinalDay"/> (a lobby choice, HungerRules); <see cref="HoldHours"/> later every settlement still standing has survived, and the game ends
    /// as won for everyone (the end window's table, Stats, shows who survived and on which day the others fell). When every
    /// settlement falls earlier, the game is lost as before (Defeat).
    ///
    /// Also the wave line (<see cref="Info"/>, shown by UI.WaveInfoOverlay): built here in the logic tick from the level
    /// events, so the frame only shows a finished string and never reads the simulation.
    ///
    /// Simulation: OnTickEnd runs in the logic tick on every PC (Founding.OnTickEnd); the end goes through the same delayed
    /// call as the game's own final swarm end (SimScheduler keeps it in step).
    /// </summary>
    internal static class GameEnd
    {
        /// <summary>
        /// Day of the final wave: the level's own final wave event (a save keeps the day it was made with), else the
        /// lobby's choice (HungerRules.FinalDay, 100 by default).
        /// </summary>
        public static int FinalDay
        {
            get
            {
                ZXLevelState st = ZXLevelState.get_Current();
                ZXLevelEvent final = st == null ? null : Event(st, ZombieBase.FinalWave);
                return final != null && final.GameTimeH > 0 ? final.GameTimeH / 24 : HungerRules.FinalDay;
            }
        }

        /// <summary>Hours to hold after the final wave comes.</summary>
        public const int HoldHours = 12;

        public static int EndHour => FinalDay * 24 + HoldHours;

        private static bool _ended;
        private static int _testEndHour = -1;
        private static volatile string _info = "";
        private static volatile int _urgency;

        /// <summary>The wave line for the screen ("" when there is none).</summary>
        public static string Info => _info;

        /// <summary>0 calm, 1 a wave or boss is near, 2 the final wave is on.</summary>
        public static int Urgency => _urgency;

        public static void Reset()
        {
            _ended = false;
            _testEndHour = -1;
            _info = "";
            _urgency = 0;
        }

        /// <summary>Founding.OnTickEnd (a They Hunger game, logic tick, every PC).</summary>
        public static void OnTickEnd(long tick)
        {
            ZXLevelState st = ZXLevelState.get_Current();
            if (st == null) return;
            int testAt = Determinism.DeterminismTest.CurrentConfig?.TestGameEndAtTick ?? 0;
            if (testAt > 0 && tick == testAt && _testEndHour < 0)
            {
                _testEndHour = st.ColonyHours;
                Log.Info("GameEnd: test brings the end to hour " + _testEndHour + " (tick " + tick + ")");
            }
            if (tick % 15 == 0 || tick == 1)
            {
                try { BuildInfo(st); }
                catch (Exception ex) { Log.Error("GameEnd: wave line failed", ex); _info = ""; }
                if (tick == 300 || tick == testAt) Log.Info("GameEnd: wave line at tick " + tick + ": " + _info);
            }
            if (_ended) return;
            int end = _testEndHour >= 0 ? _testEndHour : EndHour;
            if (st.ColonyHours < end) return;
            List<int> standing = Enumerable.Range(1, Math.Max(1, Settlements.Count)).Where(s => Founding.Founded(s) && !Defeat.HasFallen(s)).ToList();
            if (standing.Count == 0) return; // everyone fell: Defeat ends the game as lost
            _ended = true;
            Log.Info("GameEnd: day " + st.ColonyDays + " (hour " + st.ColonyHours + ", tick " + tick + "): settlement(s) " + string.Join(",", standing)
                     + " survived; the game ends as won");
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(FinalDay + "일을 버텼습니다! 살아남은 정착지: " + string.Join(", ", standing.Select(s => s + "번")), Color.Gold, 12000); }
            catch (Exception ex) { Log.Error("GameEnd: message failed", ex); }
            DXHelper_Task.ExecuteWithDelay(2000, () => ZXSystem_GameLevel.get_Current()?.EndGame(won: true));
        }

        /// <summary>The wave of that name still to come: games started with a build of 2026-12-12 (growth from day 15) have
        /// the regular wave as two events, the first ending on day 15; the one with the lowest ID that has not ended, else
        /// the last.</summary>
        private static ZXLevelEvent Event(ZXLevelState st, string name)
        {
            List<ZXLevelEvent> all = st.LevelEvents?.Where(ev => ev != null && ev.Name == name).OrderBy(ev => ev.ID).ToList();
            if (all == null || all.Count == 0) return null;
            return all.FirstOrDefault(ev => ev.MaxRepetitions <= 0 || ev.NTimesTriggered < ev.MaxRepetitions) ?? all[all.Count - 1];
        }

        /// <summary>"5시간 후", "3일 7시간 후" (game minutes from now).</summary>
        private static string In(int minutes)
        {
            int h = Math.Max(0, (minutes + 59) / 60);
            if (h == 0) return "곧";
            return h >= 24 ? h / 24 + "일" + (h % 24 > 0 ? " " + h % 24 + "시간" : "") + " 후" : h + "시간 후";
        }

        private static void BuildInfo(ZXLevelState st)
        {
            int now = st.ColonyHours;
            int end = _testEndHour >= 0 ? _testEndHour : EndHour;
            int zombie = WallLevels.ZombiePercent() - 100;
            string tough = "좀비 체력 +" + zombie + "%";
            int attack = WallLevels.ZombieAttackBonus();
            if (attack > 0) tough += "   ·   좀비 공격력 +" + attack + "%";
            // The early days of a room with big waves (HungerRules.WaveAt): today's wave size, until it is the room's.
            int wavesNow = HungerRules.WaveAt(st.ColonyDays, HungerRules.WavePercent, HungerRules.FinalDay);
            if (wavesNow != HungerRules.WavePercent)
                tough += "   ·   웨이브 규모 x" + (wavesNow / 100f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                         + " (" + HungerRules.FullDay(HungerRules.FinalDay) + "일부터 x" + (HungerRules.WavePercent / 100f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ")";
            var parts = new List<string>();
            int urgency = 0;

            ZXLevelEvent final = Event(st, ZombieBase.FinalWave);
            bool finalOn = (final != null && final.NTimesTriggered > 0) || now >= FinalDay * 24 || _testEndHour >= 0;
            if (finalOn)
            {
                int left = Math.Max(0, end - now);
                parts.Add(_ended ? "생존 성공!" : "최종 웨이브! " + (left == 0 ? "곧 승리" : left + "시간 더 버티면 승리"));
                parts.Add(tough);
                _info = string.Join("   ·   ", parts);
                _urgency = 2;
                return;
            }

            ZXLevelEvent wave = Event(st, ZombieBase.RegularWave);
            int? m = wave?.GetMinutesForNextTrigger();
            if (m.HasValue)
            {
                parts.Add((wave.NTimesTriggered == 0 ? "첫 웨이브 " : "다음 웨이브 ") + In(m.Value));
                if (m.Value <= 60) urgency = 1;
            }
            ZXLevelEvent boss = Event(st, ZombieBase.BossWave);
            int? b = boss?.GetMinutesForNextTrigger();
            if (b.HasValue)
            {
                parts.Add("보스 웨이브 " + boss.GetNextTriggerDay() + "일 (" + In(b.Value) + ")");
                if (b.Value <= 8 * 60) urgency = 1;
            }
            int finalMin = final?.GetMinutesForNextTrigger() ?? (FinalDay * 24 - now) * 60;
            parts.Add("최종 웨이브 " + FinalDay + "일" + (finalMin <= 10 * 24 * 60 ? " (" + In(finalMin) + ")" : ""));
            parts.Add(tough);
            _info = string.Join("   ·   ", parts);
            _urgency = urgency;
        }
    }
}
