using System.Collections.Generic;
using Colossal.Mathematics;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Color = UnityEngine.Color;
using Stopwatch = System.Diagnostics.Stopwatch;
using Transform = Game.Objects.Transform;

namespace CS2M.Systems
{
    /// <summary>Shares the active building lot as an overlay, without spawning remote objects.</summary>
    public partial class BuildingPreviewSystem : GameSystemBase
    {
        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        private readonly BuildingPreviewStream _local = new();
        private readonly Dictionary<int, (float[] lot, double expiresAt, PreviewFootprint shape)> _remote = new();
        private PlayerCursorSystem _cursors;
        private readonly List<int> _expired = new();
        private ToolSystem _tools;
        private PrefabSystem _prefabs;
        private OverlayRenderSystem _overlay;
        private EntityQuery _buildings;
        private EntityQuery _definitions;

        protected override void OnCreate()
        {
            base.OnCreate();
            _tools = World.GetOrCreateSystemManaged<ToolSystem>();
            _cursors = World.GetOrCreateSystemManaged<PlayerCursorSystem>();
            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            _buildings = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Buildings.Building>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.Exclude<Game.Common.Owner>(), ComponentType.Exclude<Deleted>());
            _definitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.ReadOnly<ObjectDefinition>(), ComponentType.Exclude<Deleted>());
            NetworkInterface.Instance.PlayerDisconnectedEvent += OnPlayerDisconnected;
        }

        protected override void OnDestroy()
        {
            NetworkInterface.Instance.PlayerDisconnectedEvent -= OnPlayerDisconnected;
            base.OnDestroy();
        }

        private void OnPlayerDisconnected(Player player) => _remote.Remove(player.PlayerId);

        public void UpdateRemotePreview(PlayerBuildingPreviewCommand cmd)
        {
            if (cmd == null || cmd.SenderId < 0 || cmd.SenderId == Command.LocalPlayerId || !cmd.IsValid()) return;
            // A real lot spans at least one cell. Avoid degenerate lines at large world coordinates.
            if (cmd.Values.Length == 0 || cmd.Values[4] < BuildingPreviewStream.CellSize ||
                cmd.Values[5] < BuildingPreviewStream.CellSize)
                _remote.Remove(cmd.SenderId);
            else
            {
                double now = Now;
                var shape = _remote.TryGetValue(cmd.SenderId, out var previous) ? previous.shape : new PreviewFootprint();
                shape.SetBuilding(cmd.Values, now);
                _remote[cmd.SenderId] = (cmd.Values, now + BuildingPreviewStream.ExpirySeconds, shape);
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
            // Committed remote actions temporarily use the local tool pipeline.
            if (!ToolSyncState.RemoteFrame && ToolSyncState.RemotePreview == null &&
                ToolSyncState.PendingRemoteAction == null && _local.TrySample(now))
            {
                var update = Capture(now);
                if (update != null)
                {
                    _cursors.LocalBuilding.SetBuilding(update.Values, now);
                    CommandInternal.Instance.SendToAll(update);
                }
            }
            if (_remote.Count != 0) DrawPreviews(now);
        }

        private PlayerBuildingPreviewCommand Capture(double now)
        {
            if (_tools.activeTool is not ObjectToolSystem tool || tool.prefab is not BuildingPrefab building ||
                tool.actualMode != ObjectToolSystem.Mode.Create || _tools.applyMode == ApplyMode.Apply ||
                !_prefabs.TryGetEntity(building, out Entity prefab) || !EntityManager.HasComponent<BuildingData>(prefab) ||
                !TryGetPlacement(prefab, out Transform transform)) return _local.Clear();

            quaternion rotation = transform.m_Rotation;
            float norm = math.lengthsq(rotation.value);
            if (!math.isfinite(norm) || norm < 0.0001f) return _local.Clear();
            float3 forward = math.mul(math.normalize(rotation), new float3(0f, 0f, 1f));
            float3 p = transform.m_Position;
            int2 size = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
            return _local.GetUpdate(now, p.x, p.y, p.z, forward.x, forward.z, size.x, size.y);
        }

        private bool TryGetPlacement(Entity prefab, out Transform transform)
        {
            transform = default;
            bool found = false;
            // Snapping can regenerate neighbouring buildings. Accept only one new root of the selected prefab.
            if (!_buildings.IsEmptyIgnoreFilter)
            {
                using var buildings = _buildings.ToEntityArray(Allocator.Temp);
                foreach (Entity e in buildings)
                {
                    if (EntityManager.GetComponentData<PrefabRef>(e).m_Prefab != prefab) continue;
                    Temp temp = EntityManager.GetComponentData<Temp>(e);
                    if (temp.m_Original != Entity.Null || (temp.m_Flags & TempFlags.Create) == 0 ||
                        (temp.m_Flags & (TempFlags.Delete | TempFlags.Hidden | TempFlags.Cancel |
                            TempFlags.Duplicate | TempFlags.Upgrade | TempFlags.SubDetail)) != 0) continue;
                    if (found) return false;
                    transform = EntityManager.GetComponentData<Transform>(e);
                    found = true;
                }
            }

            // The definition can precede its snapped Temp building by a frame.
            if (found || _definitions.IsEmptyIgnoreFilter) return found;
            using var definitions = _definitions.ToEntityArray(Allocator.Temp);
            foreach (Entity e in definitions)
            {
                CreationDefinition def = EntityManager.GetComponentData<CreationDefinition>(e);
                if (def.m_Prefab != prefab || def.m_Original != Entity.Null || def.m_Owner != Entity.Null ||
                    (def.m_Flags & (CreationFlags.Permanent | CreationFlags.Delete | CreationFlags.Hidden |
                        CreationFlags.Upgrade | CreationFlags.Relocate | CreationFlags.Duplicate)) != 0) continue;
                ObjectDefinition obj = EntityManager.GetComponentData<ObjectDefinition>(e);
                if (obj.m_IsDecoration) continue;
                if (found) return false;
                transform.m_Position = obj.m_Position;
                transform.m_Rotation = obj.m_Rotation;
                found = true;
            }
            return found;
        }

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

                float[] lot = entry.Value.lot;
                Color outline = _cursors.PreviewColor(entry.Key, entry.Value.shape, now);
                Color fill = outline;
                fill.a = 0.22f;
                float3 center = new(lot[0], lot[1] + 0.2f, lot[2]);
                float3 forward = math.mul(quaternion.RotateY(lot[3]), new float3(0f, 0f, 1f));
                float3 halfDepth = forward * (lot[5] * 0.5f);
                var axis = new Line3.Segment(center - halfDepth, center + halfDepth);
                buffer.DrawLine(outline, fill, 0.6f, OverlayRenderSystem.StyleFlags.DepthFadeBelow,
                    axis, lot[4], float2.zero);

                // A chevron distinguishes the front even when rotating a square lot.
                float size = math.min(6f, math.min(lot[4], lot[5]) * 0.25f);
                float3 side = new float3(forward.z, 0, -forward.x) * size;
                float3 tip = center + halfDepth - forward * (size * 0.3f);
                float3 back = tip - forward * size;
                buffer.DrawLine(outline, new Line3.Segment(back - side, tip), 0.8f, false);
                buffer.DrawLine(outline, new Line3.Segment(back + side, tip), 0.8f, false);
            }
            foreach (int id in _expired) _remote.Remove(id);
        }
    }
}
