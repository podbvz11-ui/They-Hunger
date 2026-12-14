using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Phase C step 7: every settlement has a colour (the lobby colour of its lowest slot; never red, that is the
    /// zombies). Looks only, nothing here touches the simulation:
    ///  - the minimap dots and selection circles of its units and buildings (ZXEntity.MinimapColor);
    ///  - a light tint on its units and buildings (SceneObject.ColorHue), unless the game is using that colour itself
    ///    (e.g. lime for a building being placed);
    ///  - veterans keep the settlement colour instead of the game's yellow veteran skin. The chevron that floated above
    ///    them (user 2026-12-01) is gone (user 2026-12-14: "유닛위에 뜨는 화살표 표시 삭제"); the selection panel shows the rank.
    /// </summary>
    internal static class Colors
    {
        // Index = lobby colour (Session.ColorNames: Blue, Green, Yellow, Purple, Cyan, Orange, Pink, White).
        private static readonly Color[] MapColors =
        {
            Color.FromArgb(70, 150, 255), Color.FromArgb(70, 225, 70), Color.FromArgb(255, 220, 40), Color.FromArgb(185, 95, 255),
            Color.FromArgb(40, 220, 230), Color.FromArgb(255, 145, 30), Color.FromArgb(255, 110, 190), Color.FromArgb(235, 235, 235),
        };
        private static readonly Color[] Tints =
        {
            Color.FromArgb(115, 160, 255), Color.FromArgb(135, 255, 135), Color.FromArgb(255, 230, 100), Color.FromArgb(195, 130, 255), // stronger (user, 2026-12-01)
            Color.FromArgb(120, 240, 245), Color.FromArgb(255, 180, 100), Color.FromArgb(255, 150, 210), Color.FromArgb(250, 250, 250),
        };

        private static readonly Dictionary<ulong, Color> Applied = new Dictionary<ulong, Color>();
        private static int _frame;

        public static void Reset()
        {
            Applied.Clear();
            Rings.Clear();
            RingColor.Clear();
            RingOwner.Clear();
        }

        /// <summary>Lobby colour index of a settlement: that of its lowest player slot.</summary>
        private static int ColorIndex(int settlement)
        {
            foreach (Net.Session.Slot slot in Net.Session.Slots)
                if (Settlements.SettlementOfPlayer(slot.Player) == settlement) return Math.Max(0, slot.Color) % MapColors.Length;
            return (settlement - 1) % MapColors.Length;
        }

        public static Color MapColor(int settlement) => MapColors[ColorIndex(settlement)];

        /// <summary>A player's own lobby colour (their slot's colour), e.g. for the circles around what they selected.</summary>
        public static Color PlayerColor(int player) =>
            player >= 1 && player <= Net.Session.Slots.Length ? MapColors[Math.Max(0, Net.Session.Slots[player - 1].Color) % MapColors.Length] : Color.White;

        [HarmonyPatch(typeof(ZXEntity), nameof(ZXEntity.MinimapColor), MethodType.Getter)]
        private static class MinimapColorPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity __instance, ref Color? __result)
            {
                if (!Settlements.Active || !__result.HasValue || __instance._Team != ZXTeamType.Player) return;
                int s = Settlements.OwnerOf(__instance);
                if (s > 0) __result = VersusFog.HideOnMinimap(__instance) ? (Color?)null : MapColor(s);
            }
        }

        /// <summary>
        /// No veteran skin (the game's colour change), in every game (user, 2026-12-03: "not another colour"; the chevrons
        /// that showed the rank instead were taken off 2026-12-14). Looks only:
        /// UpdateStyle sets nothing but the sprite's shader, saturation and contrast.
        /// </summary>
        [HarmonyPatch(typeof(CVeteranUnit), "UpdateStyle")]
        private static class VeteranStylePatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => false;
        }

        /// <summary>Main thread, before drawing (no logic tick running): tints and rings, every 10th frame.</summary>
        [HarmonyPatch(typeof(DXGame), "RenderFrame")]
        private static class RenderFramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (!Determinism.DeterminismTest.LevelReady) return;
                if (++_frame % 10 != 0) return;
                if (!(Settlements.Active || TestAll > 0)) return;
                try
                {
                    Update();
                    // Test (TestGatherAtTick): the camera stays on the gathering point (colour screenshots).
                    int gather = Determinism.DeterminismTest.CurrentConfig?.TestGatherAtTick ?? 0;
                    // Test (TestColorAllSettlement): the camera on the Command Center (colour screenshots of a normal save).
                    if (TestAll > 0 && Determinism.DeterministicClock.Ticks > 60 && ZXSystem_GameLevel.get_Current()?.CurrentCommandCenter is CommandCenter cc)
                        ZXSystem_GameLevel.get_Current().CenterCameraAtCell(new Point(cc.CellX + 2, cc.CellY + 2), 24);
                    if (gather > 0 && Determinism.DeterministicClock.Ticks > gather && Settlements.StartCells.Count > 0)
                    {
                        Point c = Settlements.StartCells[0];
                        ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(new Point(c.X + 5, c.Y + 6), 18);
                    }
                }
                catch (Exception ex) { Log.Error("Settlements: colours failed", ex); }
            }
        }

        /// <summary>Test only (ini TestColorAllSettlement): every player entity of a normal game in that settlement's colour.</summary>
        private static int TestAll => Determinism.DeterminismTest.CurrentConfig?.TestColorAllSettlement ?? 0;

        private static void Update()
        {
            var seen = new HashSet<ulong>();
            foreach (DXEntity d in DXGame.Current.Entities)
            {
                if (!(d is ZXEntity e) || e.Disposed || e._Team != ZXTeamType.Player) continue;
                DXObject o = e.SceneObject;
                if (o == null) continue;
                int s = Settlements.OwnerOf(e);
                if (s == 0 && TestAll > 0) s = TestAll;
                if (s == 0) continue;
                seen.Add(e.ID);
                // The accent colour of the sprite becomes the settlement's colour (no filter over the whole sprite).
                ApplyColour(e, o, s);
                CSelectable selectable = e.get_CSelectable();
                if (selectable?._OSelector != null) selectable._OSelector.ColorHue = MapColor(s); // made before the owner was known
                UpdateRing(e, o, s);
                VersusFog.UpdateForeign(e, o);
            }
            foreach (ulong gone in Applied.Keys.Where(id => !seen.Contains(id)).ToList()) Applied.Remove(gone);
            foreach (ulong gone in Rings.Keys.Where(id => !seen.Contains(id)).ToList()) RemoveRing(gone);
        }

        // ---------------- settlement ring under every unit (user, 2026-12-10: "own units must be easy to tell apart") ----------------

        private static readonly Dictionary<ulong, DXObject> Rings = new Dictionary<ulong, DXObject>();
        private static readonly Dictionary<ulong, int> RingColor = new Dictionary<ulong, int>();
        private static readonly Dictionary<int, DXImage> RingImages = new Dictionary<int, DXImage>();

        private static readonly Dictionary<ulong, ZXEntity> RingOwner = new Dictionary<ulong, ZXEntity>();

        /// <summary>
        /// The ring lies on the ground under the unit, where the game draws its selection circle (the isometric middle
        /// layer, under the sprites, in world units), so it is lit and shaded like the ground and never covers the unit.
        /// </summary>
        private static void UpdateRing(ZXEntity e, DXObject o, int s)
        {
            if (!(e is Unit)) return;
            DXObject layer = DXIsometricGridObject.Current?.IsometricMiddle;
            if (layer == null) return;
            int ci = ColorIndex(s);
            bool has = Rings.TryGetValue(e.ID, out DXObject ring);
            if (has && (ring.Parent != layer || !RingColor.TryGetValue(e.ID, out int shown) || shown != ci)) { RemoveRing(e.ID); has = false; }
            if (!has)
            {
                ring = new DXObject { Image = RingImage(ci), InheritImageAttributes = false };
                layer.AddObject(ring);
                Rings[e.ID] = ring;
                RingColor[e.ID] = ci;
                RingOwner[e.ID] = e;
            }
            float size = Math.Max(e.Width, e.Height) * e.SelectorAreaFactor * RingWidth;
            ring.Width = size;
            ring.Height = size;
            ring.Center = e.Position;
        }

        /// <summary>Every frame: the rings follow their units (the colours are checked only every 10th frame).</summary>
        /// <summary>
        /// The ring follows the unit where it is drawn. The frame's render update (DXGame.SetCamera, in parallel) puts the
        /// smooth, interpolated position into Position (display only, Determinism.RenderPosition) and the next logic tick
        /// puts the tick's position back, so reading Position later in the frame (RenderFrame) sometimes saw one and
        /// sometimes the other: the ring stuttered behind a walking unit (user, 2026-12-10). Here it reads the drawn
        /// position, right after the game set it. Rings changes only in RenderFrame (main thread, not during this loop),
        /// and each call touches only its own unit's ring.
        /// </summary>
        [HarmonyPatch(typeof(DXEntity), "UpdateSceneObjectParallel")]
        private static class RingFollowPatch
        {
            [HarmonyPostfix]
            private static void Postfix(DXEntity __instance)
            {
                if (Rings.Count == 0 || !Rings.TryGetValue(__instance.ID, out DXObject ring)) return;
                ring.Center = __instance.Position;
            }
        }

        private static float RingWidth => (Determinism.DeterminismTest.CurrentConfig?.TestRingPercent ?? 0) > 0 ? Determinism.DeterminismTest.CurrentConfig.TestRingPercent / 100f : 1.4f;

        private static Color Lighter(Color c) => Color.FromArgb(Math.Min(255, c.R + 40), Math.Min(255, c.G + 40), Math.Min(255, c.B + 40));

        private static void RemoveRing(ulong id)
        {
            if (!Rings.TryGetValue(id, out DXObject ring)) return;
            Rings.Remove(id);
            RingColor.Remove(id);
            RingOwner.Remove(id);
            try { ring.Parent?.RemoveObject(ring); }
            catch (Exception ex) { Log.Error("Settlements: removing a ring failed", ex); }
        }

        /// <summary>A thick ring in the settlement colour with a dark edge, slightly filled: clear on grass, earth and snow.</summary>
        private static DXImage RingImage(int colorIndex)
        {
            if (RingImages.TryGetValue(colorIndex, out DXImage image)) return image;
            Color c = MapColors[colorIndex];
            image = DXImage.FromFunction(() =>
            {
                var bmp = new Bitmap(256, 256);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    var r = new RectangleF(16, 16, 224, 224);
                    using (Brush fill = new SolidBrush(Color.FromArgb(90, c))) g.FillEllipse(fill, r);
                    using (Pen edge = new Pen(Color.FromArgb(220, 0, 0, 0), 30f)) g.DrawEllipse(edge, r);
                    using (Pen ring = new Pen(Color.FromArgb(255, c), 18f)) g.DrawEllipse(ring, r);
                }
                return bmp;
            });
            RingImages[colorIndex] = image;
            return image;
        }

        // ---------------- unit colours (user, 2026-12-01: a native colour change instead of a filter) ----------------

        // The game's own veteran look replaces one colour of the sprite (CVeteranUnit: Rangers and Soldiers orange,
        // Snipers red-brown) with a shader. We use the same shader with the settlement colour as the target.
        private static readonly Dictionary<long, DXShaderEffect_ReplaceColor> Shaders = new Dictionary<long, DXShaderEffect_ReplaceColor>();

        // Hue distance (0..1 of the colour wheel) that still counts as green: 0.08 = about 30 degrees, so yellow-green and
        // blue-green parts change, olive, brown and grey do not.
        private static float BuildingFactor => (Determinism.DeterminismTest.CurrentConfig?.TestBuildingColorPercent ?? 0) > 0 ? Determinism.DeterminismTest.CurrentConfig.TestBuildingColorPercent / 100f : 0.08f;

        private static DXShaderEffect_ReplaceColor ShaderFor(DXEntity e, int colorIndex)
        {
            // Snipers: red-brown (the game's veteran choice); other units: orange; buildings: the red of their banners.
            int kind = e is Sniper ? 1 : e is Unit ? 0 : 2;
            long key = kind * 100 + colorIndex;
            if (!Shaders.TryGetValue(key, out DXShaderEffect_ReplaceColor shader))
            {
                // Buildings (user, 2026-12-01): their green parts take the settlement colour, the rest keeps its own colours.
                Color source = kind == 1 ? Color.FromArgb(128, 57, 33) : kind == 0 ? Color.Orange : Color.FromArgb(40, 160, 40);
                Shaders[key] = shader = new DXShaderEffect_ReplaceColor(source, MapColors[colorIndex], kind == 2 ? BuildingFactor : 0.25f);
            }
            return shader;
        }

        private static void ApplyColour(DXEntity e, DXObject o, int s)
        {
            DXShaderEffect_ReplaceColor shader = ShaderFor(e, ColorIndex(s));
            if (!ReferenceEquals(o.ShaderEffect, shader)) o.ShaderEffect = shader;
        }

        /// <summary>The game resets a sprite's look (also its shader) on state changes: put the colour back at once.</summary>
        [HarmonyPatch(typeof(DXComponentDefaultVisualState), nameof(DXComponentDefaultVisualState.ApplyStyle))]
        private static class ApplyStylePatch
        {
            [HarmonyPostfix]
            private static void Postfix(DXComponentDefaultVisualState __instance, DXObject o)
            {
                if (!Settlements.Active || o == null || !(__instance.Entity is ZXEntity z) || z._Team != ZXTeamType.Player) return;
                int s = Settlements.OwnerOf(z);
                if (s > 0) ApplyColour(z, o, s);
            }
        }
    }
}
