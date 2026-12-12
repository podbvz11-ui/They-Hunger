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
    ///  - veterans keep the settlement colour instead of the game's yellow veteran skin, and get a chevron floating
    ///    above them, as in C&C Generals (user, 2026-12-01).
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
        private static readonly Dictionary<ulong, DXObject> Chevrons = new Dictionary<ulong, DXObject>();
        private static int _frame;

        public static void Reset()
        {
            Applied.Clear();
            Chevrons.Clear();
            ChevronSign.Clear();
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
        /// No veteran skin (the game's colour change), in every game: the chevron above the unit shows the rank (user,
        /// 2026-12-03: "veterans get chevrons, not another colour"; before only in settlement games). Looks only:
        /// UpdateStyle sets nothing but the sprite's shader, saturation and contrast.
        /// </summary>
        [HarmonyPatch(typeof(CVeteranUnit), "UpdateStyle")]
        private static class VeteranStylePatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => false;
        }

        /// <summary>Main thread, before drawing (no logic tick running): tints and chevrons, every 10th frame.</summary>
        [HarmonyPatch(typeof(DXGame), "RenderFrame")]
        private static class RenderFramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (!Determinism.DeterminismTest.LevelReady) return;
                if (++_frame % 10 != 0) return;
                if (!(Settlements.Active || TestAll > 0))
                {
                    try { UpdateVeteransOnly(); }
                    catch (Exception ex) { Log.Error("Veterans: chevrons failed", ex); }
                    return;
                }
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
                UpdateChevron(e, o);
                UpdateRing(e, o, s);
                VersusFog.UpdateForeign(e, o);
            }
            foreach (ulong gone in Applied.Keys.Where(id => !seen.Contains(id)).ToList()) Applied.Remove(gone);
            foreach (ulong gone in Chevrons.Keys.Where(id => !seen.Contains(id)).ToList()) RemoveChevron(gone);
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

        /// <summary>A game without settlements (one colony, or single player): only the veteran chevrons.</summary>
        private static void UpdateVeteransOnly()
        {
            var seen = new HashSet<ulong>();
            foreach (DXEntity d in DXGame.Current.Entities)
            {
                if (!(d is Human h) || h.Disposed || h._Team != ZXTeamType.Player || !h.IsVeteran) continue;
                DXObject o = h.SceneObject;
                if (o == null) continue;
                seen.Add(h.ID);
                UpdateChevron(h, o);
            }
            foreach (ulong gone in Chevrons.Keys.Where(id => !seen.Contains(id)).ToList()) RemoveChevron(gone);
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

        // ---------------- veteran chevron ----------------

        /// <summary>
        /// The rank sign above a unit: the game's veteran gets 2 chevrons; with Expert Veterancy (an optional rule,
        /// Extras) rank 1..4 gets that many chevrons and rank 5 a golden star.
        /// </summary>
        private static int SignOf(ZXEntity e)
        {
            int rank = Extras.ExtrasLoader.RankOf(e);
            if (rank > 0) return rank;
            return e is Human h && h.IsVeteran ? 2 : 0;
        }

        private static void UpdateChevron(ZXEntity e, DXObject o)
        {
            int sign = SignOf(e);
            bool has = Chevrons.TryGetValue(e.ID, out DXObject chevron);
            if (sign == 0) { if (has) RemoveChevron(e.ID); return; }
            if (has && chevron.Parent != o) { RemoveChevron(e.ID); has = false; }
            if (!has)
            {
                chevron = new DXObject { Image = ChevronImage(sign), InheritImageAttributes = false };
                o.AddObject(chevron);
                Chevrons[e.ID] = chevron;
                ChevronSign[e.ID] = sign;
            }
            else if (!ChevronSign.TryGetValue(e.ID, out int shown) || shown != sign)
            {
                chevron.Image = ChevronImage(sign); // a new rank
                ChevronSign[e.ID] = sign;
            }
            // In the sprite's own (isometric screen) units: the frame is much bigger than the soldier in the middle of it, and
            // its size changes with the direction the unit faces (user, 2026-12-03: "their size depends strongly on the
            // orientation"). So the size comes from the largest frame seen for this unit type, and the sign sits a fixed
            // distance above the frame's centre (the unit's position): the same size and height whichever way it looks.
            string type = e.Template?.Name ?? e.GetType().Name;
            if (!FrameSize.TryGetValue(type, out SizeF size) || o.Width > size.Width || o.Height > size.Height)
                FrameSize[type] = size = new SizeF(Math.Max(o.Width, size.Width), Math.Max(o.Height, size.Height));
            float w = size.Width * 0.52f; // big and clear (user, 2026-12-03: "clearly visible, cartoony")
            float h = w * SignHeight(sign) / 128f;
            chevron.Width = w;
            chevron.Height = h;
            // The bottom of the sign stays where the 2-chevron sign always ended: taller signs grow upwards.
            float bottom = o.Height / 2f - size.Height * 0.40f + w * 0.4f;
            chevron.Center = new PointF(o.Width / 2f, bottom - h / 2f);
        }

        /// <summary>Per unit type: the largest sprite frame seen (width, height), for a steady chevron.</summary>
        private static readonly Dictionary<string, SizeF> FrameSize = new Dictionary<string, SizeF>();
        private static readonly Dictionary<ulong, int> ChevronSign = new Dictionary<ulong, int>();

        private static void RemoveChevron(ulong id)
        {
            if (!Chevrons.TryGetValue(id, out DXObject chevron)) return;
            Chevrons.Remove(id);
            ChevronSign.Remove(id);
            try { chevron.Parent?.RemoveObject(chevron); }
            catch (Exception ex) { Log.Error("Settlements: removing a chevron failed", ex); }
        }

        /// <summary>Pixel height of a sign's image (all are 128 wide): chevrons stack 38 apart; the star is square.</summary>
        private static int SignHeight(int sign) => sign >= 5 ? 128 : 66 + 38 * sign;

        private static readonly Dictionary<int, DXImage> SignImages = new Dictionary<int, DXImage>();

        private static DXImage ChevronImage(int sign)
        {
            if (SignImages.TryGetValue(sign, out DXImage image)) return image;
            int height = SignHeight(sign);
            image = DXImage.FromFunction(() =>
            {
                // Chunky cartoon chevrons (user, 2026-12-03: "clearly visible, cartoony fits the style"): a thick black
                // outline, a golden fill with a darker lower edge and a light highlight on top. Rank 5: a golden star.
                var bmp = new Bitmap(128, height);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    Pen P(Color c, float width) => new Pen(c, width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                    if (sign >= 5)
                    {
                        PointF[] star = Enumerable.Range(0, 10).Select(i =>
                        {
                            double a = -Math.PI / 2 + i * Math.PI / 5;
                            float r = i % 2 == 0 ? 54f : 23f;
                            return new PointF(64f + r * (float)Math.Cos(a), 68f + r * (float)Math.Sin(a));
                        }).ToArray();
                        using (Pen outline = P(Color.FromArgb(255, 25, 15, 5), 18f)) g.DrawPolygon(outline, star);
                        using (Brush gold = new SolidBrush(Color.FromArgb(255, 255, 200, 40))) g.FillPolygon(gold, star);
                        using (Pen shade = P(Color.FromArgb(255, 205, 120, 10), 5f)) g.DrawPolygon(shade, star);
                        using (Pen shine = P(Color.FromArgb(230, 255, 245, 170), 4f)) g.DrawLines(shine, new[] { star[9], star[0], star[1] });
                    }
                    else
                    {
                        for (int n = 0; n < sign; n++)
                        {
                            int top = 12 + 38 * n;
                            PointF[] v = { new PointF(14, top + 36), new PointF(64, top), new PointF(114, top + 36) };
                            PointF[] low = v.Select(p => new PointF(p.X, p.Y + 4)).ToArray();
                            PointF[] high = v.Select(p => new PointF(p.X, p.Y - 4)).ToArray();
                            using (Pen outline = P(Color.FromArgb(255, 25, 15, 5), 26f)) g.DrawLines(outline, v);
                            using (Pen shade = P(Color.FromArgb(255, 205, 120, 10), 15f)) g.DrawLines(shade, low);
                            using (Pen gold = P(Color.FromArgb(255, 255, 200, 40), 12f)) g.DrawLines(gold, v);
                            using (Pen shine = P(Color.FromArgb(230, 255, 245, 170), 4f)) g.DrawLines(shine, high);
                        }
                    }
                }
                return bmp;
            });
            SignImages[sign] = image;
            return image;
        }
    }
}
