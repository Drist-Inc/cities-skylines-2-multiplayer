using Colossal.Mathematics;
using Game.Prefabs;
using Game.Rendering;
using Unity.Mathematics;
using UnityEngine;

namespace CS2M.Systems
{
    public partial class PlayerCursorSystem
    {
        private readonly HistoryPulse _historyPulse = new();
        private bool _lotResolved;
        private float2 _lotSize;

        internal void HighlightHistory(ConstructionEvent row)
        {
            _historyPulse.Show(row, Now);
            _lotResolved = false;
        }

        // Resolve just the authored lot size once on the render tick. Never look for a
        // replacement entity at these coordinates: this could be an old demolition.
        private float2 HistoryLot(ConstructionEvent row)
        {
            if (row.LotName == null) return default;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabs == null || !prefabs.TryGetPrefab(new PrefabID(row.LotType, row.LotName), out PrefabBase prefab) ||
                prefab is not BuildingPrefab building || building.m_LotWidth is < 1 or > 256 ||
                building.m_LotDepth is < 1 or > 256) return default;
            return new float2(building.m_LotWidth, building.m_LotDepth) * BuildingPreviewStream.CellSize;
        }

        private void DrawHistoryPulse(OverlayRenderSystem.Buffer buffer, float opacity, float wave)
        {
            var row = _historyPulse.Row;
            if (!_lotResolved)
            {
                _lotSize = HistoryLot(row);
                _lotResolved = true;
            }

            // Project onto the map even for buried pipes. The camera and history
            // retain the original elevation. All overlay data stays on this client.
            const OverlayRenderSystem.StyleFlags style = OverlayRenderSystem.StyleFlags.Projected;
            var center = new float3(row.X, row.Y, row.Z);
            var edge = row.Demolition ? new Color(1f, .43f, .12f, opacity) : new Color(.15f, .96f, 1f, opacity);
            var halo = edge;
            halo.a *= .18f;
            var wash = edge;
            wash.a *= .065f;
            float diameter = math.clamp(math.cmax(_lotSize) + 10f, 24f, 160f) + 8f * wave;
            var axis = new float2(0, 1);
            buffer.DrawCircle(halo, wash, 4f, style, axis, center, diameter + 4f);
            buffer.DrawCircle(edge, wash, 1.1f, style, axis, center, diameter);
            buffer.DrawCircle(edge, halo, .7f, style, axis, center, 4f + 2f * wave);
            if (_lotSize.x > 0)
            {
                float3 half = new float3(math.sin(row.LotYaw), 0f, math.cos(row.LotYaw)) * (_lotSize.y * .5f);
                buffer.DrawLine(edge, halo, .9f, style, new Line3.Segment(center - half, center + half),
                    _lotSize.x, float2.zero);
            }

            foreach (var stroke in row.Strokes)
            {
                if (stroke.Curved)
                {
                    var curve = new Bezier4x3(stroke.A, stroke.B, stroke.C, stroke.D);
                    buffer.DrawCurve(halo, halo, .5f, style, curve, 5f + 2f * wave);
                    buffer.DrawCurve(edge, edge, .3f, style, curve, 1.6f);
                }
                else
                {
                    var line = new Line3.Segment(stroke.A, stroke.D);
                    buffer.DrawLine(halo, halo, .5f, style, line, 4f + wave, float2.zero);
                    buffer.DrawLine(edge, edge, .3f, style, line, 1.2f, float2.zero);
                }
            }
        }
    }
}
