using System;
using System.IO;
using System.Threading;

namespace TABMultiplayer
{
    /// <summary>
    /// Test scripts end a game window with quit[.iN].trigger instead of killing it (2026-12-12). A killed game never
    /// raises ProcessExit, so the mod loader keeps LastGameExitedNormally = false, and the next start (the player's own,
    /// too) asks "the game did not shut down normally, disable all mods?". Environment.Exit raises ProcessExit: the loader
    /// records a normal exit, and the mod's own exit handlers run. A background thread, so it also works while the game is
    /// loading or a dialog waits; it never touches simulation state. tools/dialog-guard.ps1 Stop-TestGames writes it.
    /// </summary>
    internal static class QuitTrigger
    {
        private static Thread _thread;

        internal static void Start()
        {
            if (_thread != null) return;
            string path = Path.Combine(ModEntry.DataPath, "quit" + Instance.FileSuffix + ".trigger");
            try { if (File.Exists(path)) File.Delete(path); } catch { } // left over from an earlier run: not for this one
            _thread = new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(250);
                    try
                    {
                        if (!File.Exists(path)) continue;
                        File.Delete(path);
                        Log.Info("QuitTrigger: a test script asked this window to end; exiting normally");
                        Environment.Exit(0);
                    }
                    catch (Exception ex) { Log.Error("QuitTrigger failed", ex); Thread.Sleep(2000); }
                }
            }) { IsBackground = true, Name = "TheyHunger.QuitTrigger" };
            _thread.Start();
        }
    }
}
