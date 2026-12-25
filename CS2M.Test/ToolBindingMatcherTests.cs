using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolBindingMatcherTests
    {
        private static EntityNetIdBinding Binding(string key, ulong id) =>
            new() { CanonicalKey = key, NetId = id };

        [Test]
        public void MatchesReorderedKeysWithoutFallingBackToPositionOrCase()
        {
            string[] local = { "Node|0", "Edge|5", "Node|10", "Block|20" };
            var bindings = new[]
            {
                Binding("Node|10", 101), Binding("edge|5", 102),
                Binding("Node|0", 103), Binding("Block|21", 104)
            };

            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EquivalentTo(new[] { (2, 101UL), (0, 103UL) }));
        }

        [Test]
        public void RejectsKeysRepeatedOnEitherSideAndKeepsUniqueMatches()
        {
            string[] local = { "a", "a", "a", "b", "c" };
            var bindings = new[] { Binding("a", 1), Binding("b", 2), Binding("c", 3), Binding("b", 4) };

            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EqualTo(new[] { (4, 3UL) }));
        }

        [Test]
        public void RejectsEveryOccurrenceOfARepeatedIdEvenIfOneKeyIsUnknown()
        {
            string[] local = { "a", "b", "c", "d" };
            var bindings = new[]
            {
                Binding("a", 10), Binding("b", 20), Binding("c", 10), Binding("d", 30), Binding("unknown", 20)
            };

            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EqualTo(new[] { (3, 30UL) }));
        }

        [Test]
        public void SkipsMissingKeysNullEntriesAndReservedId()
        {
            string[] local = { null, "", " ", "zero", "valid" };
            var bindings = new[]
            {
                null, Binding(null, 1), Binding("", 2), Binding(" ", 3), Binding("zero", 0), Binding("valid", 4)
            };

            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EqualTo(new[] { (4, 4UL) }));
            Assert.That(ToolBindingMatcher.Match(null, bindings), Is.Empty);
            Assert.That(ToolBindingMatcher.Match(local, null), Is.Empty);
        }
    }
}
