using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using Game;
using Game.Common;
using Game.Rendering;
using Game.Tools;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CS2M.Systems
{
    /// <summary>
    ///     Broadcasts the local player's world cursor on the Transient channel (up to 60 Hz) and renders
    ///     remote players' cursors natively via Cities: Skylines II's OverlayRenderSystem.
    /// </summary>
    public partial class PlayerCursorSystem : GameSystemBase
    {
        private sealed class RemoteCursorState
        {
            public float3 Position;
            public float3 Target;
            public double LastReceived;
        }

        private const double CursorExpireSeconds = 4.0;
        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        internal static readonly Color[] Palette =
        {
            new Color(0.20f, 0.85f, 1.00f, 0.90f),
            new Color(0.30f, 0.95f, 0.55f, 0.90f),
            new Color(1.00f, 0.72f, 0.15f, 0.90f),
            new Color(1.00f, 0.35f, 0.55f, 0.90f),
            new Color(0.75f, 0.50f, 1.00f, 0.90f),
            new Color(1.00f, 0.55f, 0.20f, 0.90f),
        };

        private readonly Dictionary<int, RemoteCursorState> _remoteCursors = new();
        private readonly List<int> _expired = new();
        private readonly CursorTiming _timing = new();
        private readonly PlayerCursorCommand _outgoing = new();
        private ToolRaycastSystem _raycastSystem;
        private ToolSystem _toolSystem;
        private OverlayRenderSystem _overlayRenderSystem;

        private double _lastFrame;
        private float3 _lastSentPos;

        protected override void OnCreate()
        {
            base.OnCreate();
            _raycastSystem = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _overlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            NetworkInterface.Instance.PlayerDisconnectedEvent += OnPlayerDisconnected;
        }

        protected override void OnDestroy()
        {
            NetworkInterface.Instance.PlayerDisconnectedEvent -= OnPlayerDisconnected;
            base.OnDestroy();
        }

        private void OnPlayerDisconnected(Player player) => RemoveRemoteCursor(player.PlayerId);

        private static bool IsJoined(int playerId)
        {
            foreach (Player player in NetworkInterface.Instance.PlayerListJoined)
            {
                if (player.PlayerId == playerId) return true;
            }
            return false;
        }

        public void UpdateRemoteCursor(PlayerCursorCommand cmd)
        {
            if (cmd == null || cmd.SenderId < 0 || cmd.SenderId == Command.LocalPlayerId ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
                return;

            var target = new float3(cmd.PosX, cmd.PosY, cmd.PosZ);
            if (!math.all(math.isfinite(target))) return;

            double now = Now;
            if (!_remoteCursors.TryGetValue(cmd.SenderId, out RemoteCursorState cursor))
            {
                // A late transient packet must not bring back a disconnected player's cursor.
                if (!IsJoined(cmd.SenderId)) return;
                cursor = new RemoteCursorState { Position = target };
                _remoteCursors.Add(cmd.SenderId, cursor);
            }
            else if (CursorTiming.ShouldSnap(now - cursor.LastReceived, math.distancesq(cursor.Position, target)))
            {
                cursor.Position = target;
            }

            cursor.Target = target;
            cursor.LastReceived = now;
        }

        public void RemoveRemoteCursor(int playerId)
        {
            _remoteCursors.Remove(playerId);
        }

        public void ClearAll()
        {
            _remoteCursors.Clear();
            _expired.Clear();
            _timing.Reset();
            _lastFrame = 0;
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING ||
                NetworkInterface.Instance.PlayerListJoined.Count < 2)
            {
                ClearAll();
                return;
            }

            double now = Now;
            double frameSeconds = now - _lastFrame;
            _lastFrame = now;

            if (_timing.TrySample(now) && _raycastSystem != null &&
                _raycastSystem.GetRaycastResult(out RaycastResult result))
            {
                float3 pos = result.m_Hit.m_HitPosition;
                string toolName = _toolSystem?.activeTool?.toolID ?? string.Empty;
                bool toolChanged = !string.Equals(toolName, _outgoing.ToolName, StringComparison.Ordinal);
                if (math.all(math.isfinite(pos)) && _timing.ShouldSend(now, math.distancesq(pos, _lastSentPos), toolChanged))
                {
                    // This transient command is serialized synchronously and never queued as a transaction.
                    _lastSentPos = pos;
                    _outgoing.Username = NetworkInterface.Instance.LocalPlayer.Username ?? "Player";
                    _outgoing.ToolName = toolName;
                    _outgoing.PosX = pos.x;
                    _outgoing.PosY = pos.y;
                    _outgoing.PosZ = pos.z;
                    CommandInternal.Instance.SendToAll(_outgoing);
                }
            }

            if (_remoteCursors.Count == 0 || _overlayRenderSystem == null)
            {
                return;
            }

            _expired.Clear();
            float blend = CursorTiming.Blend(frameSeconds);
            OverlayRenderSystem.Buffer buffer = _overlayRenderSystem.GetBuffer(out JobHandle deps);
            deps.Complete();

            foreach (KeyValuePair<int, RemoteCursorState> kv in _remoteCursors)
            {
                RemoteCursorState cursor = kv.Value;
                if (now - cursor.LastReceived > CursorExpireSeconds)
                {
                    _expired.Add(kv.Key);
                    continue;
                }

                Color color = Palette[kv.Key % Palette.Length];
                float3 p = math.lerp(cursor.Position, cursor.Target, blend);
                cursor.Position = p;
                buffer.DrawCircle(color, p, 8f);
                buffer.DrawCircle(color, p, 2f);
                buffer.DrawLine(color, new Line3.Segment(p, p + new float3(0f, 18f, 0f)), 0.8f, true);
            }

            foreach (int id in _expired)
            {
                _remoteCursors.Remove(id);
            }
        }
    }
}
