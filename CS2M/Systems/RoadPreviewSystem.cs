using System.Collections.Generic;
using Colossal.Mathematics;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Color = UnityEngine.Color;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CS2M.Systems
{
    /// <summary>Reads road and utility previews without changing the tool pipeline.</summary>
    public partial class RoadPreviewSystem : GameSystemBase
    {
        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        private readonly RoadPreviewStream _local = new();
        private readonly Dictionary<int, (float[] curves, double expiresAt, PreviewFootprint shape, bool utility)> _remote = new();
        private PlayerCursorSystem _cursors;
        private readonly List<int> _expired = new();
        private ToolSystem _tools;
        private PrefabSystem _prefabs;
        private OverlayRenderSystem _overlay;
        private EntityQuery _edges;
        private EntityQuery _courses;

        protected override void OnCreate()
        {
            base.OnCreate();
            _tools = World.GetOrCreateSystemManaged<ToolSystem>();
            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _cursors = World.GetOrCreateSystemManaged<PlayerCursorSystem>();
            _overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            _edges = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Edge>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Net.Curve>(),
                ComponentType.Exclude<Game.Common.Owner>(), ComponentType.Exclude<Deleted>());
            _courses = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.ReadOnly<NetCourse>(), ComponentType.Exclude<Deleted>());
            NetworkInterface.Instance.PlayerDisconnectedEvent += OnPlayerDisconnected;
        }

        protected override void OnDestroy()
        {
            NetworkInterface.Instance.PlayerDisconnectedEvent -= OnPlayerDisconnected;
            base.OnDestroy();
        }

        private void OnPlayerDisconnected(Player player) => _remote.Remove(player.PlayerId);

        public void UpdateRemotePreview(PlayerRoadPreviewCommand cmd)
        {
            if (cmd == null || cmd.SenderId < 0 || cmd.SenderId == Command.LocalPlayerId) return;
            float[] curves = cmd.Curves;
            if (curves == null) return;
            if (curves.Length == 0)
                _remote.Remove(cmd.SenderId);
            else
            {
                double now = Now;
                var shape = _remote.TryGetValue(cmd.SenderId, out var previous) ? previous.shape : new PreviewFootprint();
                shape.SetRoads(curves, now, utility: cmd.Utility);
                _remote[cmd.SenderId] = (curves, now + RoadPreviewStream.ExpirySeconds, shape, cmd.Utility);
            }
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive || NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                NetworkInterface.Instance.PlayerListJoined.Count < 2)
            {
                _remote.Clear();
                _local.Reset();
                return;
            }

            double now = Now;
            // Replaying a committed remote construction briefly occupies the same Temp entities.
            if (ToolSyncState.RemotePreview == null && ToolSyncState.PendingRemoteAction == null &&
                !ToolSyncState.RemoteFrame && _local.TrySample(now))
            {
                int count = Capture(out bool utility);
                var update = _local.GetUpdate(count, now, utility);
                if (update != null)
                {
                    _cursors.LocalRoad.SetRoads(_local.Coordinates, now, count, utility);
                    CommandInternal.Instance.SendToAll(update);
                }
            }
            if (_remote.Count != 0) DrawPreviews(now);
        }

        private int Capture(out bool utility)
        {
            utility = false;
            if (_tools.activeTool is not NetToolSystem tool || _tools.applyMode == ApplyMode.Apply) return 0;
            NetPrefab prefab = tool.prefab;
            if (prefab is not (RoadPrefab or PipelinePrefab or PowerLinePrefab) ||
                !_prefabs.TryGetEntity(prefab, out Entity selected)) return 0;

            // Water, sewer and electricity connections also exist on ordinary roads.
            // Match the root chosen by the tool, including its buried cable variant.
            utility = EntityManager.HasComponent<PipelineData>(selected) || EntityManager.HasComponent<PowerLineData>(selected);
            if (!utility && !EntityManager.HasComponent<RoadData>(selected)) return 0;
            Entity underground = EntityManager.HasComponent<PlaceableNetData>(selected)
                ? EntityManager.GetComponentData<PlaceableNetData>(selected).m_UndergroundPrefab
                : Entity.Null;

            bool Matches(Entity candidate) => candidate == selected ||
                (underground != Entity.Null && candidate == underground);

            int count = 0;
            if (!_edges.IsEmptyIgnoreFilter)
            {
                using var edges = _edges.ToEntityArray(Allocator.Temp);
                foreach (Entity e in edges)
                {
                    if (!Matches(EntityManager.GetComponentData<PrefabRef>(e).m_Prefab)) continue;
                    Temp temp = EntityManager.GetComponentData<Temp>(e);
                    if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Hidden | TempFlags.Cancel |
                        TempFlags.Duplicate | TempFlags.SubDetail)) != 0)
                        continue;
                    // Snapping to an intersection also regenerates neighbouring roads.
                    if (temp.m_Original != Entity.Null &&
                        (temp.m_Flags & (TempFlags.Create | TempFlags.Replace | TempFlags.Upgrade)) == 0)
                        continue;
                    if (AddCurve(EntityManager.GetComponentData<Game.Net.Curve>(e).m_Bezier, count)) count++;
                    if (count == PlayerRoadPreviewCommand.MaxSegments) break;
                }
            }

            // A new tool course may already be available before its temporary edges exist.
            if (count != 0 || _courses.IsEmptyIgnoreFilter) return count;
            using var courses = _courses.ToEntityArray(Allocator.Temp);
            foreach (Entity e in courses)
            {
                CreationDefinition def = EntityManager.GetComponentData<CreationDefinition>(e);
                if (def.m_Owner != Entity.Null || !Matches(def.m_Prefab) ||
                    (def.m_Flags & (CreationFlags.Permanent | CreationFlags.Delete | CreationFlags.Hidden |
                        CreationFlags.Duplicate)) != 0 ||
                    (def.m_Original != Entity.Null && (def.m_Flags & (CreationFlags.Replace | CreationFlags.Upgrade)) == 0))
                    continue;
                if (AddCurve(EntityManager.GetComponentData<NetCourse>(e).m_Curve, count)) count++;
                if (count == PlayerRoadPreviewCommand.MaxSegments) break;
            }
            return count;
        }

        private bool AddCurve(Bezier4x3 curve, int index)
        {
            if (!math.all(math.isfinite(curve.a)) || !math.all(math.isfinite(curve.b)) ||
                !math.all(math.isfinite(curve.c)) || !math.all(math.isfinite(curve.d)) ||
                math.distancesq(curve.a.xz, curve.d.xz) < 0.01f) return false;

            int offset = index * RoadPreviewStream.Stride;
            WritePoint(offset, curve.a);
            WritePoint(offset + 3, curve.b);
            WritePoint(offset + 6, curve.c);
            WritePoint(offset + 9, curve.d);
            return true;
        }

        private void WritePoint(int offset, float3 point)
        {
            _local.Coordinates[offset] = point.x;
            _local.Coordinates[offset + 1] = point.y;
            _local.Coordinates[offset + 2] = point.z;
        }

        private static float3 ReadPoint(float[] data, int offset) =>
            new(data[offset], data[offset + 1] + 0.2f, data[offset + 2]);

        private void DrawPreviews(double now)
        {
            _expired.Clear();
            var buffer = _overlay.GetBuffer(out JobHandle dependencies);
            dependencies.Complete();
            foreach (var entry in _remote)
            {
                if (now >= entry.Value.expiresAt)
                {
                    _expired.Add(entry.Key);
                    continue;
                }

                Color outline = _cursors.PreviewColor(entry.Key, entry.Value.shape, now);
                Color fill = outline;
                fill.a = entry.Value.utility ? 0.45f : 0.28f;
                float[] data = entry.Value.curves;
                for (int i = 0; i < data.Length; i += RoadPreviewStream.Stride)
                {
                    var curve = new Bezier4x3(ReadPoint(data, i), ReadPoint(data, i + 3),
                        ReadPoint(data, i + 6), ReadPoint(data, i + 9));
                    if (math.distancesq(curve.a.xz, curve.d.xz) < 0.01f) continue;
                    if (entry.Value.utility)
                    {
                        // Project the thin conduit onto the surface without sampling terrain.
                        // Keep the original depth in the packet and in conflict detection.
                        const OverlayRenderSystem.StyleFlags projected = OverlayRenderSystem.StyleFlags.Projected;
                        buffer.DrawCurve(outline, fill, 0.45f, projected, curve, 3f);
                        buffer.DrawDashedCurve(outline, outline, 0.2f, projected, curve, 1f, 2f, 2f);
                        continue;
                    }
                    buffer.DrawCurve(outline, fill, 0.6f, OverlayRenderSystem.StyleFlags.DepthFadeBelow, curve, 8f);
                    buffer.DrawDashedCurve(outline, curve, 0.8f, 4f, 3f);
                }
            }
            foreach (int id in _expired) _remote.Remove(id);
        }
    }
}
