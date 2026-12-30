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
    internal readonly struct CameraBookmark
    {
        internal readonly float3 Pivot, Rotation;
        internal readonly float Zoom;
        internal CameraBookmark(float3 pivot, float3 rotation, float zoom)
        {
            Pivot = pivot;
            Rotation = rotation;
            Zoom = zoom;
        }

        internal bool Valid => PlayerMarkerCommand.IsPositionValid(Pivot.x, Pivot.y, Pivot.z) &&
            math.all(math.isfinite(Rotation)) && math.isfinite(Zoom);
    }

    /// <summary>
    ///     Broadcasts the local player's world cursor on the Transient channel (up to 60 Hz) and renders
    ///     each remote cursor and its caption together in the HUD.
    /// </summary>
    public partial class PlayerCursorSystem : GameSystemBase
    {
        private sealed class RemoteCursorState
        {
            public float3 Position;
            public float3 Target;
            public double LastReceived;
            public string Label;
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
        private CameraController _edgePaused;
        private int _viewSession = -1;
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
            ResumeEdgeScrolling();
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

            cursor.Label = IndicatorMath.Clean(cmd.Username);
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
            ResumeEdgeScrolling();
            _historyPulse.Clear();
            ClearRemoteState();
        }

        private void ClearRemoteState()
        {
            _remoteCursors.Clear();
            _markers.Clear();
            _cue = false;
            _lastCue = double.NegativeInfinity;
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
            // Both local and received markers arrive here. The network handler rejects our own echo.
            if (Mod.Instance.Settings.MarkerSound && now - _lastCue >= .4)
            {
                _lastCue = now;
                _cue = true;
            }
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

        // A stationary pointer on the edge can pan the new camera continuously
        // across the map. Only suspend an enabled controller, never change the
        // game's saved preference. Keyboard and drag movements remain available.
        internal static bool InsideMap(float x, float y, int width, int height)
        {
            float margin = math.max(2f, height * .012f);
            return x > margin && y > margin && x < width - margin && y < height - margin;
        }

        private void PauseEdgeScrolling()
        {
            var camera = _camera?.gamePlayController;
            if (camera == null || !camera.edgeScrolling) return;
            if (_edgePaused != camera) ResumeEdgeScrolling();
            _edgePaused = camera;
            camera.edgeScrolling = false;
        }

        private void ResumeEdgeScrolling()
        {
            if (_edgePaused != null) _edgePaused.edgeScrolling = true;
            _edgePaused = null;
        }

        internal CameraBookmark? RememberView()
        {
            if (_camera?.activeCameraController is not (CameraController or OrbitCameraController)) return null;
            var camera = _camera.activeCameraController;
            var view = new CameraBookmark(camera.pivot, camera.rotation, camera.zoom);
            return view.Valid ? view : null;
        }

        internal bool RestoreView(CameraBookmark view)
        {
            if (!view.Valid || _camera?.gamePlayController == null ||
                _camera.activeCameraController is not (CameraController or OrbitCameraController)) return false;
            var camera = _camera.gamePlayController;
            if (!ReferenceEquals(_camera.activeCameraController, camera)) _camera.activeCameraController = camera;
            PauseEdgeScrolling();
            camera.pivot = view.Pivot;
            camera.rotation = view.Rotation;
            camera.zoom = view.Zoom;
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
            PauseEdgeScrolling();
            _camera.gamePlayController.GlideToBounds(new Bounds3(target - extent, target + extent), target, 0.4f);
            return true;
        }

        internal static bool PointerOverWorld => Application.isFocused && InputManager.instance is
            { controlOverWorld: true, mouseOverUI: false, hasInputFieldFocus: false, mouseOnScreen: true };

        private bool TryGetWorldPoint(out float3 position)
        {
            position = default;
            if (!PointerOverWorld) return false;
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

            if (_viewSession != ToolSyncState.Session && _camera?.gamePlayController != null)
            {
                _viewSession = ToolSyncState.Session;
                if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT) PauseEdgeScrolling();
            }
            if (_edgePaused != null && Application.isFocused && InputManager.instance is { mouseOnScreen: true } input)
            {
                var p = input.mousePosition;
                if (InsideMap(p.x, p.y, Screen.width, Screen.height)) ResumeEdgeScrolling();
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
                // Previews have their own stream. Cursor consumers only use position and label.
                string label = Mod.Instance.Settings.CursorLabel;
                bool labelChanged = !string.Equals(label, _outgoing.Username, StringComparison.Ordinal);
                if (_timing.ShouldSend(now, math.distancesq(pos, _lastSentPos), labelChanged))
                {
                    // This transient command is serialized synchronously and never queued as a transaction.
                    _lastSentPos = pos;
                    _outgoing.Username = label;
                    _outgoing.PosX = pos.x;
                    _outgoing.PosY = pos.y;
                    _outgoing.PosZ = pos.z;
                    CommandInternal.Instance.SendToAll(_outgoing);
                }
            }

            if (!highlight && _remoteCursors.Count == 0 && _markers.Count == 0) return;

            _expired.Clear();
            float blend = CursorTiming.Blend(frameSeconds);
            foreach (KeyValuePair<int, RemoteCursorState> kv in _remoteCursors)
            {
                RemoteCursorState cursor = kv.Value;
                if (now - cursor.LastReceived > CursorExpireSeconds)
                {
                    _expired.Add(kv.Key);
                    continue;
                }

                cursor.Position = math.lerp(cursor.Position, cursor.Target, blend);
            }

            foreach (int id in _expired)
            {
                _remoteCursors.Remove(id);
            }

            // The HUD draws the cursor and name from a single projection. Only world effects need the overlay.
            if ((!highlight && _markers.Count == 0) || _overlayRenderSystem == null) return;
            OverlayRenderSystem.Buffer buffer = _overlayRenderSystem.GetBuffer(out JobHandle deps);
            deps.Complete();
            if (highlight) DrawHistoryPulse(buffer, opacity, wave);
            _expired.Clear();
            foreach (var entry in _markers)
            {
                double age = now - entry.Value.created;
                if (age >= MarkerSeconds)
                {
                    _expired.Add(entry.Key);
                    continue;
                }
                DrawMarker(buffer, entry.Key, entry.Value.position, age);
            }
            foreach (int id in _expired) _markers.Remove(id);
        }
    }
}
