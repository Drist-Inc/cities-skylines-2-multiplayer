using System.Collections.Generic;
using Colossal.Mathematics;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Networking;
using Game;
using Game.Rendering;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Color = UnityEngine.Color;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CS2M.Systems
{
    // Visuals only. Rendering a peer's selection never creates or deletes a game entity.
    public partial class ToolPreviewSystem : GameSystemBase
    {
        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        private sealed class Remote
        {
            internal readonly (float[] values, double expires)[] Pages =
                new (float[], double)[ToolPreviewBatch.MaxPages];
            internal int Count;
        }
        private readonly ToolPreviewBatch _preview = new();
        private readonly Dictionary<int, Remote> _remote = new();
        private readonly List<int> _expired = new();
        private ToolSystem _tools;
        private OverlayRenderSystem _overlay;
        private double _sampleAt;
        private static (ToolBaseSystem tool, int frame, Entity target, float3 center, float radius, bool deleting) _hover;

        internal static void Hover(ToolBaseSystem tool, float3 center, float radius, bool deleting) =>
            _hover = (tool, UnityEngine.Time.frameCount, Entity.Null, center, radius, deleting);

        internal static void Hover(ToolBaseSystem tool, Entity target, bool deleting) =>
            _hover = (tool, UnityEngine.Time.frameCount, target, default, 0, deleting);

        private void CaptureHover()
        {
#if CS2M_TEST_FAULTS
            if (_testHover.target != Entity.Null && CaptureTestHover()) return;
#endif
            var hover = _hover;
            if (hover.tool == null || !ReferenceEquals(_tools.activeTool, hover.tool) ||
                hover.frame != UnityEngine.Time.frameCount || !PlayerCursorSystem.PointerOverWorld) return;
            if (hover.target != Entity.Null) _preview.AddTarget(EntityManager, hover.target, hover.deleting);
            else if (hover.radius > 0) _preview.Point(hover.center, hover.radius, hover.deleting);
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            _tools = World.GetOrCreateSystemManaged<ToolSystem>();
            _overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            CreateDemolitionQueries();
            CreatePlacementQueries();
            NetworkInterface.Instance.PlayerDisconnectedEvent += Disconnect;
        }

        private void Disconnect(Player player) => _remote.Remove(player.PlayerId);

        protected override void OnDestroy()
        {
#if CS2M_TEST_FAULTS
            _testHover = default;
#endif
            _hover = default;
            NetworkInterface.Instance.PlayerDisconnectedEvent -= Disconnect;
            base.OnDestroy();
        }

        internal void Receive(PlayerToolPreviewCommand cmd)
        {
            if (cmd.Pages == 0) { _remote.Remove(cmd.SenderId); return; }
            if (!_remote.TryGetValue(cmd.SenderId, out var remote))
                _remote.Add(cmd.SenderId, remote = new Remote());
            if (remote.Count != cmd.Pages)
            {
                System.Array.Clear(remote.Pages, 0, remote.Pages.Length);
                remote.Count = cmd.Pages;
            }
            remote.Pages[cmd.Page] = (cmd.Data, Now + RoadPreviewStream.ExpirySeconds);
        }

        protected override void OnUpdate()
        {
            var net = NetworkInterface.Instance;
            bool localNetwork = TransformSync.DrawingNetwork && net.LocalPlayer.CanEdit;
            if (!Command.IsMultiplayerActive || net.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                net.PlayerListJoined.Count < 2 && !localNetwork)
            {
                _preview.Reset();
                _remote.Clear();
#if CS2M_TEST_FAULTS
                _testHover = default;
#endif
                return;
            }
            double now = Now;
            if (now >= _sampleAt && !ToolSyncState.RemoteFrame && ToolSyncState.RemotePreview == null &&
                ToolSyncState.PendingRemoteAction == null)
            {
                _sampleAt = now + 1d / 30;
                _preview.Begin();
                if (net.LocalPlayer.CanEdit && TransformSync.Previewing)
                    TransformSync.Preview(EntityManager, _preview);
                else if (net.LocalPlayer.CanEdit && _tools.activeTool != null && _tools.applyMode != ApplyMode.Apply)
                {
                    CaptureHover();
                    CaptureDemolition();
                    if (!_preview.Full) CapturePlacement();
                }
                var cmd = _preview.Update(now);
                if (cmd != null && net.PlayerListJoined.Count >= 2) CommandInternal.Instance.SendToAll(cmd);
            }

            if (_remote.Count == 0 && !localNetwork) return;
            var buffer = _overlay.GetBuffer(out JobHandle handle);
            handle.Complete();
            if (localNetwork)
                for (int i = 0; i < _preview.Count; i++)
                    Draw(buffer, _preview.Items, i * ToolPreviewBatch.Stride,
                        PlayerCursorSystem.Palette[net.LocalPlayer.PlayerId % PlayerCursorSystem.Palette.Length]);
            _expired.Clear();
            foreach (var pair in _remote)
            {
                var remote = pair.Value;
                bool alive = false;
                for (int j = 0; j < remote.Count; j++)
                {
                    var (data, expires) = remote.Pages[j];
                    if (data == null || expires <= now) continue;
                    alive = true;
                    for (int i = 0; i < data.Length; i += ToolPreviewBatch.Stride)
                        Draw(buffer, data, i, PlayerCursorSystem.Palette[pair.Key % PlayerCursorSystem.Palette.Length]);
                }
                if (!alive) _expired.Add(pair.Key);
            }
            foreach (int id in _expired) _remote.Remove(id);
        }

#if CS2M_TEST_FAULTS
        private (Entity target, float radius, bool deleting, int session, double expires) _testHover;

        internal void TestHover(Entity target, float radius, bool deleting)
        {
            _testHover = default;
            if (target == Entity.Null || !math.isfinite(radius) || radius < 0) return;
            _testHover = (target, radius, deleting, ToolSyncState.Session, Now + .65);
        }

        private bool CaptureTestHover()
        {
            var hover = _testHover;
            var entity = hover.target;
            if (hover.expires <= Now || hover.session != ToolSyncState.Session ||
                !LiveDemolitionEntity(entity) || EntityManager.HasComponent<Temp>(entity) ||
                !EntityManager.HasComponent<Game.Objects.Transform>(entity))
            {
                _testHover = default;
                return false;
            }
            if (hover.radius == 0) _preview.AddTarget(EntityManager, entity, hover.deleting);
            else _preview.Point(EntityManager.GetComponentData<Game.Objects.Transform>(entity).m_Position,
                hover.radius, hover.deleting);
            return true;
        }

        internal float[] VisiblePage(int sender)
        {
            if (!_remote.TryGetValue(sender, out var remote) || remote.Count == 0) return null;
            var page = remote.Pages[0];
            return page.expires > Now ? page.values : null;
        }
#endif

        private static float3 Read(float[] data, int index) =>
            new(data[index], data[index + 1] + .35f, data[index + 2]);

        private static void Draw(OverlayRenderSystem.Buffer buffer, float[] data, int i, Color player)
        {
            bool remove = data[i] < 0;
            int kind = (int)math.abs(data[i]);
            float width = data[i + 1];
            float3 a = Read(data, i + 2);
            var outline = remove ? new Color(1f, .22f, .13f, .95f) : player;
            Color fill = outline;
            fill.a = remove ? .34f : .22f;
            float3 center = a;
            const OverlayRenderSystem.StyleFlags projected = OverlayRenderSystem.StyleFlags.Projected;
            if (kind == 1)
            {
                buffer.DrawCircle(outline, a, math.max(1f, width * 2));
            }
            else if (kind == 3)
            {
                var curve = new Bezier4x3(a, Read(data, i + 5), Read(data, i + 8), Read(data, i + 11));
                if (math.distancesq(curve.a.xz, curve.d.xz) < .01f) return;
                buffer.DrawCurve(outline, fill, .45f, projected, curve, width);
                center = (curve.a + curve.d + 3f * (curve.b + curve.c)) * .125f;
            }
            else
            {
                float3 b;
                if (kind == 4)
                {
                    float3 half = math.forward(quaternion.RotateY(data[i + 5])) * (data[i + 6] * .5f);
                    b = a + half;
                    a -= half;
                }
                else b = Read(data, i + 5);
                if (math.distancesq(a.xz, b.xz) < .001f) return;
                buffer.DrawLine(outline, fill, .4f, projected, new Line3.Segment(a, b), width, float2.zero);
                center = (a + b) * .5f;
            }
            if (!remove) return;
            // Keep demolition recognizable even for a player with a red cursor.
            float size = math.clamp(width * .32f, 1.7f, 7f);
            var dx = new float3(size, 0, size);
            var dz = new float3(size, 0, -size);
            buffer.DrawLine(outline, outline, .1f, projected, new Line3.Segment(center - dx, center + dx), .8f, float2.zero);
            buffer.DrawLine(outline, outline, .1f, projected, new Line3.Segment(center - dz, center + dz), .8f, float2.zero);
        }
    }
}
