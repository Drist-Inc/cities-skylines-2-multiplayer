using System;
using System.Collections.Generic;
using CS2M.API;

namespace CS2M.Mods
{
    // One declaration window per integration. A failed or unloaded integration
    // releases only its own schemas, never another provider's or a built-in's.
    internal sealed class EcsRegistry : IEcsRegistry, IDisposable
    {
        private readonly Dictionary<string, IEcsProperty> _owned = new(StringComparer.Ordinal);
        private bool _declaring;

        internal static EcsRegistry Bind(ModConnection connection)
        {
            var registry = new EcsRegistry { _declaring = true };
            try
            {
                connection.RegisterProperties(registry);
                return registry;
            }
            catch
            {
                registry.Dispose();
                throw;
            }
            finally { registry._declaring = false; }
        }

        public void Register(string schema, IEcsProperty property, EcsTarget target = EcsTarget.StaticObject)
        {
            if (!_declaring) throw new InvalidOperationException("Register properties only during registration.");
            var kind = target switch
            {
                EcsTarget.StaticObject => ModPropertyTarget.StaticObject,
                EcsTarget.District => ModPropertyTarget.District,
                EcsTarget.Edge => ModPropertyTarget.Edge,
                _ => throw new ArgumentOutOfRangeException(nameof(target))
            };
            if (!ModChanges.RegisterExternal(schema, property, kind))
                throw new InvalidOperationException($"Invalid or duplicate property schema: {schema}");
            _owned.Add(schema, property);
        }

        public void Dispose()
        {
            foreach (var item in _owned) ModChanges.UnregisterExternal(item.Key, item.Value);
            _owned.Clear();
        }
    }
}
