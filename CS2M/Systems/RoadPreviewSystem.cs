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
    /// <summary>Reads local road previews and draws remote ones without changing the tool pipeline.</summary>
    public partial class RoadPreviewSystem : GameSystemBase
    {
        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        private readonly RoadPreviewStream _local = new();
        private readonly Dictionary<int, (float[] curves, double expiresAt)> _remote = new();
        private readonly List<int> _expired = new();
        private ToolSystem _tools;
        private OverlayRenderSystem _overlay;
        private EntityQuery _edges;
        private EntityQuery _courses;

        protected override void OnCreate()
        {
            base.OnCreate();
            _tools = World.GetOrCreateSystemManaged<ToolSystem>();
            _overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            _edges = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Edge>(),
                ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<Game.Net.Curve>(), ComponentType.Exclude<Deleted>());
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
                _remote[cmd.SenderId] = (curves, Now + RoadPreviewStream.ExpirySeconds);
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
                var update = _local.GetUpdate(Capture(), now);
                if (update != null) CommandInternal.Instance.SendToAll(update);
            }
            if (_remote.Count != 0) DrawPreviews(now);
        }

        private int Capture()
        {
            if (_tools.activeTool is not NetToolSystem tool || tool.prefab is not RoadPrefab ||
                _tools.applyMode == ApplyMode.Apply)
                return 0;

            int count = 0;
            if (!_edges.IsEmptyIgnoreFilter)
            {
                using var edges = _edges.ToEntityArray(Allocator.Temp);
                foreach (Entity e in edges)
                {
                    Temp temp = EntityManager.GetComponentData<Temp>(e);
                    if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Hidden | TempFlags.Cancel | TempFlags.Duplicate)) != 0)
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
                if ((def.m_Flags & (CreationFlags.Permanent | CreationFlags.Delete | CreationFlags.Hidden)) != 0 ||
                    def.m_Prefab == Entity.Null || !EntityManager.HasComponent<RoadData>(def.m_Prefab))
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

                Color outline = PlayerCursorSystem.Palette[entry.Key % PlayerCursorSystem.Palette.Length];
                Color fill = outline;
                fill.a = 0.28f;
                float[] data = entry.Value.curves;
                for (int i = 0; i < data.Length; i += RoadPreviewStream.Stride)
                {
                    var curve = new Bezier4x3(ReadPoint(data, i), ReadPoint(data, i + 3),
                        ReadPoint(data, i + 6), ReadPoint(data, i + 9));
                    if (math.distancesq(curve.a.xz, curve.d.xz) < 0.01f) continue;
                    buffer.DrawCurve(outline, fill, 0.6f, OverlayRenderSystem.StyleFlags.DepthFadeBelow, curve, 8f);
                    buffer.DrawDashedCurve(outline, curve, 0.8f, 4f, 3f);
                }
            }
            foreach (int id in _expired) _remote.Remove(id);
        }
    }
}
