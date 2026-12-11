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
        /// so the first is 2 days' worth and the one at the final day F twice that. At +3 and F = 100: day 10 131 %, day
        /// 30 203 %, day 50 286 %, day 100 547 % (before 115, 175, 235, 385). Integer arithmetic: the same on every PC.
        /// </summary>
        public static int ToughAt(int day, int tough, int finalDay)
        {
            if (tough <= 0 || day < WallLevels.ToughEveryDays) return 100;
            long n = day / WallLevels.ToughEveryDays, f = Math.Max(1, finalDay), e = WallLevels.ToughEveryDays;
            // sum over i = 1..n of e + 2e (i - 1) / f  =  e n + e n (n - 1) / f
            long sum100 = e * n * f + e * n * (n - 1); // × f
            return (int)Math.Min(int.MaxValue, 100 + (tough * sum100 + f / 2) / f);
        }

        /// <summary>A day at a share of the game: never before the first waves' day.</summary>
        public static int DayAt(int finalDay, float share, int minDay) => Math.Max(minDay, (int)Math.Round(finalDay * share, MidpointRounding.AwayFromZero));
    }
}
