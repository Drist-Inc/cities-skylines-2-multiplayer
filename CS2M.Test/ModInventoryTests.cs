using System;
using System.Linq;
using CS2M.Mods;
using NUnit.Framework;

// Only the CLR entry point name is used. No game manager or installed mod is needed.
namespace I18NEverywhere
{
    internal sealed class I18NEverywhere { }
}

namespace CS2M.Test
{
    public class ModInventoryTests
    {
        private sealed class Roads { }
        private sealed class Services { }

        [Test]
        public void RequiredIncludesUnknownActiveModsWithoutAnApiConnection()
        {
            var mods = new (bool, Type)[]
            {
                (true, typeof(Mod)), (true, null), (false, typeof(Services)),
                (true, typeof(I18NEverywhere.I18NEverywhere)), (true, typeof(Roads))
            };
            var required = ModInventory.RequiredNames(mods);
            Assert.That(required, Is.EqualTo(new[] { $"CS2M.Test ({typeof(Roads).FullName})" }));
            var visible = ModInventory.Visible(mods).ToArray();
            Assert.That(visible.Select(m => m.Entry), Is.EqualTo(new[] { typeof(I18NEverywhere.I18NEverywhere), typeof(Roads) }));
            Assert.That(visible.Select(m => m.ClientSide), Is.EqualTo(new[] { true, false }));
        }

        [Test]
        public void RepeatedInstancesAndLoadOrderDoNotChangeTheList()
        {
            var mods = new[] { (true, typeof(Services)), (true, typeof(Roads)), (true, typeof(Services)) };
            var required = ModInventory.RequiredNames(mods);
            Assert.That(required, Has.Count.EqualTo(2));
            Assert.That(required, Is.EqualTo(ModInventory.RequiredNames(mods.Reverse())));
            Assert.That(required, Is.EqualTo(required.OrderBy(s => s, StringComparer.Ordinal)));
        }

        [Test]
        public void CommonEntryPointHasAShortNameWithoutLosingOtherIdentities()
        {
            Assert.That(ModInventory.Identifier("Traffic", "Traffic.Mod"), Is.EqualTo("Traffic"));
            string another = ModInventory.Identifier("Traffic", "Tools.Mod");
            Assert.That(another, Is.EqualTo("Traffic (Tools.Mod)"));
            Assert.That(another, Is.Not.EqualTo(ModInventory.Identifier("Services", "Tools.Mod")));
        }

        [Test]
        public void TypeNamesDoNotExposeGenericAssemblyVersionDetails()
        {
            string name = ModInventory.RequiredNames(new[] { (true, typeof(Tuple<Roads>)) }).Single();
            Assert.That(name, Does.Contain("System.Tuple`1"));
            Assert.That(name, Does.Not.Contain("Version="));
            Assert.That(name, Does.Not.Contain("PublicKeyToken="));
        }

        [TestCase(@"C:\Users\Alice\Traffic.dll", "Traffic.Mod")]
        [TestCase("Traffic", "/home/Alice/Traffic")]
        [TestCase("Traffic", "Traffic.Mod, Version=1.2.3.4")]
        [TestCase("Traffic", "Alice\nTraffic.Mod")]
        public void UnusualMetadataIsNeverSentAsAPathOrDropped(string assembly, string entry)
        {
            var identifier = ModInventory.Identifier(assembly, entry);
            Assert.That(identifier, Does.Match(@"^Mod \[[0-9A-F]{64}\]$"));
            Assert.That(identifier, Is.EqualTo(ModInventory.Identifier(assembly, entry)));
            Assert.That(identifier, Is.Not.EqualTo(ModInventory.Identifier(assembly, entry + "x")));
        }
    }
}
