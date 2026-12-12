using System;
using System.Globalization;
using System.Linq;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's game rules the host picks in the lobby (user 2026-12-11): the final day, how much tougher the zombies
    /// get per day, and the size of the waves. The lobby's choice travels in Session.OptionsText (S.START, the replay
    /// header), so every PC configures the same values before the level loads; a save keeps them in its sidecar.
    ///
    /// The wave schedule follows the final day (ZombieBase.Setup): stronger kinds and the bosses come at the same share of
    /// the game, so a 50-day game reaches its climax as a 100-day one does.
    /// </summary>
    internal static class HungerRules
    {
        public static readonly int[] FinalDays = { 50, 75, 100, 150, 200 };
        // Harder choices added (user 2026-12-12: "웨이브당 좀비 숫자와 좀비체력 배율을 더 높이는걸 추가"): life 6, 8, 10; waves x4, x5.
        public static readonly int[] ToughChoices = { 0, 1, 2, 3, 4, 5, 6, 8, 10 };           // % per day
        public static readonly int[] WaveChoices = { 50, 75, 100, 125, 150, 200, 300, 400, 500 }; // % of the wave's zombies

        public const int DefaultFinalDay = 100, DefaultTough = 3, DefaultWaves = 100;

        /// <summary>Day of the final wave.</summary>
        public static int FinalDay { get; private set; } = DefaultFinalDay;

        /// <summary>Zombie toughness per day on average at the start (ToughAt: a step every WallLevels.ToughEveryDays days, the steps growing).</summary>
        public static int ToughPerDay { get; private set; } = DefaultTough;

        /// <summary>Every wave's zombies, in percent (SwarmTargets.WaveScalePatch).</summary>
        public static int WavePercent { get; private set; } = DefaultWaves;

        /// <summary>Game start (every PC, before the level loads): the values every PC uses in this game.</summary>
        public static void Configure(int finalDay, int tough, int waves)
        {
            FinalDay = Clean(finalDay, FinalDays, DefaultFinalDay);
            ToughPerDay = Clean(tough, ToughChoices, DefaultTough);
            WavePercent = Clean(waves, WaveChoices, DefaultWaves);
            Log.Info("HungerRules: " + Text(FinalDay, ToughPerDay, WavePercent) + "; toughness day 10 " + ToughAt(10, ToughPerDay, FinalDay) + "%, day 30 "
                     + ToughAt(30, ToughPerDay, FinalDay) + "%, day 50 " + ToughAt(50, ToughPerDay, FinalDay) + "%, final day " + ToughAt(FinalDay, ToughPerDay, FinalDay) + "%");
            int full = FullDay(FinalDay);
            Log.Info("HungerRules: growth from day " + GrowthFromDay + ", specials from day " + SpecialsFromDay + ", hard part in by day " + full + ": waves "
                     + string.Join(", ", new[] { 0, GrowthFromDay, GrowthFromDay + 4, full - 1, full }.Select(d => "day " + d + " " + WaveAt(d, WavePercent, FinalDay) + "%"))
                     + "; toughness " + string.Join(", ", new[] { 10, GrowthFromDay, GrowthFromDay + 2, GrowthFromDay + 10, full - 1, full }.Select(d => "day " + d + " " + ToughNow(d, ToughPerDay, FinalDay) + "% (full " + ToughAt(d, ToughPerDay, FinalDay) + "%)"))
                     + "; walls start at level " + WallStartLevel(WavePercent)
                     + "; zombie attack " + string.Join(", ", new[] { AttackFromDay - 1, AttackFromDay, AttackFromDay + 5, 30, 50, FinalDay }.Select(d => "day " + d + " +" + ZombieAttackOnDay(d) + "%")));
        }

        public static void FromSession() => Configure(Net.Session.FinalDay, Net.Session.ToughPerDay, Net.Session.WavePercent);

        public static void Defaults() => Configure(DefaultFinalDay, DefaultTough, DefaultWaves);

        /// <summary>A value of the list, or the default (an old or a changed build's value).</summary>
        public static int Clean(int value, int[] choices, int fallback) => choices.Contains(value) ? value : fallback;

        /// <summary>Log line.</summary>
        public static string Text(int finalDay, int tough, int waves) =>
            "final day " + finalDay + ", zombies +" + tough + "% a day, waves " + waves + "%";

        // ---------------- display (Korean) ----------------

        public static string FinalDayLabel(int day) => day + "일" + (day == DefaultFinalDay ? " (기본)" : "");

        public static string ToughLabel(int pct) => pct == 0 ? "없음" : "+" + pct * WallLevels.ToughEveryDays + "%/" + WallLevels.ToughEveryDays + "일" + (pct == DefaultTough ? " (기본)" : "");

        public static string WaveLabel(int pct) => "x" + (pct / 100f).ToString("0.##", CultureInfo.InvariantCulture) + (pct == DefaultWaves ? " (기본)" : "");

        /// <summary>One line for the lobby and the rules window.</summary>
        public static string Summary(int finalDay, int tough, int waves) =>
            "최종 웨이브 " + finalDay + "일, 좀비 체력 " + (tough == 0 ? "그대로" : WallLevels.ToughEveryDays + "일마다 +" + tough * WallLevels.ToughEveryDays + "%부터 점점 크게") + ", 웨이브 규모 x"
            + (waves / 100f).ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>
        /// Zombie toughness on day <paramref name="day"/>, in percent (100 = the game's own). User 2026-12-11 evening: a step
        /// every 2 days (before: a little every day from day 5) and the steps grow: step i adds tough × (2 + 4 (i − 1) / F) %,
        /// so the first is 2 days' worth and the one at the final day F twice that. On the growth day (<see cref="GrowthDay"/>:
        /// nothing before the first wave on day 5). Integer arithmetic: the same on every PC.
        /// </summary>
        public static int ToughAt(int day, int tough, int finalDay) => ToughCurve(GrowthDay(day, finalDay), tough, finalDay);

        // ---------------- when growth starts ----------------

        /// <summary>
        /// The day the zombies' life, the regular wave's size and the hard rooms' extra wave size start to grow: the first
        /// wave's day (user 2026-12-12 evening: "5일 웨이브 시작부터 증가"; earlier that day 15, "처음 15일까지는 웨이브 수와
        /// 좀비체력이 늘어나지 않게"). By the final day everything is where it always was, no jump.
        /// </summary>
        public const int GrowthFromDay = ZombieBase.FirstWaveDay;

        /// <summary>
        /// The day the stronger kinds join the regular wave, at the earliest (ZombieBase; user 2026-12-12: "15일부터 등장",
        /// kept when growth went back to day 5).
        /// </summary>
        public const int SpecialsFromDay = 15;

        /// <summary>
        /// The day of the growth curves that day <paramref name="day"/> is on: 0 up to <see cref="GrowthFromDay"/>, then the
        /// rest of the game pressed into what is left, so the final day is the final day (at F = 100: day 5 → 0, day 50
        /// → 47, day 100 → 100). Integer arithmetic: the same on every PC.
        /// </summary>
        public static int GrowthDay(int day, int finalDay)
        {
            int f = Math.Max(1, finalDay);
            if (day <= GrowthFromDay) return 0;
            if (f <= GrowthFromDay) return day;
            return (int)((long)(day - GrowthFromDay) * f / (f - GrowthFromDay));
        }

        /// <summary>The toughness curve itself, on a growth day (see <see cref="ToughAt"/>).</summary>
        private static int ToughCurve(int day, int tough, int finalDay)
        {
            if (tough <= 0 || day < WallLevels.ToughEveryDays) return 100;
            long n = day / WallLevels.ToughEveryDays, f = Math.Max(1, finalDay), e = WallLevels.ToughEveryDays;
            // sum over i = 1..n of e + 2e (i - 1) / f  =  e n + e n (n - 1) / f
            long sum100 = e * n * f + e * n * (n - 1); // × f
            return (int)Math.Min(int.MaxValue, 100 + (tough * sum100 + f / 2) / f);
        }

        // ---------------- the early days (user 2026-12-12: "최고난이도 방설정 기준으로 초반에 버티지 못하고 입구가 너무 빨리 뚫려") ----------------

        /// <summary>The share of the final day over which the hard part of the lobby's choices comes in.</summary>
        public const int RampSharePercent = 25;

        /// <summary>
        /// Days a hard choice takes to come in fully, after the calm days: a quarter of the game (50 days: 13, 100: 25).
        /// What lies above the default (wave size above x1, toughness above +3) grows from nothing on day
        /// <see cref="GrowthFromDay"/> to all of it this many days later (at F = 100: day 40); the default and the easier
        /// choices are not touched, so only the hard rooms get the longer start.
        /// </summary>
        public static int RampDays(int finalDay) => Math.Max(1, (Math.Max(1, finalDay) * RampSharePercent + 50) / 100);

        /// <summary>The day a hard choice is at full strength.</summary>
        public static int FullDay(int finalDay) => GrowthFromDay + RampDays(finalDay);

        /// <summary>The wave size on that day, in percent. Integer arithmetic: the same on every PC.</summary>
        public static int WaveAt(int day, int waves, int finalDay)
        {
            if (waves <= DefaultWaves) return waves;
            int ramp = RampDays(finalDay), d = day - GrowthFromDay;
            if (d >= ramp) return waves;
            return DefaultWaves + (waves - DefaultWaves) * Math.Max(0, d) / ramp;
        }

        /// <summary>Zombie toughness on that day with the calm days and the hard rooms' ramp (see <see cref="WaveAt"/>), in percent.</summary>
        public static int ToughNow(int day, int tough, int finalDay)
        {
            int full = ToughAt(day, tough, finalDay);
            int ramp = RampDays(finalDay), d = day - GrowthFromDay;
            if (tough <= DefaultTough || d >= ramp) return full;
            int easy = ToughAt(day, DefaultTough, finalDay);
            return easy + (int)((long)(full - easy) * Math.Max(0, d) / ramp);
        }

        /// <summary>
        /// The walls' level at the start (user 2026-12-12, with the ramp): a bigger wave size starts the walls stronger, as
        /// if strengthened for free: x1.5 and x2 at level 2 (140 %), x3 and more at level 3 (180 %).
        /// </summary>
        public static int WallStartLevel(int waves) => waves >= 300 ? 3 : waves >= 150 ? 2 : 1;

        /// <summary>For the rules window and the lobby: the early days and the walls of a hard room ("" in an easy one).</summary>
        public static string EarlyText(int finalDay, int tough, int waves)
        {
            var parts = new System.Collections.Generic.List<string>();
            string X(int pct) => "x" + (pct / 100f).ToString("0.##", CultureInfo.InvariantCulture);
            if (waves > DefaultWaves || tough > DefaultTough)
                parts.Add("초반 적응: " + (waves > DefaultWaves && tough > DefaultTough ? "웨이브 규모와 좀비 체력" : waves > DefaultWaves ? "웨이브 규모" : "좀비 체력") + "에서 기본보다 높은 부분"
                          + "은 " + GrowthFromDay + "일부터 " + RampDays(finalDay) + "일에 걸쳐 서서히 오릅니다"
                          + (waves > DefaultWaves ? " (웨이브 규모 " + GrowthFromDay + "일까지 " + X(WaveAt(GrowthFromDay, waves, finalDay)) + ", " + FullDay(finalDay) + "일부터 " + X(waves) + ")" : "") + ".");
            int wall = WallStartLevel(waves);
            if (wall > 1) parts.Add("벽이 " + wall + "단계로 시작합니다 (벽·성문 내구도와 수리 속도 " + WallLevels.Percent(wall) + "%).");
            return string.Join("\n· ", parts);
        }

        // ---------------- zombie attack (user 2026-12-13: "15일부터 12시간마다 좀비의 공격력이 1%씩 오르게") ----------------

        /// <summary>
        /// The zombies' attack grows from this day: the entrance holds only so many attackers, so more zombies alone could
        /// not break strengthened walls that are kept repaired.
        /// </summary>
        public const int AttackFromDay = 15;
        public const int AttackEveryHours = 12, AttackStepPercent = 1;

        /// <summary>
        /// The zombies' extra attack at a game hour (ZXLevelState.ColonyHours), in percent: +1 % on day 15, another +1 %
        /// every 12 hours after (day 20: +11 %, day 50: +71 %, day 100: +171 %). Integer arithmetic: the same on every PC.
        /// </summary>
        public static int ZombieAttackAt(int hours)
        {
            int from = AttackFromDay * 24;
            return hours < from ? 0 : (int)Math.Min(int.MaxValue, ((long)(hours - from) / AttackEveryHours + 1) * AttackStepPercent);
        }

        /// <summary>The same for a day's start.</summary>
        public static int ZombieAttackOnDay(int day) => ZombieAttackAt(Math.Max(0, day) * 24);

        /// <summary>A day at a share of the game: never before the first waves' day.</summary>
        public static int DayAt(int finalDay, float share, int minDay) => Math.Max(minDay, (int)Math.Round(finalDay * share, MidpointRounding.AwayFromZero));
    }
}
