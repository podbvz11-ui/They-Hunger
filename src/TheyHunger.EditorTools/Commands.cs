using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Editor;
using ZX.Entities;
using ZX.GameSystems;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// Runs Mods\TheyHungerEditor\editor-commands.txt once the editor is up, one command per line, on the UI thread.
    /// The file is renamed to editor-commands.done afterwards so it runs once. Results go to TheyHungerEditor.log.
    ///   new NAME              File > New (size from new-map-size.txt), save as Projects\NAME.TABProject
    ///   open NAME             open Projects\NAME.TABProject in the editor
    ///   generate              Generate Level for the open project, then read the .TABLevel back and report it
    ///   make NAME CELLS K     build a test project in code (pattern K = 1..4 water bars), save, don't open
    ///   merge OUT A B C D     merge four 256 projects into one 512 project: A top-left, B top-right, C bottom-left, D bottom-right
    ///   build NAME SEED       draw the They Hunger map (MapBuilder) and save it as a project
    ///   layout NAME PIC [B] [M] build the map from a layout picture (MapLayout), B = outer border in pixels (default 6),
    ///                         M = smallest room in pixels; smaller ones are merged or filled (default 550, 0 = off)
    ///   cells NAME [R] [C] [S] build the map in cell space (MapLayout.Cells): strongholds of every shape, walled on the
    ///                         cell grid, R = typical room side in cells (default 42), C = corridor width (default 8), S = seed
    ///   inspect NAME          report a project file without opening it
    ///   tab N                 select the editor's main tab (1 = Map)
    ///   wait MS / shot FILE.png / exit
    /// </summary>
    internal static class Commands
    {
        private static FMain _form;

        public static void WaitForEditor()
        {
            try
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 300)
                {
                    Thread.Sleep(1000);
                    FMain form = null;
                    try { form = Application.OpenForms.OfType<FMain>().FirstOrDefault(); } catch { }
                    if (form == null || !form.IsHandleCreated || form._ProjectGame == null) continue;
                    if (form.UseWaitCursor) continue; // OnShown clears it when loading is done (the title keeps saying "Loading" until a project opens)
                    Thread.Sleep(2000);
                    _form = form;
                    Log.Write("Editor ready: " + form.Text);
                    form.BeginInvoke(new Action(Run));
                    return;
                }
                Log.Write("No editor window (not running with -editor).");
            }
            catch (Exception ex) { Log.Write("WaitForEditor: " + ex); }
        }

        private static string CommandFile => Path.Combine(EditorEntry.ModPath, "editor-commands.txt");

        private static void Run()
        {
            if (!File.Exists(CommandFile)) { Log.Write("No editor-commands.txt."); return; }
            string[] lines = File.ReadAllLines(CommandFile);
            try { File.Copy(CommandFile, Path.ChangeExtension(CommandFile, ".done"), true); File.Delete(CommandFile); } catch { }
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] a = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                Log.Write("> " + line);
                try { Execute(a); }
                catch (Exception ex) { Log.Write("  FAILED: " + ex); }
            }
            Log.Write("Commands done.");
        }

        private static void Execute(string[] a)
        {
            switch (a[0].ToLowerInvariant())
            {
                case "new":
                    _form._MenuFileNew_Click(null, EventArgs.Empty);
                    _form._FileName = ProjectPath(a[1]);
                    _form.SaveFile(_form._FileName);
                    Report("editor level", _form.Level);
                    break;
                case "open":
                    _form.OpenFile(ProjectPath(a[1]));
                    Report("editor level", _form.Level);
                    break;
                case "generate":
                    Generate();
                    break;
                case "make":
                    Make(a[1], int.Parse(a[2]), int.Parse(a[3]));
                    break;
                case "build":
                    MapBuilder.Build(a[1], int.Parse(a[2]));
                    break;
                case "cells":
                    MapLayout.BuildCells(a[1], a.Length > 2 ? int.Parse(a[2]) : 42, a.Length > 3 ? int.Parse(a[3]) : 8,
                        a.Length > 4 ? int.Parse(a[4]) : 1);
                    break;
                case "layout":
                    MapLayout.Build(a[1], a[2], a.Length > 3 ? int.Parse(a[3]) : 6, a.Length > 4 ? int.Parse(a[4]) : 550);
                    break;
                case "merge":
                    MapMerge.Merge(a[1], a.Skip(2).Take(4).ToArray());
                    break;
                case "inspect":
                {
                    var p = ZXFile<ZXModFileProject>.LoadFromFile(ProjectPath(a[1]));
                    Report(a[1], ((ZXModFileCustomLevel)p.ModFile).Level);
                    break;
                }
                case "wait":
                    Pump(int.Parse(a[1]));
                    break;
                case "tab":
                    _form._TCMain.SelectedIndex = int.Parse(a[1]);
                    Pump(1500);
                    break;
                case "shot":
                    Shot(a[1]);
                    break;
                case "exit":
                    Log.Write("Exit.");
                    Environment.Exit(0);
                    break;
                default:
                    Log.Write("  unknown command");
                    break;
            }
        }

        internal static string ProjectPath(string name) => Path.Combine(ZXGame.get_ProjectsFolder(), name + ".TABProject");

        internal static Bitmap DefaultPreview => _form?._BMPDefaultPreviewImage;

        private static void Generate()
        {
            if (_form.CustomLevel == null || _form._FileName == null) { Log.Write("  no open project"); return; }
            _form.ReadLevel();
            string name = Path.GetFileNameWithoutExtension(_form._FileName);
            string dir = Path.Combine(ZXGame.get_CustomLevelFolder(), name);
            Directory.CreateDirectory(dir);
            _form.GenerateLevelFile(dir, name);
            string file = Path.Combine(dir, name + ".TABLevel");
            Log.Write($"  generated {file} ({new FileInfo(file).Length / 1024} KB)");
            var back = ZXFile<ZXModFile>.LoadFromFile(file) as ZXModFileCustomLevel;
            Report("TABLevel read back", back?.Level);
        }

        /// <summary>A test project built in code: a frame of mountains, K water bars and a grass square, so each source is recognisable.</summary>
        private static void Make(string name, int cells, int k)
        {
            ZXModFileProject p = NewProject(cells);
            var level = ((ZXModFileCustomLevel)p.ModFile).Level;
            var md = ((ZXLevelExtension)level.Extension).MapDrawer;
            int n = cells;
            for (int i = 0; i < k; i++)
                md.LayerTerrain.SetArea(new Rectangle(n / 8 + i * n / 16, n / 8, n / 32, n / 4), ZXMapLayerTerrainType.Water);
            md.LayerTerrain.SetArea(new Rectangle(n * 5 / 8, n * 5 / 8, n / 6, n / 6), ZXMapLayerTerrainType.Grass);
            md.LayerObjects.SetArea(new Rectangle(n / 8, n * 3 / 4, n / 4, n / 16), ZXMapLayerObjectType.Tree);
            md.LayerObjects.SetArea(new Rectangle(n * 3 / 4, n / 8, n / 16, n / 4), ZXMapLayerObjectType.Mountain);
            md.LayerZombies.SetArea(new Rectangle(n / 2 + 10, n / 4, 8, 8), ZXMapLayerZombies.Weak1);
            level.Entities.AddRange(ZXLevelGenerator.CreateDefaultUnitGenerators(level));
            ((ZXModFileCustomLevel)p.ModFile).ProjectName = name;
            md.RemoveCurrentEntities(level); // as the editor does before saving: drop the entities drawn from the layers
            p.SaveToFile(ProjectPath(name));
            Log.Write($"  saved {ProjectPath(name)}");
            Report(name, level);
        }

        internal static ZXModFileProject NewProject(int cells)
        {
            MapSize.Override = cells;
            try
            {
                var p = new ZXModFileProject();
                var custom = new ZXModFileCustomLevel();
                p.ModFile = custom;
                custom.PreviewImage = DefaultPreview;
                return p;
            }
            finally { MapSize.Override = 0; }
        }

        internal static void Report(string label, DXLevel level)
        {
            if (level == null) { Log.Write($"  [{label}] no level"); return; }
            var md = (level.Extension as ZXLevelExtension)?.MapDrawer;
            Log.Write($"  [{label}] NCells={level.NCells} PlayableArea={level.PlayableArea} MapDrawer.NCells={md?.NCells} theme={md?.ThemeType}");
            if (md != null)
            {
                Log.Write("    layers: terrain=" + Dim(md.LayerTerrain?.Cells) + " objects=" + Dim(md.LayerObjects?.Cells) + " roads=" + Dim(md.LayerRoads?.Cells)
                    + " zombies=" + Dim(md.LayerZombies?.Cells) + " fortress=" + Dim(md.LayerFortress?.Cells) + " pipes=" + Dim(md.LayerPipes?.Cells) + " belts=" + Dim(md.LayerBelts?.Cells));
                if (md.LayerTerrain != null)
                    Log.Write("    terrain cells: " + string.Join(", ", md.LayerTerrain.Cells.Cast<ZXMapLayerTerrainType>().GroupBy(v => v).OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count())));
                if (md.LayerObjects != null)
                    Log.Write("    object cells: " + string.Join(", ", md.LayerObjects.Cells.Cast<ZXMapLayerObjectType>().GroupBy(v => v).OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count())));
            }
            var ents = level.Entities.ToList();
            Log.Write($"    entities={ents.Count}: " + string.Join(", ", ents.GroupBy(e => e.GetType().Name).OrderByDescending(g => g.Count()).Take(12).Select(g => g.Key + "=" + g.Count())));
            foreach (var e in ents.Where(e => e is CommandCenter || e.GetComponent<CUnitGenerator>() != null).Take(12))
                Log.Write($"    {e.GetType().Name} at ({e.X:0.#}, {e.Y:0.#}) size {e.Width:0.#}x{e.Height:0.#}");
        }

        private static string Dim(Array a) => a == null ? "null" : a.GetLength(0) + "x" + a.GetLength(1);

        private static void Pump(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(15); }
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        private static void Shot(string file)
        {
            string path = Path.IsPathRooted(file) ? file : Path.Combine(EditorEntry.ModPath, file);
            Rectangle r = _form.Bounds;
            using (var bmp = new Bitmap(r.Width, r.Height))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try { PrintWindow(_form.Handle, hdc, 2); } finally { g.ReleaseHdc(hdc); }
                }
                bmp.Save(path, ImageFormat.Png);
            }
            Log.Write("  screenshot " + path);
        }
    }
}
