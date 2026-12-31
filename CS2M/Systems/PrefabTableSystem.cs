using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace CS2M.Systems
{
    /// <summary>
    ///     Serializable, machine-independent identifier for a Cities: Skylines II prefab.
    /// </summary>
    public class NetPrefabKey
    {
        public string TypeName { get; set; }
        public string Name { get; set; }

        public NetPrefabKey()
        {
        }

        public NetPrefabKey(string typeName, string name)
        {
            TypeName = typeName;
            Name = name;
        }

        public bool IsValid => !string.IsNullOrEmpty(TypeName) && !string.IsNullOrEmpty(Name);

        // A named built-in can shadow a mod asset whose PrefabID also has a
        // hash. Send the short key only if replay selects the exact source.
        internal bool ConfirmSource(Entity source, Entity resolved, out NetPrefabKey key)
        {
            key = IsValid && source != Entity.Null && source == resolved ? this : null;
            return key != null;
        }

        public override string ToString() => $"{TypeName}:{Name}";
    }

    // PrefabID may include an asset hash that is not present in the network key.
    // Never choose between two assets that have the same type and name.
    internal sealed class PrefabFallbackIndex
    {
        private readonly Dictionary<(string type, string name), Entity> _entries = new();

        public void Add(string type, string name, Entity entity)
        {
            if (entity == Entity.Null || string.IsNullOrEmpty(type) || string.IsNullOrEmpty(name)) return;
            var key = (type, name);
            if (_entries.TryGetValue(key, out Entity previous) && previous != entity)
                _entries[key] = Entity.Null;
            else
                _entries[key] = entity;
        }

        public bool TryResolve(NetPrefabKey key, out Entity entity) =>
            _entries.TryGetValue((key.TypeName, key.Name), out entity) && entity != Entity.Null;
    }

    /// <summary>
    ///     Resolves between local Prefab entities and deterministic NetPrefabKey values.
    /// </summary>
    public partial class PrefabTableSystem : GameSystemBase
    {
        private PrefabSystem _prefabSystem;
        private readonly Dictionary<(string type, string name), Entity> _resolveCache = new();
        private EntityQuery _prefabQuery;
        private PrefabFallbackIndex _fallback;
        private int _fallbackVersion;

        protected override void OnCreate()
        {
            base.OnCreate();
            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            _prefabQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
                Options = EntityQueryOptions.IncludePrefab | EntityQueryOptions.IgnoreComponentEnabledState
            });
            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }

        public void ClearCache()
        {
            _resolveCache.Clear();
            _fallback = null;
        }

        public bool TryGetPrefabKey(Entity prefabEntity, out NetPrefabKey key)
        {
            key = null;
            return TryReadPrefabKey(prefabEntity, out var candidate) &&
                TryResolvePrefab(candidate, out var resolved) &&
                candidate.ConfirmSource(prefabEntity, resolved, out key);
        }

        private bool TryReadPrefabKey(Entity prefabEntity, out NetPrefabKey key)
        {
            key = null;
            if (_prefabSystem == null || !IsLivePrefab(prefabEntity))
            {
                return false;
            }

            if (_prefabSystem.TryGetPrefab(prefabEntity, out PrefabBase prefab) && prefab != null)
            {
                key = new NetPrefabKey(prefab.GetType().Name, prefab.name);
                return true;
            }

            return false;
        }

        public string GetPrefabDebugName(Entity prefabEntity)
        {
            if (TryReadPrefabKey(prefabEntity, out NetPrefabKey key))
            {
                return key.ToString();
            }

            return string.Empty;
        }

        public bool TryResolvePrefab(NetPrefabKey key, out Entity prefabEntity)
        {
            prefabEntity = Entity.Null;
            if (key == null || !key.IsValid || _prefabSystem == null)
            {
                return false;
            }

            var cacheKey = (key.TypeName, key.Name);
            if (_resolveCache.TryGetValue(cacheKey, out Entity cached))
            {
                if (IsLivePrefab(cached))
                {
                    prefabEntity = cached;
                    return true;
                }

                _resolveCache.Remove(cacheKey);
            }

            var prefabId = new PrefabID(key.TypeName, key.Name);
            if (_prefabSystem.TryGetPrefab(prefabId, out PrefabBase prefab) &&
                prefab != null &&
                _prefabSystem.TryGetEntity(prefab, out Entity resolved) && IsLivePrefab(resolved))
            {
                _resolveCache[cacheKey] = resolved;
                prefabEntity = resolved;
                return true;
            }

            // Only scan after an exact lookup fails. Adding or removing a prefab
            // (including marking it Deleted) can change a formerly unique match.
            int version = EntityManager.GetComponentOrderVersion<PrefabData>();
            if (_fallback == null || version != _fallbackVersion)
            {
                var index = new PrefabFallbackIndex();
                using var candidates = _prefabQuery.ToEntityArray(Allocator.Temp);
                foreach (Entity candidate in candidates)
                {
                    if (_prefabSystem.TryGetPrefab(candidate, out PrefabBase asset) && asset != null)
                        index.Add(asset.GetType().Name, asset.name, candidate);
                }

                _fallback = index;
                _fallbackVersion = version;
            }

            if (!_fallback.TryResolve(key, out Entity match) || !IsLivePrefab(match)) return false;
            prefabEntity = match;
            return true;
        }

        private bool IsLivePrefab(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) &&
            EntityManager.HasComponent<PrefabData>(entity) && !EntityManager.HasComponent<Deleted>(entity);
    }
}
