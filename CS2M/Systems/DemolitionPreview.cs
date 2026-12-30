using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Input;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    internal static class DemolitionPreviewFilter
    {
        internal static bool Visible(TempFlags flags, bool external) =>
            (flags & TempFlags.Delete) != 0 &&
            (flags & (TempFlags.Hidden | TempFlags.Cancel | TempFlags.Duplicate)) == 0 &&
            (!external || (flags & TempFlags.SubDetail) == 0);
    }

    public partial class ToolPreviewSystem : GameSystemBase
    {
        private EntityQuery _demolitionDefinitions;
        private EntityQuery _demolitionTemps;
        private ToolRaycastSystem _demolitionRaycast;
        private readonly HashSet<Entity> _demolitionTargets = new();

        private void CreateDemolitionQueries()
        {
            _demolitionDefinitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(),
                ComponentType.Exclude<Deleted>());
            _demolitionTemps = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            _demolitionRaycast = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
        }

        private void CaptureDemolition()
        {
            _demolitionTargets.Clear();
            if (_tools.activeTool == null || _tools.applyMode == ApplyMode.Apply || _preview.Full) return;
            bool external = ExternalTool(_tools.activeTool);
            if (external && !CanSampleMod(_tools.activeTool)) return;

            Entity hovered = Entity.Null;
            float3 hitPosition = default;
            if (!external && _tools.activeTool is BulldozeToolSystem)
            {
                var input = InputManager.instance;
                if (input == null || !input.controlOverWorld || input.mouseOverUI || input.hasInputFieldFocus ||
                    !input.mouseOnScreen || !UnityEngine.Application.isFocused) return;
                hovered = DemolitionHover(out hitPosition);
                // Bulldoze also uses Clear to rebuild a moving selection. Only a miss clears it outright.
                if (hovered == Entity.Null && _tools.applyMode == ApplyMode.Clear) return;
            }

            // Read the tool's explicit targets first, then any additional snapped deletions.
            // Scan read-only chunks so a large brush doesn't copy every temporary entity each sample.
            int before = _preview.Count;
            var hidden = GetComponentTypeHandle<Game.Tools.Hidden>(true);
            if (!_demolitionDefinitions.IsEmptyIgnoreFilter)
            {
                _demolitionDefinitions.CompleteDependency();
                var type = GetComponentTypeHandle<CreationDefinition>(true);
                var temporary = GetComponentTypeHandle<Temp>(true);
                using var chunks = _demolitionDefinitions.ToArchetypeChunkArray(Allocator.Temp);
                foreach (var chunk in chunks)
                {
                    if (external && (chunk.Has(ref hidden) || chunk.Has(ref temporary))) continue;
                    var definitions = chunk.GetNativeArray(ref type);
                    foreach (var def in definitions)
                    {
                        if ((def.m_Flags & CreationFlags.Delete) == 0 ||
                            (def.m_Flags & (CreationFlags.Hidden | CreationFlags.Duplicate |
                                            CreationFlags.Permanent)) != 0) continue;
                        AddDemolitionTarget(def.m_Original);
                        if (_preview.Full) return;
                    }
                }
            }

            if (!_demolitionTemps.IsEmptyIgnoreFilter)
            {
                _demolitionTemps.CompleteDependency();
                var type = GetComponentTypeHandle<Temp>(true);
                using var chunks = _demolitionTemps.ToArchetypeChunkArray(Allocator.Temp);
                foreach (var chunk in chunks)
                {
                    if (external && chunk.Has(ref hidden)) continue;
                    var temps = chunk.GetNativeArray(ref type);
                    foreach (var temp in temps)
                    {
                        if (!DemolitionPreviewFilter.Visible(temp.m_Flags, external)) continue;
                        AddDemolitionTarget(temp.m_Original);
                        if (_preview.Full) return;
                    }
                }
            }

            // The first raycast can precede the snapped tool output by a frame.
            if (_preview.Count != before || hovered == Entity.Null) return;
            AddDemolitionTarget(hovered);
            if (_preview.Count == before && math.all(math.isfinite(hitPosition)))
                _preview.Point(hitPosition, 2f, true);
        }

        private bool LiveDemolitionEntity(Entity entity) => entity != Entity.Null && entity.Index > 0 &&
            EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);

        private void AddDemolitionTarget(Entity original)
        {
            if (!LiveDemolitionEntity(original) || EntityManager.HasComponent<Temp>(original) ||
                !_demolitionTargets.Add(original)) return;
            _preview.AddTarget(EntityManager, original, true);
        }

        private Entity DemolitionHover(out float3 position)
        {
            position = default;
            if (!_demolitionRaycast.GetRaycastResult(out RaycastResult result) ||
                !LiveDemolitionEntity(result.m_Owner)) return Entity.Null;

            // Same owner/edge rule as BulldozeToolSystem.GetRaycastResult. Reuse the game's
            // completed raycast without changing its filters or issuing another ray.
            Entity target = result.m_Owner;
            Entity hit = result.m_Hit.m_HitEntity;
            if (EntityManager.HasComponent<Game.Net.Node>(target) && LiveDemolitionEntity(hit) &&
                EntityManager.HasComponent<Game.Net.Edge>(hit)) target = hit;
            if (EntityManager.HasComponent<Temp>(target))
            {
                Temp temp = EntityManager.GetComponentData<Temp>(target);
                if ((temp.m_Flags & (TempFlags.Hidden | TempFlags.Cancel | TempFlags.Duplicate)) != 0 ||
                    !LiveDemolitionEntity(temp.m_Original) || EntityManager.HasComponent<Temp>(temp.m_Original))
                    return Entity.Null;
                target = temp.m_Original;
            }
            position = result.m_Hit.m_HitPosition;
            return target;
        }
    }
}
