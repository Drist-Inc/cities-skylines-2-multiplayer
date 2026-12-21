using System.Collections.Generic;
using Game;
using Game.Prefabs;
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

        public override string ToString() => $"{TypeName}:{Name}";
    }

    /// <summary>
    ///     Resolves between local Prefab entities and deterministic NetPrefabKey values.
    /// </summary>
    public partial class PrefabTableSystem : GameSystemBase
    {
        private PrefabSystem _prefabSystem;
        private readonly Dictionary<string, Entity> _resolveCache = new();

        protected override void OnCreate()
        {
            base.OnCreate();
            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }

        public void ClearCache()
        {
            _resolveCache.Clear();
        }

        public bool TryGetPrefabKey(Entity prefabEntity, out NetPrefabKey key)
        {
            key = null;
            if (prefabEntity == Entity.Null || _prefabSystem == null)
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
            if (TryGetPrefabKey(prefabEntity, out NetPrefabKey key))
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

            string cacheKey = key.ToString();
            if (_resolveCache.TryGetValue(cacheKey, out Entity cached) && EntityManager.Exists(cached))
            {
                prefabEntity = cached;
                return true;
            }

            var prefabId = new PrefabID(key.TypeName, key.Name);
            if (_prefabSystem.TryGetPrefab(prefabId, out PrefabBase prefab) &&
                prefab != null &&
                _prefabSystem.TryGetEntity(prefab, out Entity resolved))
            {
                _resolveCache[cacheKey] = resolved;
                prefabEntity = resolved;
                return true;
            }

            return false;
        }
    }
}
