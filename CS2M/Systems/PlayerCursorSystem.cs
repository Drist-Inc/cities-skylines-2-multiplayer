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

namespace CS2M.Systems
{
    /// <summary>
    ///     Broadcasts the local player's world cursor on the Transient channel (15 Hz) and renders
    ///     remote players' cursors natively via Cities: Skylines II's OverlayRenderSystem.
    /// </summary>
    public partial class PlayerCursorSystem : GameSystemBase
    {
        private sealed class RemoteCursorState
        {
            public string Username;
            public string ToolName;
            public float3 Position;
            public DateTime LastUpdatedUtc;
        }

        private const double SendIntervalSeconds = 1.0 / 15.0;
        private const float MinMoveDistanceSq = 0.25f;
        private const double CursorExpireSeconds = 10.0;

        private static readonly Color[] Palette =
        {
            new Color(0.20f, 0.85f, 1.00f, 0.90f),
            new Color(0.30f, 0.95f, 0.55f, 0.90f),
            new Color(1.00f, 0.72f, 0.15f, 0.90f),
            new Color(1.00f, 0.35f, 0.55f, 0.90f),
            new Color(0.75f, 0.50f, 1.00f, 0.90f),
            new Color(1.00f, 0.55f, 0.20f, 0.90f),
        };

        private readonly Dictionary<int, RemoteCursorState> _remoteCursors = new();
        private ToolRaycastSystem _raycastSystem;
        private ToolSystem _toolSystem;
        private OverlayRenderSystem _overlayRenderSystem;

        private DateTime _lastSendUtc = DateTime.MinValue;
        private float3 _lastSentPos;
        private string _lastSentTool = string.Empty;

        protected override void OnCreate()
        {
            base.OnCreate();
            _raycastSystem = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _overlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
        }

        public void UpdateRemoteCursor(PlayerCursorCommand cmd)
        {
            if (cmd == null || cmd.SenderId == Command.LocalPlayerId)
            {
                return;
            }

            _remoteCursors[cmd.SenderId] = new RemoteCursorState
            {
                Username = cmd.Username ?? $"Player {cmd.SenderId}",
                ToolName = cmd.ToolName ?? string.Empty,
                Position = new float3(cmd.PosX, cmd.PosY, cmd.PosZ),
                LastUpdatedUtc = DateTime.UtcNow
            };
        }

        public void RemoveRemoteCursor(int playerId)
        {
            _remoteCursors.Remove(playerId);
        }

        public void ClearAll()
        {
            _remoteCursors.Clear();
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                if (_remoteCursors.Count > 0)
                {
                    _remoteCursors.Clear();
                }
                return;
            }

            DateTime now = DateTime.UtcNow;

            // 1. Sample and send local cursor at up to 15 Hz when moved
            if ((now - _lastSendUtc).TotalSeconds >= SendIntervalSeconds &&
                _raycastSystem != null &&
                _raycastSystem.GetRaycastResult(out RaycastResult result))
            {
                float3 pos = result.m_Hit.m_HitPosition;
                string toolName = _toolSystem?.activeTool?.toolID ?? string.Empty;
                if (math.distancesq(pos, _lastSentPos) >= MinMoveDistanceSq ||
                    !string.Equals(toolName, _lastSentTool, StringComparison.Ordinal))
                {
                    _lastSendUtc = now;
                    _lastSentPos = pos;
                    _lastSentTool = toolName;
                    CommandInternal.Instance.SendToAll(new PlayerCursorCommand
                    {
                        Username = NetworkInterface.Instance.LocalPlayer.Username ?? "Player",
                        ToolName = toolName,
                        PosX = pos.x,
                        PosY = pos.y,
                        PosZ = pos.z
                    });
                }
            }

            // 2. Render remote cursors via OverlayRenderSystem
            if (_remoteCursors.Count == 0 || _overlayRenderSystem == null)
            {
                return;
            }

            List<int> expired = null;
            OverlayRenderSystem.Buffer buffer = _overlayRenderSystem.GetBuffer(out JobHandle deps);
            deps.Complete();

            foreach (KeyValuePair<int, RemoteCursorState> kv in _remoteCursors)
            {
                if ((now - kv.Value.LastUpdatedUtc).TotalSeconds > CursorExpireSeconds)
                {
                    expired ??= new List<int>();
                    expired.Add(kv.Key);
                    continue;
                }

                Color color = Palette[Math.Abs(kv.Key) % Palette.Length];
                float3 p = kv.Value.Position;
                buffer.DrawCircle(color, p, 8f);
                buffer.DrawCircle(color, p, 2f);
                buffer.DrawLine(color, new Line3.Segment(p, p + new float3(0f, 18f, 0f)), 0.8f, true);
            }

            if (expired != null)
            {
                foreach (int id in expired)
                {
                    _remoteCursors.Remove(id);
                }
            }
        }
    }
}
