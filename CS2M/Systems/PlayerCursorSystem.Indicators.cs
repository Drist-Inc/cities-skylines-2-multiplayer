using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Networking;
using CS2M.UI;
using Game.Rendering;
using Unity.Mathematics;
using UnityEngine;

namespace CS2M.Systems
{
    public partial class PlayerCursorSystem
    {
        private double _lastCue = double.NegativeInfinity;
        private bool _cue;

        internal bool TakeMarkerCue()
        {
            if (!_cue) return false;
            _cue = false;
            return Now - _lastCue < MarkerSeconds && Mod.Instance.Settings.MarkerSound;
        }

        private static (int color, float scale) MarkerStyle(int id)
        {
            var s = Mod.Instance.Settings;
            bool own = id == Command.LocalPlayerId;
            int color = IndicatorMath.ColorIndex(own ? s.OwnMarkerColor : s.OtherMarkerColor, id);
            float scale = IndicatorMath.Size(own ? s.OwnMarkerSize : s.OtherMarkerSize) * .01f;
            return (color, scale);
        }

        private static void DrawMarker(OverlayRenderSystem.Buffer buffer, int id, float3 point, double age)
        {
            var (index, scale) = MarkerStyle(id);
            Color edge = index == 7 ? Color.white : Palette[index - 1];
            edge.a = 1f;
            Color wash = edge;
            wash.a = .15f;
            var border = new Color(.02f, .05f, .09f, .86f);
            var axis = new float2(0, 1);
            const OverlayRenderSystem.StyleFlags style = OverlayRenderSystem.StyleFlags.Projected;
            float wave = (float)(age % 1);
            float diameter = (40f + 36f * wave) * scale;
            buffer.DrawCircle(border, wash, 5f * scale, style, axis, point, 34f * scale);
            buffer.DrawCircle(edge, wash, 2.7f * scale, style, axis, point, 34f * scale);
            buffer.DrawCircle(edge, edge, scale, style, axis, point, 6f * scale);
            edge.a = 1 - wave;
            buffer.DrawCircle(edge, Color.clear, 2.2f * scale, style, axis, point, diameter);
        }

        internal void ProjectIndicators(List<MapIndicator> items)
        {
            if (_markers.Count == 0 && _remoteCursors.Count == 0) return;
            var camera = _camera.activeCamera;
            if (camera == null) return;
            float aspect = camera.aspect;
            var s = Mod.Instance.Settings;
            double now = Now;
            foreach (var pin in _markers)
            {
                if (now - pin.Value.created >= MarkerSeconds) continue;
                var point = camera.WorldToViewportPoint(pin.Value.position);
                if (!IndicatorMath.Project(point.x, point.y, point.z, aspect, s.ShowMarkerArrows,
                    out float x, out float y, out float angle, out bool outside)) continue;
                var (color, scale) = MarkerStyle(pin.Key);
                items.Add(new MapIndicator(pin.Key, outside ? "arrow" : "pin", x, y, angle, color, scale, ""));
            }

            if (_remoteCursors.Count == 0) return;
            foreach (var player in NetworkInterface.Instance.PlayerListJoined)
            {
                int id = player.PlayerId;
                if (!_remoteCursors.TryGetValue(id, out var cursor) || now - cursor.LastReceived > CursorExpireSeconds)
                    continue;
                var point = camera.WorldToViewportPoint(cursor.Position);
                if (!IndicatorMath.Project(point.x, point.y, point.z, aspect, false,
                    out float x, out float y, out _, out _)) continue;
                string label = string.IsNullOrWhiteSpace(cursor.Label) ? IndicatorMath.Clean(player.Username) : cursor.Label;
                items.Add(new MapIndicator(id, "cursor", x, y, 0,
                    IndicatorMath.ColorIndex(s.CursorLabelColor, id), IndicatorMath.Size(s.CursorLabelSize, 75, 150) * .01f,
                    !s.ShowCursorLabels ? "" : string.IsNullOrWhiteSpace(label) ? $"#{id}" : label));
            }
        }
    }
}
