using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Colossal.Mathematics;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Networking;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // One small page per sample on the transient channel. Every primitive is
    // independent. A lost page cannot turn another page into a different shape.
    public sealed class PlayerToolPreviewCommand : CommandBase
    {
        public uint Sequence { get; set; }
        public int Page { get; set; }
        public int Pages { get; set; }
        public float[] Data { get; set; }

        internal bool IsValid()
        {
            if (Data == null) return false;
            if (Pages == 0) return Page == 0 && Data.Length == 0;
            if (Pages < 1 || Pages > ToolPreviewBatch.MaxPages || Page < 0 || Page >= Pages ||
                Data.Length == 0 || Data.Length > ToolPreviewBatch.PageSize ||
                Data.Length % ToolPreviewBatch.Stride != 0 ||
                Page + 1 != Pages && Data.Length != ToolPreviewBatch.PageSize) return false;
            for (int i = 0; i < Data.Length; i += ToolPreviewBatch.Stride)
            {
                float kind = math.abs(Data[i]);
                if (kind != 1 && kind != 2 && kind != 3 && kind != 4) return false;
                if (!(Data[i + 1] >= 0.1f && Data[i + 1] <= 2048)) return false;
                for (int j = 2; j < ToolPreviewBatch.Stride; j++)
                    if (!(math.abs(Data[i + j]) <= 65536)) return false;
                if (kind == 4 && (math.abs(Data[i + 5]) > 7 || Data[i + 6] < .1f || Data[i + 6] > 2048))
                    return false;
            }
            return true;
        }
    }

    internal sealed partial class ToolPreviewBatch
    {
        internal const int Stride = 14, PageSize = Stride * 12, MaxPages = 12;
        private readonly float[] _items = new float[PageSize * MaxPages];
        internal float[] Items => _items;
        private readonly PlayerToolPreviewCommand _packet = new() { Data = Array.Empty<float>() };
        private double _refresh;
        internal int Count { get; private set; }
        internal bool Full => Count >= _items.Length / Stride;
        internal void Begin() => Count = 0;
        internal void Reset()
        {
            Count = _packet.Pages = _packet.Page = 0;
            _refresh = 0;
            _packet.Data = Array.Empty<float>();
        }

        private void Add(int kind, bool deleting, float width, float3 a, float3 b = default,
            float3 c = default, float3 d = default)
        {
            if (Full || !math.isfinite(width) || !Valid(a) || !Valid(b) || !Valid(c) || !Valid(d)) return;
            // Some tools describe a selected node as a zero-length course.
            // The overlay skips these strokes, so send the footprint instead.
            if ((kind == 3 && math.distancesq(a.xz, d.xz) < .01f) ||
                (kind == 2 && math.distancesq(a.xz, b.xz) < .001f))
            {
                kind = 1;
                width *= .5f;
                b = c = d = default;
            }
            int i = Count++ * Stride;
            _items[i] = deleting ? -kind : kind;
            _items[i + 1] = math.clamp(width, 0.1f, 2048f);
            Put(i + 2, a);
            Put(i + 5, b);
            Put(i + 8, c);
            Put(i + 11, d);
        }

        private static bool Valid(float3 point) => math.all(math.abs(point) <= 65536);
        private void Put(int index, float3 p)
        {
            _items[index] = p.x;
            _items[index + 1] = p.y;
            _items[index + 2] = p.z;
        }

        internal void Point(float3 p, float radius, bool deleting) => Add(1, deleting, radius, p);
        internal void Line(float3 a, float3 b, float width, bool deleting) => Add(2, deleting, width, a, b);
        internal void Curve(Bezier4x3 curve, float width, bool deleting) =>
            Add(3, deleting, width, curve.a, curve.b, curve.c, curve.d);
        internal void MovingCurve(EntityManager manager, Entity entity, Bezier4x3 curve)
        {
            var prefab = manager.GetComponentData<Game.Prefabs.PrefabRef>(entity).m_Prefab;
            Curve(curve, NetWidth(manager, entity, manager.Exists(prefab) ? prefab : Entity.Null), false);
        }

        internal void MovingObject(EntityManager manager, Entity entity, Game.Objects.Transform pose)
        {
            var prefab = manager.GetComponentData<Game.Prefabs.PrefabRef>(entity).m_Prefab;
            AddObject(manager, manager.Exists(prefab) ? prefab : Entity.Null, pose.m_Position, pose.m_Rotation, false);
        }

        internal void Lot(float3 center, float yaw, float width, float depth, bool deleting) =>
            Add(4, deleting, width, center, new float3(math.atan2(math.sin(yaw), math.cos(yaw)),
                math.clamp(depth, 0.1f, 2048f), 0));

        internal PlayerToolPreviewCommand Update(double now)
        {
            int length = Count * Stride;
            int pages = (length + PageSize - 1) / PageSize;
            if (pages == 0 && _packet.Pages == 0) return null;
            int page = pages > 1 && pages == _packet.Pages ? (_packet.Page + 1) % pages : 0;
            int start = page * PageSize;
            int size = Math.Min(length - start, PageSize);
            bool changed = pages != _packet.Pages || page != _packet.Page || size != _packet.Data.Length;
            for (int i = 0; !changed && i < size; i++)
                changed = math.abs(_items[start + i] - _packet.Data[i]) >= 0.005f;
            if (!changed && now < _refresh) return null;
            if (_packet.Data.Length != size) _packet.Data = size == 0 ? Array.Empty<float>() : new float[size];
            Array.Copy(_items, start, _packet.Data, 0, size);
            _packet.Page = page;
            _packet.Pages = pages;
            _packet.Sequence = unchecked(_packet.Sequence + 1);
            _refresh = now + .25;
            return _packet;
        }
    }

    public sealed class PlayerToolPreviewHandler : CommandHandler<PlayerToolPreviewCommand>
    {
        private sealed class Last { internal uint Sequence; }
        private readonly ConditionalWeakTable<RemotePlayer, Last> _last = new();
        public PlayerToolPreviewHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.Transient;
        }

        protected override void Handle(PlayerToolPreviewCommand cmd)
        {
            var net = NetworkInterface.Instance;
            if (cmd == null || cmd.SenderId < 0 || cmd.SenderId == net.LocalPlayer.PlayerId ||
                net.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING || !cmd.IsValid()) return;
            var sender = net.GetPlayerById(cmd.SenderId);
            if (sender == null || sender.PlayerStatus != PlayerStatus.PLAYING) return;
            if (_last.TryGetValue(sender, out var previous) && unchecked((int)(cmd.Sequence - previous.Sequence)) <= 0)
                return;
            _last.GetValue(sender, _ => new Last()).Sequence = cmd.Sequence;
            if (net.LocalPlayer.PlayerType == PlayerType.SERVER) net.SendToOtherClients(cmd, sender);
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ToolPreviewSystem>()?.Receive(cmd);
        }
    }
}
