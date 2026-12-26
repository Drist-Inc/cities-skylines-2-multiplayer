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

        internal static bool Matches(RoadWitness expected, RoadWitness actual)
        {
            if (expected?.Context?.Length != 32 || actual?.Context?.Length != 32 ||
                expected.Points == null || actual.Points == null || expected.Points.Length == 0 ||
                expected.Points.Length > MaxValues || expected.Points.Length % 3 != 0 ||
                expected.Points.Length != actual.Points.Length) return false;
            for (int i = 0; i < 32; i++)
                if (expected.Context[i] != actual.Context[i]) return false;
            for (int i = 0; i < expected.Points.Length; i += 3)
            {
                double squared = 0;
                for (int j = i; j < i + 3; j++)
                {
                    float a = expected.Points[j], b = actual.Points[j];
                    if (!(Math.Abs(a) < 100000 && Math.Abs(b) < 100000)) return false;
                    double d = (double)a - b;
                    squared += d * d;
                }
                if (squared > 0.02 * 0.02) return false;
            }
            return true;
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

            internal RoadWitness Finish(ulong root, string context)
            {
                if (_failed || !Contains(root) || string.IsNullOrEmpty(context)) return null;
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(root);
                writer.Write(context);
                var points = new float[_length];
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

    public partial class NetworkEntityRegistrySystem
    {
        internal RoadWitness CaptureRoadWitness(Entity target)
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
            string context = ToolEntityIdentity.Describe(EntityManager, target, _prefabTable, Anchor);
            return valid ? proof.Finish(root, context) : null;
        }
    }
}
