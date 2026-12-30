using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    // One digest for all exact dependencies. Only XYZ triples can vary, and
    // only within 2 cm of their counterpart in the same deterministic order.
    public sealed class RoadWitness
    {
        internal const int MaxValues = 96; // 480 bytes of MessagePack floats
        public byte[] Context { get; set; }
        public float[] Points { get; set; }

        internal static RoadWitness Capture(NetworkEntityRegistrySystem registry, Entity target) =>
            registry?.CaptureRoadWitness(target);

        internal enum Difference { None, Invalid, Context, Position }

        internal static bool IsValid(RoadWitness proof) =>
            proof?.Context?.Length == 32 && proof.Points?.Length is > 0 and <= MaxValues &&
            proof.Points.Length % 3 == 0 && Array.TrueForAll(proof.Points, value => Math.Abs(value) < 100000);

        internal static bool Matches(RoadWitness expected, RoadWitness actual) =>
            Compare(expected, actual) == Difference.None;

        internal static Difference Compare(RoadWitness expected, RoadWitness actual)
        {
            if (expected?.Context?.Length != 32 || actual?.Context?.Length != 32 ||
                expected.Points == null || actual.Points == null || expected.Points.Length == 0 ||
                expected.Points.Length > MaxValues || expected.Points.Length % 3 != 0 ||
                expected.Points.Length != actual.Points.Length) return Difference.Invalid;
            for (int i = 0; i < 32; i++)
                if (expected.Context[i] != actual.Context[i]) return Difference.Context;
            var result = Difference.None;
            for (int i = 0; i < expected.Points.Length; i += 3)
            {
                double squared = 0;
                for (int j = i; j < i + 3; j++)
                {
                    float a = expected.Points[j], b = actual.Points[j];
                    if (!(Math.Abs(a) < 100000 && Math.Abs(b) < 100000)) return Difference.Invalid;
                    double d = (double)a - b;
                    squared += d * d;
                }
                // A committed movement may overwrite a different prior pose.
                // Check the remaining coordinates for invalid input even then.
                if (squared > 0.02 * 0.02) result = Difference.Position;
            }
            return result;
        }

        internal sealed class Builder
        {
            private readonly SortedDictionary<ulong, (string prefab, ulong start, ulong end, float[] xyz)> _parts = new();
            private int _length;
            private bool _failed;
            internal bool Contains(ulong id) => _parts.ContainsKey(id);

            internal bool Add(ulong id, string prefab, ulong start, ulong end, float[] xyz)
            {
                bool node = start == 0 && end == 0;
                if (_failed || id == 0 || Contains(id) || string.IsNullOrEmpty(prefab) ||
                    !node && (start == 0 || end == 0 || start == end || start == id || end == id) ||
                    xyz?.Length != (node ? 3 : 12) || _length + xyz.Length > MaxValues)
                {
                    _failed = true;
                    return false;
                }
                foreach (float coordinate in xyz)
                    if (!(Math.Abs(coordinate) < 100000))
                    {
                        _failed = true;
                        return false;
                    }
                _parts.Add(id, (prefab, start, end, xyz));
                _length += xyz.Length;
                return true;
            }

            internal RoadWitness Finish(ulong root, string context, float[] elevation = null)
            {
                if (_failed || !Contains(root) || string.IsNullOrEmpty(context)) return null;
                if (elevation != null && (elevation.Length != 3 || _length + 3 > MaxValues ||
                    !Array.TrueForAll(elevation, value => Math.Abs(value) < 100000))) return null;
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(root);
                writer.Write(context);
                var points = new float[_length + (elevation?.Length ?? 0)];
                if (elevation != null) elevation.CopyTo(points, _length);
                int offset = 0;
                foreach (var pair in _parts)
                {
                    var part = pair.Value;
                    if (part.start != 0 && (!_parts.TryGetValue(part.start, out var a) || a.start != 0 ||
                        !_parts.TryGetValue(part.end, out var b) || b.start != 0)) return null;
                    writer.Write(pair.Key);
                    writer.Write(part.prefab);
                    writer.Write(part.start);
                    writer.Write(part.end);
                    Array.Copy(part.xyz, 0, points, offset, part.xyz.Length);
                    offset += part.xyz.Length;
                }
                writer.Flush();
                buffer.Position = 0;
                using var hash = SHA256.Create();
                return new RoadWitness { Context = hash.ComputeHash(buffer), Points = points };
            }
        }
    }

    // A movement writes the absolute pose of an existing node or curve. It
    // cannot add or remove a branch, change its direction or detach a subnet.
    internal sealed class MovementTopology
    {
        private readonly SortedSet<string> _links = new(StringComparer.Ordinal);

        internal bool Add(string role, ulong id, string prefab, ulong start = 0, ulong end = 0)
        {
            if (id == 0 || string.IsNullOrEmpty(prefab) || _links.Count >= SectorPrecision.MaxLinks ||
                (start == 0) != (end == 0) || start != 0 && (start == end || start == id || end == id))
                return false;
            return _links.Add(FormattableString.Invariant($"{role}/{id}/{start}/{end}/{prefab.Length}:{prefab}"));
        }

        internal string Describe() => "movement/1/" + string.Join("/", _links);
    }

    public partial class NetworkEntityRegistrySystem
    {
        internal RoadWitness CaptureRoadWitness(Entity target, bool movement = false, bool layout = false)
        {
            var proof = new RoadWitness.Builder();
            bool valid = true;
            bool Bound(Entity e, out ulong id) =>
                TryGetNetId(e, out id) && id != 0 && TryGetEntity(id, out var back) && back == e &&
                !EntityManager.HasComponent<Deleted>(e) && !EntityManager.HasComponent<Temp>(e);

            string Prefab(Entity e)
            {
                if (!EntityManager.HasComponent<PrefabRef>(e)) return null;
                var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                return _prefabTable.TryGetPrefabKey(prefab, out var key) && key.IsValid ? key.ToString() : null;
            }

            bool AddNode(Entity e, out ulong id)
            {
                if (!Bound(e, out id) || !EntityManager.HasComponent<Node>(e)) return false;
                if (proof.Contains(id)) return true;
                float3 p = EntityManager.GetComponentData<Node>(e).m_Position;
                return proof.Add(id, Prefab(e), 0, 0, new[] { p.x, p.y, p.z });
            }

            bool AddNetwork(Entity e, ulong id)
            {
                if (proof.Contains(id)) return true;
                if (!EntityManager.HasComponent<Edge>(e)) return AddNode(e, out _);
                if (!EntityManager.HasComponent<Curve>(e) || EntityManager.HasComponent<Node>(e)) return false;
                var edge = EntityManager.GetComponentData<Edge>(e);
                if (!AddNode(edge.m_Start, out ulong start) || !AddNode(edge.m_End, out ulong end)) return false;
                var c = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                return proof.Add(id, Prefab(e), start, end, new[] { c.a.x, c.a.y, c.a.z, c.b.x, c.b.y, c.b.z,
                    c.c.x, c.c.y, c.c.z, c.d.x, c.d.y, c.d.z });
            }

            // Intermediate connections are neither m_Start nor m_End. Include
            // their identities, attachment parameters and node coordinates too.
            string MiddleNodes(Entity edge)
            {
                if (!EntityManager.HasBuffer<ConnectedNode>(edge)) return string.Empty;
                var nodes = EntityManager.GetBuffer<ConnectedNode>(edge, true);
                if (nodes.Length == 0) return string.Empty;
                if (nodes.Length > RoadWitness.MaxValues / 3) { valid = false; return null; }
                var links = new string[nodes.Length];
                for (int i = 0; i < nodes.Length; i++)
                {
                    var link = nodes[i];
                    if (!AddNode(link.m_Node, out ulong id) || !math.isfinite(link.m_CurvePosition))
                    {
                        valid = false;
                        return null;
                    }
                    links[i] = FormattableString.Invariant($"/{id:x16}@{link.m_CurvePosition:R}");
                }
                Array.Sort(links, StringComparer.Ordinal);
                return string.Concat(links);
            }

            // Describe visits every owner, attachment, sub-object, sub-net and
            // adjacent edge. Keep their roles and slot identities in the digest.
            string Anchor(Entity e)
            {
                if (!valid || !Bound(e, out ulong id)) { valid = false; return null; }
                string token = id.ToString("x16", CultureInfo.InvariantCulture);
                if (EntityManager.HasComponent<Edge>(e) || EntityManager.HasComponent<Node>(e))
                {
                    valid = AddNetwork(e, id);
                    if (valid && EntityManager.HasComponent<Edge>(e)) token += MiddleNodes(e);
                }
                else
                {
                    // Non-network dependencies keep their exact canonical key too.
                    if (string.IsNullOrEmpty(Prefab(e))) valid = false;
                    else token += "/" + GetCanonicalKey(e);
                }
                return token;
            }

            if (!Bound(target, out ulong root) || !AddNetwork(target, root)) return null;
            if (layout)
            {
                // A painted layout follows the directed road geometry. Saving
                // or rebuilding roadside props must not change its identity.
                string shape = "layout/2";
                if (EntityManager.HasComponent<Edge>(target)) shape += MiddleNodes(target);
                if (EntityManager.HasBuffer<ConnectedEdge>(target))
                {
                    var edges = EntityManager.GetBuffer<ConnectedEdge>(target, true);
                    if (edges.Length > RoadWitness.MaxValues / 12) return null;
                    var arms = new SortedSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < edges.Length; i++)
                    {
                        var arm = edges[i].m_Edge;
                        if (!EntityManager.HasComponent<Edge>(arm) || !arms.Add(Anchor(arm))) return null;
                    }
                    shape += "|" + string.Join("|", arms);
                }
                return valid ? proof.Finish(root, shape) : null;
            }
            if (movement)
            {
                // The root and its directed endpoints already have full proofs.
                // Preview rollback rebuilds roadside props and adjacent curves.
                // Only the identities and connectivity of those branches matter.
                var topology = new MovementTopology();
                bool Link(string role, Entity e)
                {
                    if (!Bound(e, out ulong id)) return false;
                    ulong start = 0, end = 0;
                    if (EntityManager.HasComponent<Edge>(e))
                    {
                        var edge = EntityManager.GetComponentData<Edge>(e);
                        if (!Bound(edge.m_Start, out start) || !Bound(edge.m_End, out end) ||
                            !EntityManager.HasComponent<Node>(edge.m_Start) ||
                            !EntityManager.HasComponent<Node>(edge.m_End)) return false;
                    }
                    return topology.Add(role, id, Prefab(e), start, end);
                }

                if (EntityManager.HasComponent<Owner>(target) &&
                    !Link("owner", EntityManager.GetComponentData<Owner>(target).m_Owner)) return null;
                if (EntityManager.HasComponent<Game.Objects.Attached>(target) &&
                    !Link("parent", EntityManager.GetComponentData<Game.Objects.Attached>(target).m_Parent)) return null;
                if (EntityManager.HasBuffer<ConnectedEdge>(target))
                {
                    var edges = EntityManager.GetBuffer<ConnectedEdge>(target, true);
                    for (int i = 0; i < edges.Length; i++)
                        if (!EntityManager.HasComponent<Edge>(edges[i].m_Edge) ||
                            !Link("branch", edges[i].m_Edge)) return null;
                }
                if (EntityManager.HasBuffer<ConnectedNode>(target))
                {
                    var nodes = EntityManager.GetBuffer<ConnectedNode>(target, true);
                    for (int i = 0; i < nodes.Length; i++)
                        if (!EntityManager.HasComponent<Node>(nodes[i].m_Node) ||
                            !Link("middle", nodes[i].m_Node)) return null;
                }
                if (EntityManager.HasBuffer<SubNet>(target))
                {
                    var nets = EntityManager.GetBuffer<SubNet>(target, true);
                    for (int i = 0; i < nets.Length; i++)
                        if (!Link("subnet", nets[i].m_SubNet)) return null;
                }
                // Height is overwritten together with the pose. Use the same
                // comparison as XYZ, keeping component presence as a third value.
                var elevation = new float[3];
                if (EntityManager.HasComponent<Elevation>(target))
                {
                    var height = EntityManager.GetComponentData<Elevation>(target).m_Elevation;
                    elevation[0] = height.x;
                    elevation[1] = height.y;
                    elevation[2] = 1;
                }
                return proof.Finish(root, topology.Describe(), elevation);
            }
            string context = ToolEntityIdentity.Describe(EntityManager, target, _prefabTable, Anchor);
            return valid ? proof.Finish(root, context) : null;
        }
    }
}
