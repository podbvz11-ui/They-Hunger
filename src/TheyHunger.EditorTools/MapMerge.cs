using System;
using System.Collections.Generic;
using System.Linq;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;

namespace TheyHunger.EditorTools
{
    /// <summary>
    /// Merges four project files of the same size N into one of size 2N, as quadrants:
    /// sources[0] top-left (0,0), [1] (N,0), [2] (0,N), [3] (N,N). Every map layer is copied cell by cell and every
    /// entity is moved by its quadrant's offset. The sources' command centers and edge unit generators are dropped:
    /// the merged map keeps the single command center its constructor puts in the middle.
    /// </summary>
    internal static class MapMerge
    {
        public static void Merge(string outName, string[] sourceNames)
        {
            if (sourceNames.Length != 4) { Log.Write("  merge needs 4 sources"); return; }
            var sources = sourceNames.Select(n => ZXFile<ZXModFileProject>.LoadFromFile(Commands.ProjectPath(n))).ToArray();
            var levels = sources.Select(s => (ZXModFileCustomLevel)s.ModFile).ToArray();
            int n = levels[0].Level.NCells;
            if (levels.Any(l => l.Level.NCells != n)) { Log.Write("  sources differ in size: " + string.Join(",", levels.Select(l => l.Level.NCells))); return; }

            ZXModFileProject outProject = Commands.NewProject(n * 2);
            var outCustom = (ZXModFileCustomLevel)outProject.ModFile;
            DXLevel outLevel = outCustom.Level;
            var outExt = (ZXLevelExtension)outLevel.Extension;
            ZXMapDrawer dst = outExt.MapDrawer;

            dst.ThemeType = ((ZXLevelExtension)levels[0].Level.Extension).MapDrawer.ThemeType;
            outCustom.Difficulty = levels[0].Difficulty;
            outCustom.InfectedPopulation = levels[0].InfectedPopulation;
            outCustom.ProjectName = outName;
            outCustom.ProjectAuthorName = levels[0].ProjectAuthorName;

            var ids = new HashSet<ulong>(outLevel.Entities.Select(e => e.ID));
            int moved = 0, droppedCc = 0, droppedGen = 0, reId = 0, events = 0;
            for (int q = 0; q < 4; q++)
            {
                int ox = (q % 2) * n, oy = (q / 2) * n;
                var srcExt = (ZXLevelExtension)levels[q].Level.Extension;
                ZXMapDrawer src = srcExt.MapDrawer;
                if (src.ThemeType != dst.ThemeType) Log.Write($"  note: source {q} theme {src.ThemeType} differs; the merged map uses {dst.ThemeType}");
                Copy(src.LayerTerrain, dst.LayerTerrain, ox, oy);
                Copy(src.LayerObjects, dst.LayerObjects, ox, oy);
                Copy(src.LayerRoads, dst.LayerRoads, ox, oy);
                Copy(src.LayerZombies, dst.LayerZombies, ox, oy);
                Copy(src.LayerFortress, dst.LayerFortress, ox, oy);
                Copy(src.LayerPipes, dst.LayerPipes, ox, oy);
                Copy(src.LayerBelts, dst.LayerBelts, ox, oy);

                foreach (DXEntity e in levels[q].Level.Entities.ToList())
                {
                    if (e is CommandCenter) { droppedCc++; Log.Write($"  source {q}: command center at ({e.X:0.#},{e.Y:0.#}) dropped (would be at ({e.X + ox:0.#},{e.Y + oy:0.#}))"); continue; }
                    if (e.GetComponent<CUnitGenerator>() != null) { droppedGen++; continue; }
                    e.X += ox;
                    e.Y += oy;
                    if (!ids.Add(e.ID)) { e.ID = DXGuid.New(); ids.Add(e.ID); reId++; }
                    outLevel.Entities.Add(e);
                    moved++;
                    Log.Write($"  source {q}: {e.GetType().Name} '{e.Name}' ({e.Template?.Name}) moved to ({e.X:0.#},{e.Y:0.#})");
                }
                events += srcExt.LevelEvents.Count;
                outExt.LevelEvents.AddRange(srcExt.LevelEvents);
            }
            outExt.UpdateLevel();
            // UpdateLevel builds the entities drawn from the layers (cliffs, trees, layer zombies). The editor removes them
            // before saving (ZXGame.Editor_OnLevelSaving) and rebuilds them on load; saved copies break loading (Cliff.OnSceneAdded).
            dst.RemoveCurrentEntities(outLevel);
            Log.Write($"  merged: entities moved={moved} (new ids {reId}), command centers dropped={droppedCc}, unit generators dropped={droppedGen}, level events={events}");
            outProject.SaveToFile(Commands.ProjectPath(outName));
            Log.Write("  saved " + Commands.ProjectPath(outName));
            Commands.Report(outName, outLevel);
        }

        private static void Copy<T>(DXGridLayerEnum<T> src, DXGridLayerEnum<T> dst, int ox, int oy) where T : struct, IConvertible
        {
            if (src?.Cells == null || dst?.Cells == null) return;
            T[,] s = src.Cells, d = dst.Cells;
            int w = s.GetLength(0), h = s.GetLength(1);
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    d[x + ox, y + oy] = s[x, y];
        }
    }
}
