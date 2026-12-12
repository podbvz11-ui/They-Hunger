using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// The mod's version, small and light grey, in the main menu: "TAB Multiplayer build-20261205-2117" for a released build,
    /// else "TAB Multiplayer dev build 9F5A292A125F". For troubleshooting and tests (user base rule, 2026-12-05).
    /// UI only: it never touches simulation state. It is a child of the start screen clip, so it lives exactly as long as
    /// the start screen and is there again every time the player returns to the menu.
    ///
    /// Placement: the first free spot of bottom-left corner, above the game's "@Version" text, top-left corner, measured
    /// against every start-screen control (screen-filling background art excepted). Its Z is above every other child of the
    /// clip: a new object has Z 0, and a parent draws its children in Z order, so at Z 0 it was drawn first and hidden under
    /// the full-screen background art (2026-12-05 screenshot check: invisible).
    /// </summary>
    internal static class MenuVersion
    {
        private static DXTextObject _text;

        internal static string Text() =>
            UpstreamConflict.Active ? UpstreamConflict.MenuText
                : "They Hunger " + MultiplayerMenu.BuildText(BuildInfo.Release is string r ? r : "dev build " + BuildInfo.Id);

        /// <summary>Only this line's patches: the run where the original TAB Multiplayer is enabled too (UpstreamConflict).</summary>
        internal static void PatchAlone(Harmony harmony)
        {
            harmony.CreateClassProcessor(typeof(OnLoadPatch)).Patch();
            harmony.CreateClassProcessor(typeof(ShowScenePatch)).Patch();
        }

        [HarmonyPatch(typeof(ZXSystem_StartScreen), nameof(ZXSystem_StartScreen.OnLoad))]
        private static class OnLoadPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_StartScreen __instance)
            {
                try { Create(__instance); }
                catch (Exception ex) { Log.Error("MenuVersion: could not show the mod version in the main menu", ex); }
            }
        }

        /// <summary>The game fades its version text in 2 s after the menu appears; ours does the same, so it never shows alone.
        /// After the fade-in starts (the menu is laid out by then) the overlap check runs again and is logged.</summary>
        [HarmonyPatch(typeof(ZXSystem_StartScreen), nameof(ZXSystem_StartScreen.ShowScene))]
        private static class ShowScenePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_StartScreen __instance)
            {
                DXTextObject t = _text;
                if (t == null) return;
                try
                {
                    t.Visible = false;
                    t.Opacity = 0f;
                    DXHelper_Task.ExecuteWithDelay(2000, () =>
                    {
                        try
                        {
                            t.Opacity = 0f;
                            t.Animation.MakeObjectVisible = true;
                            t.Animation.NewClip().NewTransition(500).RangeOpacity = new DXRange<float?>(1f);
                            DXObject clip = __instance._OStartScreen;
                            if (clip == null || t.Parent != clip) return;
                            List<string> hits = Overlaps(clip, t, t.Area);
                            Log.Info("MenuVersion: after fade-in at " + Rect(t.Area) + ", Z " + t.Z + ", screen " + F(clip.Width) + "x" + F(clip.Height)
                                     + (hits.Count == 0 ? ", clear of every control" : ", OVERLAPS " + string.Join("; ", hits)));
                        }
                        catch (Exception ex) { Log.Error("MenuVersion: fade-in failed", ex); }
                    });
                }
                catch (Exception ex) { Log.Error("MenuVersion: fade-in failed", ex); }
            }
        }

        private static void Create(ZXSystem_StartScreen screen)
        {
            _text = null;
            DXObject_ProjectClip clip = screen._OStartScreen;
            if (clip == null) return;
            DXObject version = clip.ObjectByID("@Version");
            string text = Text();
            float u = DXScene.ScreenVirtualUnit;
            float W = clip.Width, H = clip.Height;

            // The game's own version font when we can read it, else the small interface font; left-aligned, sized to the text.
            var vt = version as DXTextObject;
            DXTextRenderer renderer = (vt?.TextRenderer ?? TextTemplates.Interface.get_Normal()).GetNewStyle(null, ContentAlignment.MiddleLeft);
            var t = new DXTextObject
            {
                TextRenderer = renderer,
                Text = text,
                Clip = false,
                MouseClickInteractionEnabled = false,
                ColorHue = UpstreamConflict.Active ? Color.FromArgb(255, 120, 90) : Color.LightGray,
            };
            float w;
            try { w = t.ComputeWidth(); } catch { w = 0f; }
            t.Width = (w > 1f ? (float)Math.Ceiling(w) : u * 300f) + u * 4f;
            t.SetHeightAutomatically();
            float tw = t.Width, th = t.Height;

            // Above every other control of the start screen (a parent draws its children in Z order).
            t.Z = clip.Children.Select(c => c.Z).DefaultIfEmpty(0).Max() + 1;

            // Candidates in order of preference (clip coordinates).
            var candidates = new List<(string Name, PointF P)>();
            // The long "original TAB Multiplayer is on" notice: top centre, where nothing of the menu is.
            if (UpstreamConflict.Active) candidates.Add(("top centre", new PointF((W - tw) / 2f, u * 12f)));
            candidates.Add(("bottom-left corner", new PointF(u * 8f, H - th - u * 6f)));
            if (version != null)
            {
                RectangleF a = InClip(clip, version);
                // The loader doubled @Version's height for its own line; an "update available" hint adds a line above.
                int lines = string.IsNullOrEmpty(vt?.Text) ? 2 : vt.Text.Trim('\r', '\n').Split('\n').Length;
                float textTop = Math.Min(a.Top, a.Bottom - lines * (a.Height / 2f));
                candidates.Add(("above the game's version", new PointF(a.Right - tw, textTop - u * 2f - th)));
            }
            candidates.Add(("top-left corner", new PointF(u * 8f, u * 6f)));

            string where = null;
            List<string> hits = null;
            foreach (var c in candidates)
            {
                var r = new RectangleF(c.P, new SizeF(tw, th));
                if (r.Left < 0 || r.Top < 0 || r.Right > W || r.Bottom > H) continue;
                List<string> h = Overlaps(clip, null, r);
                if (hits == null || h.Count < hits.Count) { where = c.Name; hits = h; t.Location = c.P; }
                if (h.Count == 0) break;
            }
            if (where == null) { where = "bottom-left corner (no candidate fits the screen)"; hits = new List<string>(); t.Location = candidates[0].P; }

            clip.AddObject(t);
            _text = t;

            Log.Info("MenuVersion: shown '" + text + "' at " + F(t.Location.X) + "," + F(t.Location.Y)
                     + " (" + where + ", size " + F(tw) + "x" + F(th) + ", Z " + t.Z
                     + ", @Version " + (version != null ? Rect(InClip(clip, version)) + " Z " + version.Z : "missing")
                     + ", screen " + F(W) + "x" + F(H) + ", unit " + u.ToString("0.###", CultureInfo.InvariantCulture) + ")"
                     + (hits.Count == 0 ? " clear of every control" : " OVERLAPS " + string.Join("; ", hits)));
        }

        /// <summary>Every start-screen control whose area intersects <paramref name="r"/> (clip coordinates). Objects that cover
        /// most of the screen (background art, sky, full-screen frames) and their children are skipped, as is <paramref name="self"/>.</summary>
        private static List<string> Overlaps(DXObject clip, DXObject self, RectangleF r)
        {
            var hits = new List<string>();
            float W = clip.Width, H = clip.Height;
            void Walk(DXObject parent, PointF origin, int depth)
            {
                foreach (DXObject o in parent.Children.ToList())
                {
                    if (o == null || o == self) continue;
                    RectangleF a = o.Area;
                    a.Offset(origin);
                    if (a.Width <= 0 || a.Height <= 0) continue;
                    if (a.Width >= W * 0.6f && a.Height >= H * 0.6f) continue;   // background-sized
                    if (a.IntersectsWith(r)) hits.Add((string.IsNullOrEmpty(o.ID) ? o.GetType().Name : o.ID) + " " + Rect(a));
                    if (depth < 4) Walk(o, a.Location, depth + 1);
                }
            }
            Walk(clip, PointF.Empty, 0);
            return hits;
        }

        /// <summary>An object's area in the start screen clip's coordinates (the parents' locations added up, no scaling).</summary>
        private static RectangleF InClip(DXObject clip, DXObject o)
        {
            RectangleF a = o.Area;
            for (DXObject p = o.Parent; p != null && p != clip; p = p.Parent) a.Offset(p.Location);
            return a;
        }

        private static string F(float v) => v.ToString("0", CultureInfo.InvariantCulture);
        private static string Rect(RectangleF r) => F(r.X) + "," + F(r.Y) + " " + F(r.Width) + "x" + F(r.Height);
    }
}
