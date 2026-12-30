using System;
using System.Collections.Generic;
using System.Globalization;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // Keep only coordinates. History can outlive the entities, including demolished ones.
    internal readonly struct HistoryStroke
    {
        internal readonly float3 A, B, C, D;
        internal readonly bool Curved;
        internal HistoryStroke(float3 a, float3 d, bool curved = false, float3 b = default, float3 c = default)
        {
            A = a; B = b; C = c; D = d; Curved = curved;
        }
    }

    internal sealed class HistoryPulse
    {
        internal const double Seconds = 5;
        internal ConstructionEvent Row { get; private set; }
        private double _started, _until;

        internal void Show(ConstructionEvent row, double now)
        {
            if (row == null || !row.HasPosition) return;
            if (row != Row || now >= _until) _started = now;
            Row = row;
            _until = now + Seconds;
        }

        internal void Clear() => Row = null;

        internal bool Sample(double now, out float opacity, out float wave)
        {
            opacity = wave = 0;
            if (Row == null || now < _started || now >= _until)
            {
                Clear();
                return false;
            }
            double age = now - _started;
            wave = (float)(0.5 - 0.5 * Math.Cos(age * 2 * Math.PI / 1.25));
            double t = Math.Min(1, Math.Min(age / 0.25, (_until - now) / 0.7));
            opacity = (float)(t * t * (3 - 2 * t)) * (0.65f + 0.35f * wave);
            return true;
        }
    }

    internal sealed class ConstructionEvent
    {
        public int Author { get; internal set; }
        public uint ActionSeq { get; internal set; }
        public long Revision { get; internal set; }
        public string ToolName { get; internal set; }
        public string Result { get; internal set; }
        public string Reason { get; internal set; }
        public bool HasPosition { get; private set; }
        public float X { get; private set; }
        public float Y { get; private set; }
        public float Z { get; private set; }
        internal const int MaxStrokes = 16;
        internal readonly List<HistoryStroke> Strokes = new();
        internal bool Demolition { get; private set; }
        internal string LotType { get; private set; }
        internal string LotName { get; private set; }
        internal float LotYaw { get; private set; }

        private static bool Valid(float3 p) => PlayerMarkerCommand.IsPositionValid(p.x, p.y, p.z);
        private void At(float3 p)
        {
            if (HasPosition || !Valid(p)) return;
            (X, Y, Z) = (p.x, p.y, p.z);
            HasPosition = true;
        }

        private void Line(float3 a, float3 d)
        {
            if (!Valid(a) || !Valid(d)) return;
            At((a + d) * .5f);
            if (Strokes.Count < MaxStrokes && math.distancesq(a.xz, d.xz) > .01f)
                Strokes.Add(new HistoryStroke(a, d));
        }

        private void RememberLot(string type, string name, float2 forward)
        {
            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(name) || type.Length > 128 ||
                name.Length > 512 || !math.all(math.isfinite(forward)) || math.lengthsq(forward) < .0001f) return;
            LotType = type;
            LotName = name;
            LotYaw = math.atan2(forward.x, forward.y);
        }

        private void FromOriginal(ToolActionCommand cmd, ulong id)
        {
            // cm1|x|y|z|kind|shape|type:name. Coordinates are cm, edge deltas are m.
            if (id == 0) return;
            string key = cmd.References?.Find(r => r?.NetId == id)?.CanonicalKey;
            if (key == null || key.Length > 2048 || !key.StartsWith("cm1|", StringComparison.Ordinal)) return;
            var parts = key.Split('|');
            static bool Number(string s, out int value) =>
                int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            if (parts.Length < 5 || !Number(parts[1], out int x) || !Number(parts[2], out int y) ||
                !Number(parts[3], out int z)) return;
            var p = new float3(x, y, z) / 100f;
            At(p);
            if (!Valid(p) || parts.Length < 6 || parts[5].Length < 2) return;
            var shape = parts[5].Substring(1).Split(',');
            if (shape.Length != 2 || !Number(shape[0], out int dx) || !Number(shape[1], out int dz)) return;
            if (parts[5][0] == 'e')
            {
                var half = new float3(dx, 0, dz) * .5f;
                Line(p - half, p + half);
            }
            else if (parts[5][0] == 't' && parts.Length > 6 && LotName == null &&
                     math.distancesq(p, new float3(X, Y, Z)) < 1f)
            {
                int sep = parts[6].IndexOf(':');
                if (sep > 0) RememberLot(parts[6].Substring(0, sep), parts[6].Substring(sep + 1), new float2(dx, dz));
            }
        }

        internal void Locate(ToolActionCommand cmd)
        {
            if (cmd.Definitions == null) return;
            const uint delete = (uint)Game.Tools.CreationFlags.Delete;
            int limit = Math.Min(cmd.Definitions.Count, 64);
            Demolition = cmd.ToolName == "Bulldoze Tool" || cmd.ToolName == "BulldozeTool" ||
                         (limit > 0 && cmd.Definitions.Count == limit &&
                          cmd.Definitions.TrueForAll(d => d != null && (d.Flags & delete) != 0));
            for (int i = 0; i < limit && Strokes.Count < MaxStrokes; i++)
            {
                var def = cmd.Definitions[i];
                if (def == null || (Demolition && (def.Flags & delete) == 0)) continue;
                if (def.NetCourse is { } n)
                {
                    var a = new float3(n.Ax, n.Ay, n.Az);
                    var b = new float3(n.Bx, n.By, n.Bz);
                    var c = new float3(n.Cx, n.Cy, n.Cz);
                    var d = new float3(n.Dx, n.Dy, n.Dz);
                    if (!Valid(a) || !Valid(b) || !Valid(c) || !Valid(d)) continue;
                    if (math.distancesq(a.xz, d.xz) < .01f) { At(a); continue; }
                    At((a + 3f * (b + c) + d) * .125f);
                    Strokes.Add(new HistoryStroke(a, d, true, b, c));
                }
                else if (def.ObjectDef is { } o && !HasPosition)
                {
                    At(new float3(o.PosX, o.PosY, o.PosZ));
                    if (!HasPosition) continue;
                    if (def.Prefab?.IsValid == true)
                    {
                        var rotation = new quaternion(o.RotX, o.RotY, o.RotZ, o.RotW);
                        RememberLot(def.Prefab.TypeName, def.Prefab.Name, math.forward(math.normalizesafe(rotation)).xz);
                    }
                    else FromOriginal(cmd, def.OriginalNetId);
                }
                else if (def.BrushDef is { } brush)
                    At(new float3(brush.TargetX, brush.TargetY, brush.TargetZ));
                else if (def.Zoning is { } z)
                {
                    var a = new float3(z.Ax, z.Ay, z.Az);
                    var b = new float3(z.Bx, z.By, z.Bz);
                    var c = new float3(z.Cx, z.Cy, z.Cz);
                    var d = new float3(z.Dx, z.Dy, z.Dz);
                    if (!Valid(a) || !Valid(b) || !Valid(c) || !Valid(d)) continue;
                    At((a + b + c + d) * .25f);
                    Line(a, b); Line(b, c); Line(c, d); Line(d, a);
                }
                else if (def.AreaNodes is { Count: > 0 } area)
                {
                    for (int j = 0; j < Math.Min(area.Count, MaxStrokes); j++)
                    {
                        var a = area[j];
                        var b = area[(j + 1) % area.Count];
                        if (a != null && b != null) Line(new float3(a.X, a.Y, a.Z), new float3(b.X, b.Y, b.Z));
                    }
                }
                else if (def.RouteWaypoints is { Count: > 0 } route)
                {
                    for (int j = 0; j < Math.Min(route.Count, MaxStrokes + 1); j++)
                    {
                        if (route[j] is not { } p) continue;
                        var point = new float3(p.X, p.Y, p.Z);
                        At(point);
                        if (j > 0 && route[j - 1] is { } prev) Line(new float3(prev.X, prev.Y, prev.Z), point);
                    }
                }
                else if (!HasPosition || Demolition && def.ObjectDef == null) FromOriginal(cmd, def.OriginalNetId);
            }
        }
    }

    internal sealed class ConstructionHistory
    {
        internal const int Capacity = 100;
        private readonly List<ConstructionEvent> _entries = new(Capacity);
        public IReadOnlyList<ConstructionEvent> Entries => _entries;
        public int Version { get; private set; }

        public void Clear()
        {
            _entries.Clear();
            Version++;
        }

        public void OnResync()
        {
            foreach (var row in _entries)
                if (row.Result == "pending") Update(row, row.Revision, "expired", "No host confirmation");
        }

        public void Record(ToolActionCommand cmd, string result, string reason = null)
        {
            var row = Find(cmd.SenderId, cmd.ActionSeq);
            if (row == null)
            {
                if (_entries.Count >= Capacity) _entries.RemoveAt(0);
                row = new ConstructionEvent
                {
                    Author = cmd.SenderId, ActionSeq = cmd.ActionSeq, ToolName = cmd.ToolName
                };
                row.Locate(cmd);
                _entries.Add(row);
            }
            Update(row, cmd.Revision, result, reason);
        }

        public void Finish(int author, uint seq, long revision, string result, string reason = null)
        {
            var row = Find(author, seq);
            if (row != null) Update(row, revision, result, reason);
        }

        public void Expire(int author, uint seq) => Finish(author, seq, 0, "expired", "No host confirmation");

        internal void ConfirmOutcome(long revision)
        {
            foreach (var row in _entries)
                if (row.Revision == revision && row.Result == "failed" && row.Reason == ConstructionReceiver.OutcomeMismatch)
                    Update(row, revision, "applied", null);
        }

        public void Recovered(long revision, bool through = true)
        {
            foreach (var row in _entries)
            {
                if (row.Result != "failed" || row.Reason != ConstructionReceiver.IncompleteBindings) continue;
                if (row.Revision == revision || (through && row.Revision < revision))
                    Update(row, row.Revision, "applied", "Bindings recovered");
            }
        }

        private ConstructionEvent Find(int author, uint seq) =>
            _entries.FindLast(item => item.Author == author && item.ActionSeq == seq);

        private void Update(ConstructionEvent row, long revision, string result, string reason)
        {
            row.Revision = revision;
            row.Result = result;
            row.Reason = reason;
            Version++;
        }
    }
}
