using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CS2M.Mods
{
    // Wire schema for one junction. No asset paths, city IDs, undo history,
    // material names, render objects or CLR type identifiers travel with it.
    internal sealed class MarkingDocument
    {
        public string Key = "";
        public int NodeCount;
        public List<ulong> Targets = new();
        public byte[] Geometry = Array.Empty<byte>();
        public Design Layout = new();

        // The fields of these local records are populated by MarkingFormat.
#pragma warning disable CS0649
        internal sealed class Design
        {
            public string CustomName = "";
            public bool HideVanillaLines, HideVanillaArrows;
            public List<Anchor> CustomAnchors = new();
            public List<Offset> AnchorOffsets = new();
            public List<Curve> Curves = new();
            public List<Filler> Fillers = new();
            public List<Symbol> Symbols = new();

            internal bool Empty => !HideVanillaLines && !HideVanillaArrows && string.IsNullOrEmpty(CustomName) &&
                CustomAnchors.Count + AnchorOffsets.Count + Curves.Count + Fillers.Count + Symbols.Count == 0;
        }

        internal sealed class Anchor
        {
            public string Id, HostCurveId, ParentAnchorId;
            public int Kind, DoubleLineSide;
            public float X, Y, Z, DirX, DirZ, HostT;
        }

        internal sealed class Offset
        {
            public string Id;
            public float Dx, Dz;
        }

        internal sealed class Curve
        {
            public string Id, StartAnchorId, EndAnchorId, StrokeGroupId;
            public bool IsStraight, UseFixedGeometry;
            public float[] FixedPts = Array.Empty<float>();
            public float StartHandleScale, EndHandleScale, StartOffX, StartOffZ, EndOffX, EndOffZ;
            public List<Rule> Rules = new();
        }

        internal sealed class Rule
        {
            public string Id, FromCurveId, ToCurveId;
            public int FromHitIndex, ToHitIndex;
            public float FromT, ToT;
            public LineStyle Style = new();
        }

        internal sealed class LineStyle
        {
            public int Kind, Color, SecondaryColor, Layer;
            public bool FlipSide;
            public float Width, DashLength, GapLength, DoubleGap, Phase, CrosswalkLength, EndLaneWidth,
                LateralOffset, SharkBase, SharkHeight, SharkGap, CurbHeight, ArrowWidth;
        }

        internal sealed class Filler
        {
            public string Id;
            public int Kind, Color, BorderColor, Layer;
            public bool DrawBorder;
            public float BorderWidth, StripeWidth, StripeSpacing, AngleDeg, Phase, Inset, HeightOffset, SeedX, SeedZ;
            public List<float> ExtraSeedsXZ = new(), FallbackXY = new();
            public List<Arc> BoundaryArcs = new();
        }

        internal sealed class Arc
        {
            public string CurveId;
            public float T0, T1;
        }

        internal sealed class Symbol
        {
            public string Id, Text, HostCurveId;
            public int Kind, Color, Layer;
            public bool BendAlongCurve;
            public float HostT, LateralOffset, X, Y, Z, YawRad, Width, Length;
        }
#pragma warning restore CS0649

        private static bool Range(float n, float min, float max) => n >= min && n <= max;
        private static bool Unit(float value) => Range(value, 0, 1);
        private static bool Color(int color) => color is >= 0 and <= 13;
        private static bool Layer(int layer) => layer is >= -32 and <= 32;
        private static bool Id(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 96 &&
            id.All(c => !char.IsControl(c) && c != '<' && c != '>');
        private static bool Optional(string id) => string.IsNullOrEmpty(id) || Id(id);

        internal static bool ValidKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 32) return false;
            var parts = key.Split('_');
            bool Number(int index, int min, int max) =>
                int.TryParse(parts[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) &&
                n >= min && n <= max && n.ToString(CultureInfo.InvariantCulture) == parts[index];
            return parts.Length == 4 && parts[0] is "N" or "C" or "H" or "E" &&
                Number(1, -200000, 200000) && Number(2, -200000, 200000) && Number(3, 0, 1024);
        }

        private static bool Valid(LineStyle s) => s.Kind is >= 0 and <= 21 && Color(s.Color) &&
            Color(s.SecondaryColor) && Layer(s.Layer) && Range(s.Width, 0, 32) &&
            Range(s.DashLength, .05f, 64) && Range(s.GapLength, 0, 64) && Range(s.DoubleGap, 0, 16) &&
            Range(s.Phase, -256, 256) && Range(s.CrosswalkLength, 0, 64) && Range(s.EndLaneWidth, 0, 32) &&
            Range(s.LateralOffset, -64, 64) && Range(s.SharkBase, .05f, 32) && Range(s.SharkHeight, 0, 32) &&
            Range(s.SharkGap, 0, 32) && Range(s.CurbHeight, 0, 4) && Range(s.ArrowWidth, 0, 32);

        // MarkingFormat also rejects every non-finite float and all control
        // characters before a document can reach the renderer.
        internal bool Valid(string key)
        {
            var d = Layout;
            if (!ValidKey(key) || key != Key || Geometry.Length != 32 || Targets.Count is < 1 or > 128 ||
                NodeCount < 0 || NodeCount > Targets.Count || Targets.Contains(0UL) ||
                Targets.Distinct().Count() != Targets.Count || d.Empty || d.CustomName.Length > 96 ||
                d.CustomAnchors.Count > 192 || d.AnchorOffsets.Count > 192 || d.Curves.Count > 128 ||
                d.Fillers.Count > 32 || d.Symbols.Count > 96) return false;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool Unique(string id) => Id(id) && ids.Add(id);
            foreach (var a in d.CustomAnchors)
                if (!Unique(a.Id) || a.Kind is not (3 or 4) || !Unit(a.HostT) || !Optional(a.HostCurveId) ||
                    !Optional(a.ParentAnchorId) || a.DoubleLineSide is < -1 or > 1 ||
                    Math.Abs(a.DirX) > 2 || Math.Abs(a.DirZ) > 2) return false;
            string prior = null;
            foreach (var o in d.AnchorOffsets)
            {
                if (!Id(o.Id) || string.CompareOrdinal(prior, o.Id) >= 0 || Math.Abs(o.Dx) > 64 || Math.Abs(o.Dz) > 64)
                    return false;
                prior = o.Id;
            }
            int rules = 0;
            foreach (var c in d.Curves)
            {
                if (!Unique(c.Id) || !Optional(c.StrokeGroupId) || c.Rules.Count > 16 ||
                    c.FixedPts.Length != (c.UseFixedGeometry ? 12 : 0) || !Optional(c.StartAnchorId) ||
                    !Optional(c.EndAnchorId) || !Range(c.StartHandleScale, 0, 16) || !Range(c.EndHandleScale, 0, 16) ||
                    Math.Abs(c.StartOffX) > 128 || Math.Abs(c.StartOffZ) > 128 ||
                    Math.Abs(c.EndOffX) > 128 || Math.Abs(c.EndOffZ) > 128) return false;
                foreach (var r in c.Rules)
                    if (++rules > 256 || !Unique(r.Id) || !Optional(r.FromCurveId) || !Optional(r.ToCurveId) ||
                        r.FromHitIndex is < -1 or > 256 || r.ToHitIndex is < -1 or > 256 ||
                        !Unit(r.FromT) || !Unit(r.ToT) || !Valid(r.Style)) return false;
            }
            foreach (var f in d.Fillers)
                if (!Unique(f.Id) || f.Kind is < 0 or > 3 || !Color(f.Color) || !Color(f.BorderColor) ||
                    !Layer(f.Layer) || !Range(f.BorderWidth, 0, 16) || !Range(f.StripeWidth, .05f, 32) ||
                    !Range(f.StripeSpacing, .1f, 64) || Math.Abs(f.AngleDeg) > 3600 || Math.Abs(f.Phase) > 256 ||
                    Math.Abs(f.Inset) > 64 || Math.Abs(f.HeightOffset) > 8 || f.ExtraSeedsXZ.Count > 64 ||
                    (f.ExtraSeedsXZ.Count & 1) != 0 || (f.FallbackXY.Count & 1) != 0 ||
                    f.FallbackXY.Count is > 256 or (> 0 and < 6) || f.BoundaryArcs.Count > 128 ||
                    f.BoundaryArcs.Any(a => !Id(a.CurveId) || !Unit(a.T0) || !Unit(a.T1))) return false;
            return d.Symbols.All(s => Unique(s.Id) && s.Kind is >= 0 and <= 19 && Color(s.Color) && Layer(s.Layer) &&
                (s.Text?.Length ?? 0) <= 64 && Optional(s.HostCurveId) && Unit(s.HostT) && Math.Abs(s.LateralOffset) <= 64 &&
                Math.Abs(s.YawRad) <= 64 && Range(s.Width, .01f, 64) && Range(s.Length, .01f, 64));
        }

        // Only anchors and boundary curves regenerated from this road may
        // act as external references. A packet cannot select a nearby road.
        internal bool Fits(float x, float y, float z, float radius, HashSet<string> nativeAnchors,
            HashSet<string> boundaries)
        {
            if (!Range(radius, 0, 2048)) return false;
            float range = radius + 64;
            bool Near(float px, float pz) => Math.Abs(px - x) <= range && Math.Abs(pz - z) <= range;
            bool Point(float px, float py, float pz) => Near(px, pz) && Math.Abs(py - y) <= range;
            bool Pairs(List<float> pairs)
            {
                for (int i = 0; i < pairs.Count; i += 2)
                    if (!Near(pairs[i], pairs[i + 1])) return false;
                return true;
            }
            var anchors = new HashSet<string>(nativeAnchors, StringComparer.Ordinal);
            var curves = new HashSet<string>(boundaries, StringComparer.Ordinal);
            foreach (var c in Layout.Curves) curves.Add(c.Id);
            bool CurveRef(string id) => string.IsNullOrEmpty(id) || curves.Contains(id);
            foreach (var a in Layout.CustomAnchors)
                if (!anchors.Add(a.Id) || !Point(a.X, a.Y, a.Z) || !CurveRef(a.HostCurveId) ||
                    a.Kind == 4 && string.IsNullOrEmpty(a.HostCurveId)) return false;
            if (Layout.AnchorOffsets.Any(o => !nativeAnchors.Contains(o.Id)) ||
                Layout.CustomAnchors.Any(a => !string.IsNullOrEmpty(a.ParentAnchorId) &&
                    (!anchors.Contains(a.ParentAnchorId) || a.Id == a.ParentAnchorId))) return false;
            foreach (var c in Layout.Curves)
            {
                if (!c.UseFixedGeometry && !boundaries.Contains(c.Id) &&
                    (!anchors.Contains(c.StartAnchorId) || !anchors.Contains(c.EndAnchorId) ||
                     c.StartAnchorId == c.EndAnchorId)) return false;
                if (c.Rules.Any(r => !CurveRef(r.FromCurveId) || !CurveRef(r.ToCurveId))) return false;
                for (int i = 0; i < c.FixedPts.Length; i += 3)
                    if (!Point(c.FixedPts[i], c.FixedPts[i + 1], c.FixedPts[i + 2])) return false;
            }
            // A curve point can depend on another curve, but it may not
            // depend on itself through either endpoint or its parent.
            var dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var a in Layout.CustomAnchors) dependencies.Add(a.Id, new[] { a.HostCurveId, a.ParentAnchorId });
            foreach (var c in Layout.Curves)
                if (!boundaries.Contains(c.Id) && !c.UseFixedGeometry)
                    dependencies.Add(c.Id, new[] { c.StartAnchorId, c.EndAnchorId });
            var stack = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            bool Acyclic(string id)
            {
                if (string.IsNullOrEmpty(id) || visited.Contains(id) || !dependencies.TryGetValue(id, out var links)) return true;
                if (stack.Count >= 32 || !stack.Add(id) || !links.All(Acyclic)) return false;
                stack.Remove(id);
                visited.Add(id);
                return true;
            }
            return dependencies.Keys.All(Acyclic) &&
                Layout.Fillers.All(f => Near(f.SeedX, f.SeedZ) && Pairs(f.ExtraSeedsXZ) &&
                    Pairs(f.FallbackXY) && f.BoundaryArcs.All(a => curves.Contains(a.CurveId))) &&
                Layout.Symbols.All(s => Point(s.X, s.Y, s.Z) && CurveRef(s.HostCurveId));
        }
    }
}
