using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API;
using CS2M.Commands;
using CS2M.Mods;
using CS2M.Util;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    [NonParallelizable]
    public class IntegrationRegistrationTests
    {
        private const string Key = "sample.lamp.v1";
        private static bool _duplicate;

        public sealed class Partner : ModConnection, IEcsProperty
        {
            public IEcsRegistry Registry;
            public int Started, Stopped;
            public Partner()
            {
                Enabled = true;
                Name = "Localized name";
                ModClass = typeof(Partner);
                CommandAssemblies.Add(typeof(Partner).Assembly);
            }

            public override void RegisterProperties(IEcsRegistry registry)
            {
                Registry = registry;
                registry.Register(Key, this);
                if (_duplicate) registry.Register(Key, this);
            }

            public override void RegisterHandlers() => Started++;
            public override void UnregisterHandlers() => Stopped++;
            public bool IsValid(byte[] value) => value.Length == 1;
            public byte[] Read(EntityManager em, Entity target) => throw new NotSupportedException();
            public void Write(EntityManager em, Entity target, byte[] value) => throw new NotSupportedException();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LatePartnerRegistrationIsScopedAndFailureBlocksJoining(bool duplicate)
        {
            var support = new ModSupport();
            var wire = new CommandInternal(CommandModel.Build(Array.Empty<Assembly>()));
            var assemblies = new HashSet<Assembly> { typeof(Mod).Assembly };
            try
            {
                _duplicate = duplicate;
                support.BindConnections(assemblies, wire, null);
                support.SetHandlers(true, null);
                Assert.That(ModChanges.IsRegistered(Key), Is.False);
                support.BindConnections(new HashSet<Assembly>(assemblies) { typeof(Partner).Assembly }, wire, null);
                Assert.That(support.RequiredModsForSync.Any(PreconditionsUtil.IsUnavailable), Is.EqualTo(duplicate));
                Assert.That(ModChanges.IsRegistered(Key), Is.EqualTo(!duplicate));
                Assert.That(wire.WireCapabilities.Any(), Is.EqualTo(!duplicate));
                if (duplicate) return;

                var partner = support.ConnectedMods.OfType<Partner>().Single();
                Assert.That(support.RequiredModsForSync, Does.Contain("property/" + Key));
                Assert.That(support.RequiredModsForSync, Does.Not.Contain(partner.Name));
                Assert.Throws<InvalidOperationException>(() => partner.Registry.Register("sample.late", partner));
                support.SetHandlers(true, null);
                Assert.That(partner.Started, Is.EqualTo(1));
                support.BindConnections(assemblies, wire, null);
                Assert.That(partner.Stopped, Is.EqualTo(1));
                Assert.That(ModChanges.IsRegistered(Key), Is.False);
                Assert.That(wire.WireCapabilities, Is.Empty);
            }
            finally
            {
                _duplicate = false;
                support.ReleaseConnections(null);
            }
        }
    }
}
