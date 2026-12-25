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
using Game.Input;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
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
        private const double MarkerSeconds = 3;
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
        private readonly Dictionary<int, (float3 position, double created)> _markers = new();
        private readonly List<int> _expired = new();
        private readonly CursorTiming _timing = new();
        internal readonly PreviewFootprint LocalRoad = new();
        internal readonly PreviewFootprint LocalBuilding = new();
        private int _conflictPlayer;
        private double _conflictUntil;
        internal int ConflictPlayer => Now < _conflictUntil ? _conflictPlayer : -1;
        private readonly PlayerCursorCommand _outgoing = new();
        private ToolRaycastSystem _raycastSystem;
        private ToolSystem _toolSystem;
        private OverlayRenderSystem _overlayRenderSystem;
        private CameraUpdateSystem _camera;
        private TerrainSystem _terrain;

        private double _lastFrame;
        private float3 _lastSentPos;

        protected override void OnCreate()
        {
            base.OnCreate();
            _raycastSystem = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
            _toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _overlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            _camera = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            _terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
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
            if (!PlayerMarkerCommand.IsPositionValid(target.x, target.y, target.z)) return;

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
            _markers.Remove(playerId);
        }

        public void ClearAll()
        {
            _historyPulse.Clear();
            ClearRemoteState();
        }

        private void ClearRemoteState()
        {
            _remoteCursors.Clear();
            _markers.Clear();
            LocalRoad.Clear();
            LocalBuilding.Clear();
            _conflictUntil = 0;
            _expired.Clear();
            _timing.Reset();
            _lastFrame = 0;
        }

        internal Color PreviewColor(int player, PreviewFootprint remote, double now)
        {
            if (!remote.Overlaps(LocalRoad, now) && !remote.Overlaps(LocalBuilding, now))
                return Palette[player % Palette.Length];
            _conflictPlayer = player;
            _conflictUntil = now + 0.25;
            return new Color(1f, 0.24f, 0.05f, 1f);
        }

        internal bool TryPlaceMarker(PlayerMarkerCommand pin)
        {
            double now = Now;
            if (pin.SenderId < 0 || !IsJoined(pin.SenderId) ||
                !PlayerMarkerCommand.IsPositionValid(pin.X, pin.Y, pin.Z) ||
                (_markers.TryGetValue(pin.SenderId, out var previous) && now - previous.created < 0.4))
                return false;
            _markers[pin.SenderId] = (new float3(pin.X, pin.Y, pin.Z), now);
            return true;
        }

        internal bool TryGetTarget(int id, bool marker, out float3 position)
        {
            position = default;
            if (marker)
            {
                if (!_markers.TryGetValue(id, out var pin) || Now - pin.created >= MarkerSeconds) return false;
                position = pin.position;
            }
            else
            {
                if (!_remoteCursors.TryGetValue(id, out var cursor) || Now - cursor.LastReceived > CursorExpireSeconds)
                    return false;
                position = cursor.Target;
            }
            return true;
        }

        internal bool Focus(float3 target)
        {
            if (!PlayerMarkerCommand.IsPositionValid(target.x, target.y, target.z) ||
                _camera.gamePlayController == null ||
                (_camera.activeCameraController is not CameraController &&
                 _camera.activeCameraController is not OrbitCameraController)) return false;
            if (_camera.activeCameraController is OrbitCameraController)
                _camera.activeCameraController = _camera.gamePlayController;
            var extent = new float3(80f, 10f, 80f);
            _camera.gamePlayController.GlideToBounds(new Bounds3(target - extent, target + extent), target, 0.4f);
            return true;
        }

        private bool TryGetWorldPoint(out float3 position)
        {
            position = default;
            var input = InputManager.instance;
            if (input == null || !input.controlOverWorld || input.mouseOverUI || input.hasInputFieldFocus ||
                !input.mouseOnScreen || !Application.isFocused) return false;
            if (_raycastSystem.GetRaycastResult(out RaycastResult result))
            {
                position = result.m_Hit.m_HitPosition;
                return true;
            }

            // The default selection tool ignores bare ground. Cast onto the existing CPU map
            // without forcing a GPU readback or modifying the active tool's selection masks.
            if (_toolSystem.activeTool is not DefaultToolSystem || _camera.activeCamera == null) return false;
            var terrain = _terrain.GetHeightData(false);
            if (!terrain.isCreated) return false;
            var ray = ToolRaycastSystem.CalculateRaycastLine(_camera.activeCamera);
            if (!TerrainUtils.Raycast(ref terrain, ray, false, out float t, out _, out _)) return false;
            position = math.lerp(ray.a, ray.b, t);
            return true;
        }

        protected override void OnUpdate()
        {
            if (!Command.IsMultiplayerActive ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING)
            {
                ClearAll();
                return;
            }

            double now = Now;
            bool highlight = _historyPulse.Sample(now, out float opacity, out float wave);
            bool joined = NetworkInterface.Instance.PlayerListJoined.Count >= 2;
            if (!joined)
            {
                ClearRemoteState();
                if (!highlight) return;
            }
            double frameSeconds = now - _lastFrame;
            _lastFrame = now;

            // Only the selection tool can place pins. Alt-click must never apply a bulldoze or build tool.
            bool pin = _toolSystem.activeTool is DefaultToolSystem && Mouse.current?.leftButton.wasPressedThisFrame == true &&
                (Keyboard.current?.leftAltKey.isPressed == true || Keyboard.current?.rightAltKey.isPressed == true);
            if (joined && (_timing.TrySample(now) || pin) && TryGetWorldPoint(out float3 pos) &&
                PlayerMarkerCommand.IsPositionValid(pos.x, pos.y, pos.z))
            {
                if (pin)
                {
                    var marker = new PlayerMarkerCommand { SenderId = Command.LocalPlayerId, X = pos.x, Y = pos.y, Z = pos.z };
                    if (TryPlaceMarker(marker)) CommandInternal.Instance.SendToAll(marker);
                }
                string toolName = _toolSystem?.activeTool?.toolID ?? string.Empty;
                bool toolChanged = !string.Equals(toolName, _outgoing.ToolName, StringComparison.Ordinal);
                if (_timing.ShouldSend(now, math.distancesq(pos, _lastSentPos), toolChanged))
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

            if ((!highlight && _remoteCursors.Count == 0 && _markers.Count == 0) || _overlayRenderSystem == null)
            {
                return;
            }

            _expired.Clear();
            float blend = CursorTiming.Blend(frameSeconds);
            OverlayRenderSystem.Buffer buffer = _overlayRenderSystem.GetBuffer(out JobHandle deps);
            deps.Complete();
            if (highlight) DrawHistoryPulse(buffer, opacity, wave);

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

            _expired.Clear();
            foreach (var entry in _markers)
            {
                double age = now - entry.Value.created;
                if (age >= MarkerSeconds)
                {
                    _expired.Add(entry.Key);
                    continue;
                }
                Color color = Palette[entry.Key % Palette.Length];
                float3 point = entry.Value.position;
                float3 top = point + new float3(0, 40, 0);
                buffer.DrawCircle(color, point, 18f);
                buffer.DrawCircle(color, point, 24f + 20f * (float)(age % 1));
                buffer.DrawLine(color, new Line3.Segment(point, top), 2f, true);
                buffer.DrawCircle(color, top, 6f);
            }
            foreach (int id in _expired) _markers.Remove(id);
        }
    }
}
