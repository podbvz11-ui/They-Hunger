using System;
using System.Linq;
using System.Reflection;
using AX.ModLoader;
using HarmonyLib;

namespace TABMultiplayer
{
    /// <summary>
    /// Entry point. TABModLoader instantiates the first non-abstract IModEntry subclass
    /// it finds in a DLL at the top level of the mod folder.
    /// </summary>
    public class ModEntry : IModEntry
    {
        public const string HarmonyId = "theyhunger.mod";

        internal static Mod Mod { get; private set; }
        internal static Harmony Harmony { get; private set; }

        /// <summary>
        /// True when this copy was installed from the Steam Workshop: TABModLoader unpacks a subscribed item into
        /// Mods\&lt;item id&gt; (a number) and deletes that whole folder on every update. Steam updates it, not our Updater.
        /// </summary>
        internal static bool IsWorkshopCopy { get; private set; }

        /// <summary>
        /// Where the mod keeps its own files (ini, logs, replays, game zips, runs, triggers). The mod folder itself,
        /// except for a Workshop copy: TABModLoader wipes that folder on every update, so its data lives in
        /// Documents\My Games\They Are Billions\TABMultiplayer instead. The DLL and release.txt stay in Mod.ModPath.
        /// </summary>
        internal static string DataPath { get; private set; }

        private static void ResolvePaths(string modPath)
        {
            DataPath = modPath;
            try
            {
                string folder = System.IO.Path.GetFileName(modPath.TrimEnd('\\', '/'));
                IsWorkshopCopy = folder.Length > 0 && folder.All(char.IsDigit);
                if (!IsWorkshopCopy) return;
                string data = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "My Games", "They Are Billions", "TheyHunger");
                System.IO.Directory.CreateDirectory(data);
                DataPath = data;
            }
            catch { DataPath = modPath; } // keep working from the mod folder rather than not at all
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern System.IntPtr GetModuleHandle(string name);

        private static string CpuName()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    return ((key?.GetValue("ProcessorNameString") as string) ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "?").Trim();
            }
            catch { return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "?"; }
        }

        public override void OnLoad(Mod mod)
        {
            Mod = mod;
            ResolvePaths(mod.ModPath);
            Instance.Claim();
            Log.Init(DataPath);
            bool upstream = UpstreamConflict.Detect(); // the original TAB Multiplayer enabled too: patch nothing but the menu line
            ExitWatchdog.Install();
            if (!upstream) Determinism.OwnPhysics.Load(DataPath); // before the game loads its own physics library
            AppDomain.CurrentDomain.FirstChanceException += (s, e) => { if (e.Exception is AccessViolationException) Log.Error("Access violation (first chance): " + e.Exception.Message + " at " + Environment.StackTrace); };
            // Test scripts map "instance N" to its process through this file (the Steam-started process is not the first one).
            try { System.IO.File.WriteAllText(System.IO.Path.Combine(DataPath, "instance" + Instance.FileSuffix + ".pid"), System.Diagnostics.Process.GetCurrentProcess().Id.ToString()); } catch { }
            QuitTrigger.Start(); // test scripts end the window with quit[.iN].trigger rather than killing it
            try
            {
                Log.Info("They Hunger " + BuildInfo.Describe() + " loaded (instance " + Instance.Id + ").");
                Log.Info("Mod path: " + mod.ModPath + (IsWorkshopCopy ? " (Steam Workshop copy; data in " + DataPath + ")" : ""));
                // Research (own physics build): is the game's physics library already loaded when the mod starts?
                Log.Info("Physics library loaded before the mod: " + (GetModuleHandle("DXPhysicsNative.dll") != System.IntPtr.Zero));
                Log.Info("Game: " + typeof(ZX.ZXGame).Assembly.GetName().Version
                         + ", CLR " + Environment.Version
                         + ", 64-bit process: " + Environment.Is64BitProcess
                         + ", CPUs: " + Environment.ProcessorCount
                         + ", CPU: " + CpuName()); // desyncs between different processors (2026-12-03): which ones played
                Log.Info("Harmony: " + typeof(Harmony).Assembly.GetName().Version);

                Harmony = new Harmony(HarmonyId);
                Config config = Config.Load(DataPath); // also writes the default ini on first run
                Log.Info("Config: " + config);
                // A Workshop copy is updated by Steam (TABModLoader reinstalls it when the item's version is higher).
                if (IsWorkshopCopy) Log.Info("Updater: off for a Steam Workshop copy (Steam updates it)");
                else if (Updater.CheckAndUpdate(mod.ModPath, config.AutoUpdate)) return; // a newer build was installed; the game restarts
                Log.Info("Mod version: " + BuildInfo.Display());
                if (upstream)
                {
                    UI.MenuVersion.PatchAlone(Harmony);
                    Log.Info("UpstreamConflict: only the main-menu line is patched");
                    return;
                }
                Determinism.SaveRestorer.UseTestFolder = config.TestSaveFolder; // fixed for the whole process
                if (config.TestSaveFolder) Log.Info("TestSaveFolder: saves go to " + Determinism.SaveRestorer.InstanceSavesFolder);
                CampaignGuard.Run(config); // save inventory, snapshot and recovery of lost single-player saves (2026-12-05), before any save is listed
                Determinism.BehaviourModel.Prepare(); // the behaviour trees and their checksum, the same in every process (before any save is read)
                // Desync fix (2026-12-04, the tick-6/9 idle-zombie angle desync of new co-op maps): DXMath.Atan2 fills its lookup table
                // lazily and not thread-safely (it publishes the array first, then fills it). The first angles of a game are computed
                // by many zombie-phase workers at once, and a worker that sees the half-filled table reads 0 and gets 180 or 0
                // degrees instead of the real angle. One call here, before any game thread runs, fills it completely.
                DXVision.DXMath.Atan2(1f, 1f);
                Determinism.SaveRestorer.RestoreIfConfigured(DataPath, config);
                Determinism.AutoRunner.Init(config);
                Net.AutoSession.Configure(config);
                Net.RepaintPump.Start();
                Determinism.LoadDrawPause.Enabled = !config.DrawDuringLoad;
                UI.MapPing.Init();
                Determinism.SettingsVariation.Configure(config);
                Determinism.BackgroundTest.Configure(config); // test windows: windowed, never activated, silent (before the game window exists)
                Determinism.AngleWatch.PatchWanted = !string.IsNullOrWhiteSpace(config.WatchEntities);
                Determinism.HiddenStateProbe.Wanted = config.RecordHiddenState;
                Net.SaveFilter.Wanted = config.SaveTypeFilter; // security: only known types in a save from the host
                // One patch class at a time, so a single failing patch doesn't disable all the others.
                foreach (Type type in AccessTools.GetTypesFromAssembly(Assembly.GetExecutingAssembly()))
                {
                    if (!type.IsDefined(typeof(HarmonyPatch), false)) continue; // not a patch class
                    try
                    {
                        Harmony.CreateClassProcessor(type).Patch();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Patch class " + type.FullName + " failed", ex);
                    }
                }
                Settlements.ZombieWallSight.PatchCallers(Harmony); // They Hunger: ranged zombies cannot spit over rock
                Determinism.SceneRandomPatcher.Apply(Harmony, typeof(DXVision.DXScene).Assembly, typeof(ZX.ZXGame).Assembly);
                Determinism.FieldReadPatcher.Apply(Harmony,
                    AccessTools.Field(typeof(DXVision.DXWorldGrid), nameof(DXVision.DXWorldGrid.VisibleCells)),
                    AccessTools.Method(typeof(Determinism.SimVisibility), nameof(Determinism.SimVisibility.VisibleCells)),
                    typeof(DXVision.DXWorldGrid), // it maintains the field itself
                    typeof(DXVision.DXScene).Assembly, typeof(ZX.ZXGame).Assembly);
                Determinism.FieldReadPatcher.Apply(Harmony,
                    AccessTools.Field(typeof(ZX.Components.CSprite), nameof(ZX.Components.CSprite._CurrentFactorFrame)),
                    AccessTools.Method(typeof(Determinism.SimSprite), nameof(Determinism.SimSprite.CurrentFactorFrame)),
                    typeof(ZX.Components.CSprite), // it computes the field itself
                    typeof(ZX.ZXGame).Assembly);
                Determinism.FieldReadPatcher.Apply(Harmony,
                    AccessTools.Field(typeof(DXVision.DXObject), nameof(DXVision.DXObject.IsPixelAreaVisible)),
                    AccessTools.Method(typeof(Determinism.SimVisibility), nameof(Determinism.SimVisibility.IsPixelAreaVisible)),
                    typeof(DXVision.DXObject), typeof(ZX.ZXGame).Assembly);
                Determinism.FieldReadPatcher.Apply(Harmony,
                    AccessTools.Field(typeof(DXVision.DXObject), nameof(DXVision.DXObject.SkipRenderingInNextFrame)),
                    AccessTools.Method(typeof(Determinism.SimVisibility), nameof(Determinism.SimVisibility.SkipRenderingInNextFrame)),
                    typeof(DXVision.DXObject), typeof(ZX.ZXGame).Assembly);
                if (config.TestStackGuardWide) Determinism.StackGuard.ApplyWide(Harmony);
                Log.Info("Harmony patched methods: " + string.Join(", ",
                    Harmony.GetPatchedMethods().Select(m => m.DeclaringType?.Name + "." + m.Name)));
            }
            catch (Exception ex)
            {
                Log.Error("OnLoad failed", ex);
            }
        }

        public override void OnLoadResources()
        {
            Log.Info("OnLoadResources");
        }

        public override void OnUnload()
        {
            Log.Info("Unloading");
            Harmony?.UnpatchAll(HarmonyId);
        }
    }
}
