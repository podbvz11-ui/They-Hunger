using System;
using System.IO;
using System.Linq;
using System.Threading;
using AX.ModLoader;
using HarmonyLib;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// Editor-only helper mod. The patches are harmless in the game itself (they only act while the editor's
    /// File > New runs, or while a command of ours runs), and the command runner only starts once the editor
    /// window (FMain) exists.
    /// </summary>
    public class EditorEntry : IModEntry
    {
        internal static string ModPath { get; private set; }
        internal static Harmony Harmony { get; private set; }

        public override void OnLoad(Mod mod)
        {
            ModPath = mod.ModPath;
            bool editorArg = Environment.GetCommandLineArgs().Any(a => string.Equals(a, "-editor", StringComparison.OrdinalIgnoreCase));
            Log.Init(Path.Combine(ModPath, "TheyHungerEditor.log"));
            Log.Write("OnLoad. args=" + string.Join(" ", Environment.GetCommandLineArgs().Skip(1)) + " editorArg=" + editorArg);
            MapSize.ReadSetting();
            try
            {
                Harmony = new Harmony("theyhunger.editor");
                Harmony.PatchAll(typeof(EditorEntry).Assembly);
                Log.Write("Patches applied. New map size = " + MapSize.Setting);
            }
            catch (Exception ex) { Log.Write("Patching failed: " + ex); return; }

            // The editor window is created after the mods load; wait for it on a background thread.
            var t = new Thread(Commands.WaitForEditor) { IsBackground = true, Name = "TheyHungerEditor" };
            t.Start();
        }
    }

    internal static class Log
    {
        private static string _path;
        private static readonly object Lock = new object();

        public static void Init(string path)
        {
            _path = path;
            try { File.WriteAllText(_path, ""); } catch { }
        }

        public static void Write(string text)
        {
            if (_path == null) return;
            lock (Lock)
            {
                try { File.AppendAllText(_path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine); } catch { }
            }
        }
    }
}
