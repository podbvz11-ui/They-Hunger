using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DXVision;
using TABMultiplayer.Determinism;
using ZX;
using ZX.GameSystems;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// A session game on a new random map (survival), the way every game should normally start (user, 2026-11-29).
    /// The host picks theme, duration and infected population in the lobby; at the start it adds a seed and a game
    /// name and sends them in S.START. Every player then builds the map itself, like the game's own "New survival
    /// game" (ZXSystem_StartScreen.NewSurvivalGame), but deterministically:
    ///  - the game is in multiplayer player mode before anything is generated (seeded random numbers);
    ///  - the seeded generators are reset from the map seed, and the whole set-up (game state, level system,
    ///    ZXLevelGenerator.Create) runs in level-load scope: the generator creates its entities BEFORE LoadLevel,
    ///    where our usual reset and scope start, so their IDs would otherwise differ per PC.
    /// The game is saved under its name like any survival game (Save and Exit), so the host can continue it later
    /// as a save game from the lobby.
    /// </summary>
    internal static class NewMapGame
    {
        public sealed class Settings
        {
            public ZXMapThemeType Theme = ZXMapThemeType.BR;
            public int Duration = 0;  // index into Durations
            public int Infected = 2;  // index into Infected
            public int Seed;
            public string Name = "";
            public int Size = 1;      // index into Sizes (Normal, Big, Giant); -1 = the old rule (tests: 512 from 2 settlements)

            /// <summary>theme,duration,infected[,seed,name]</summary>
            public string Serialize(bool withSeedAndName) =>
                string.Join(",", new[] { ((int)Theme).ToString(CultureInfo.InvariantCulture), Duration.ToString(CultureInfo.InvariantCulture), Infected.ToString(CultureInfo.InvariantCulture) }
                    .Concat(new[] { withSeedAndName ? Seed.ToString(CultureInfo.InvariantCulture) : "0", withSeedAndName ? Name.Replace(",", " ") : "", Size.ToString(CultureInfo.InvariantCulture) }));

            public static Settings Parse(string s)
            {
                string[] f = (s ?? "").Split(',');
                int I(int i, int fallback) => f.Length > i && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
                return new Settings
                {
                    Theme = (ZXMapThemeType)I(0, (int)ZXMapThemeType.BR),
                    Duration = Math.Max(0, Math.Min(Durations.Length - 1, I(1, 0))),
                    Infected = Math.Max(0, Math.Min(InfectedLevels.Length - 1, I(2, 2))),
                    Seed = I(3, 0),
                    Name = f.Length > 4 ? f[4] : "",
                    Size = Math.Max(-1, Math.Min(Sizes.Length - 1, I(5, -1))),
                };
            }

            public string Describe() =>
                ThemeName(Theme) + ", " + SizeLabel(Size) + ", " + Durations[Duration].Label + ", 감염체 " + InfectedLevels[Infected].Label;
        }

        // The game's own choices (NewSurvivalGame): game duration factor and infected population factor.
        public static readonly (float Factor, string Label)[] Durations =
            { (1.5f, "150일"), (1.2f, "120일"), (1f, "100일"), (0.8f, "80일") };

        /// <summary>The number of days of a duration choice (150, 120, 100, 80), for texts.</summary>
        public static int DurationDays(int duration) =>
            (int)Math.Round(Durations[Math.Max(0, Math.Min(Durations.Length - 1, duration))].Factor * 100f);

        public static readonly (float Factor, string Label)[] InfectedLevels =
            { (0.2f, "매우 적음"), (0.5f, "적음"), (0.8f, "보통"), (1f, "많음"), (1.2f, "매우 많음"), (1.5f, "악몽") };

        /// <summary>The map themes this player can choose, in the game's order (locked ones left out).</summary>
        public static List<ZXMapThemeType> Themes()
        {
            try
            {
                return ZXMapTheme.get_AllThemes().Values.Where(t => !t.Locked).OrderBy(t => t.Order).Select(t => t.MapThemeType).ToList();
            }
            catch
            {
                return new List<ZXMapThemeType> { ZXMapThemeType.BR };
            }
        }

        /// <summary>The theme's name without a leading "The " ("Peaceful Lowlands"), so it fits on a lobby button.</summary>
        public static string ThemeName(ZXMapThemeType theme)
        {
            string name;
            try { name = ZXMapTheme.get_AllThemes().TryGetValue(theme, out ZXMapTheme t) ? t.Name : theme.ToString(); }
            catch { name = theme.ToString(); }
            name = (name ?? "").Trim();
            return name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? name.Substring(4) : name;
        }

        /// <summary>The game's own description of the theme and its score factor, for the lobby.</summary>
        public static string ThemeDescription(ZXMapThemeType theme)
        {
            try
            {
                if (!ZXMapTheme.get_AllThemes().TryGetValue(theme, out ZXMapTheme t)) return "";
                string d = (t._Description ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                int end = d.IndexOf(". ", StringComparison.Ordinal); // the first sentence fits the lobby row
                if (end > 0) d = d.Substring(0, end + 1);
                if (d.Length > 80) { int cut = d.LastIndexOf(' ', 78); d = d.Substring(0, cut > 40 ? cut : 78).TrimEnd(',', ' ') + "..."; }
                return (d.Length > 0 ? d + " " : "") + "(점수 x" + t._ScoreFactor.ToString("0.##", CultureInfo.InvariantCulture) + ")";
            }
            catch { return ""; }
        }

        /// <summary>Host, at the start: a fresh seed and a name the host can find back in the save list.</summary>
        public static Settings ForStart(Settings lobby)
        {
            var s = Settings.Parse(lobby.Serialize(false));
            s.Seed = new Random().Next(1, int.MaxValue);
            s.Name = "Co-op " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
            return s;
        }

        /// <summary>Main thread: build and load the map (everyone, with the same settings).</summary>
        public static void Start(Settings s)
        {
            Log.Info("NewMapGame: generating '" + s.Name + "': " + s.Describe() + ", seed " + s.Seed);
            ZXGame game = ZXGame.get_Current();
            // Like vanilla's new game: old saves of the same name go. Only ever in the multiplayer folder (the session
            // redirect), never in the player's own Saves folder (2026-12-05).
            string folder = ZXGame.get_SaveGameFolder();
            if (CampaignGuard.IsPlayersSaves(folder)) Log.Info("NewMapGame: not deleting old saves named '" + s.Name + "': the save folder is the player's own " + folder);
            else game.DeleteSaveGames(s.Name);
            game.ChangeScene(20, () =>
            {
                // Seeded from here on: multiplayer mode, generators reset from the map seed, level-load scope.
                ZXGame.set_PlayerMode(ZXGame.ZXPlayerModeType.Multiplayer);
                // The generator runs before LoadLevel (and its prefix), so it met the previous game's leftovers: the units'
                // parameters with that game's theme and mayor mods (generated zombies, the Command Center and the start army take
                // their life from them), and the entity pool, which is on in a fresh process but off after any deterministic
                // game, and may still hold the previous game's objects. A PC in its second game then could build another map
                // than a PC in its first. Every PC starts the generation from the same state now.
                DXPool.Enabled = false;
                LoadLeftovers.Reset();
                ZXDefaultParams.ResetAllToDefaultValues();
                SimRandom.Reset(true, seed: s.Seed);
                DXLevel level;
                SimRandom.EnterLevelLoad();
                Settlements.ExtraCommandCenters.Begin(Settlements.Settlements.Count, s.Seed, s.Theme, MapCells(s));
                try
                {
                    var p = new ZXRandomLevelParams
                    {
                        Name = s.Name,
                        Seed = s.Seed,
                        NCells = MapCells(s),
                        ThemeType = s.Theme,
                        FactorGameDuration = Durations[s.Duration].Factor,
                        FactorZombiePopulation = InfectedLevels[s.Infected].Factor * ZombieFactor(),
                        DifficultyType = (ZXSurvivalDifficultyType)Math.Min(s.Duration, s.Infected),
                    };
                    ZXGameState.set_Current(new ZXGameState(s.Name));
                    ZXGameState.get_Current().GameMode = ZXGameModeType.Survival;
                    ZXGameState.get_Current().SurvivalModeParams = p;
                    ZXLevelState.set_Current(new ZXLevelState());
                    ZXLevelState.get_Current().WriteCurrentGameState();
                    game.CurrentGameSystem = DXSystem.Load<ZXSystem_GameLevel>(false);
                    level = ZXLevelGenerator.Create(p);
                }
                finally
                {
                    Settlements.ExtraCommandCenters.End();
                    SimRandom.ExitLevelLoad();
                }
                // LoadLevel resets the generators again (its own fixed seed) and starts the session's lockstep.
                (game.CurrentGameSystem as ZXSystem_GameLevel).LoadLevel(level);
            }, () =>
            {
                // The game logs only "Error when loading scene: Exception!" and stays on the loading screen.
                try { game.CurrentGameSystem.ShowScene(); }
                catch (Exception ex) { Log.Error("NewMapGame: ShowScene failed", ex); throw; }
            }, LoadingMessages(game), showLoadingScreen: true);
        }

        /// <summary>
        /// Map size in cells: the game's survival maps are 256; settlement games (phase C) need room for several starts.
        /// The generator's maximum is 512 (4x the area). Test setting TestMapCells overrides it.
        /// </summary>
        public static readonly (int Cells, string Label)[] Sizes = { (256, "보통"), (384, "큼"), (512, "거대") };

        public static string SizeLabel(int size) => size >= 0 && size < Sizes.Length ? Sizes[size].Label + " (" + Sizes[size].Cells + ")" : "자동";

        public static int MapCells(Settings s)
        {
            int test = 0; // before LoadLevel: read the ini itself (every test window shares it)
            try { test = Config.Load(ModEntry.DataPath).TestMapCells; } catch { }
            if (test > 0) return test;
            if (s != null && s.Size >= 0 && s.Size < Sizes.Length) return Sizes[s.Size].Cells; // the host's choice (user, 2026-12-01)
            return Settlements.Settlements.Count >= 2 ? 512 : 256; // no choice (tests): a bigger map from 2 settlements on
        }

        /// <summary>Test only (TestZombieFactor, percent): scales the infected population of a new map. 100 = the lobby's choice.</summary>
        private static float ZombieFactor()
        {
            int percent = 0;
            try { percent = Config.Load(ModEntry.DataPath).TestZombieFactor; } catch { }
            if (percent > 0) return percent / 100f;
            // The density the host chose, on every map size (user, 2026-12-01: too few zombies on 512). It was halved on 512
            // while the zombies ran on one core; with parallel zombies and flow fields a full 512 map keeps up.
            return 1f;
        }

        /// <summary>The loading screen tips, as the game's own new-game button passes them.</summary>
        private static List<string> LoadingMessages(ZXGame game)
        {
            try
            {
                int col = ZXGame.GetNColTranslated("LoadingMessages", "Text");
                return game.TableManagerStrings["LoadingMessages"].Rows.Select(r => r.Value[col]).ToList();
            }
            catch
            {
                return new List<string> { "" };
            }
        }
    }
}
