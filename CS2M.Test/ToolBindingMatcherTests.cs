using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolBindingMatcherTests
    {
        private static EntityNetIdBinding Binding(string key, ulong id) =>
            new() { CanonicalKey = key, NetId = id };

        private static string Position(int x, int y = 0, int z = 0) =>
            ToolBindingMatcher.PositionKey("Node|Road:Two-Lane|North|5", x, y, z);

        [TestCase(73, 2)]
        [TestCase(418, 18)]
        public void CoincidentChildrenUseStableDetailsRatherThanLocalOrder(int total, int overlapping)
        {
            // Simulate repeated children with the same base key and distinct asset slots.
            var host = Enumerable.Range(0, total).Select(i => (entity: i, key: Position(i < overlapping ? 0 : i * 100))).ToList();
            var guest = host.AsEnumerable().Reverse().Select(item => (entity: item.entity + total, item.key)).ToList();
            var inspected = new List<int>();
            ToolBindingMatcher.RefineDuplicates(host, i => { inspected.Add(i); return $"slot-{i}"; });
            ToolBindingMatcher.RefineDuplicates(guest, i => $"slot-{i - total}");
            Assert.That(inspected, Has.Count.EqualTo(overlapping));
            var matches = ToolBindingMatcher.Match(guest.Select(c => c.key).ToArray(),
                host.Select(c => Binding(c.key, (ulong)(c.entity + 1))).ToArray()).ToArray();
            Assert.That(matches, Has.Length.EqualTo(total));
            foreach (var (index, id) in matches)
                Assert.That(guest[index].entity - total, Is.EqualTo((int)id - 1));
        }

        [Test]
        public void RetryDropsStaleCollisionDetailsOnlyForExactHostKeys()
        {
            var local = new List<(int entity, string key)>
            {
                (0, Position(0)), (1, Position(0)), (2, Position(0)), (3, Position(300))
            };
            ToolBindingMatcher.RefineDuplicates(local, i => $"slot-{i}");
            var host = new[]
            {
                Binding(Position(100), 11), Binding(Position(0), 12),
                Binding(ToolBindingMatcher.WithDetail(Position(200), "slot-2"), 13), Binding(Position(300), 14)
            };
            var matches = ToolBindingMatcher.Match(local.Select(i => i.key).ToArray(), host);
            Assert.That(matches, Is.EqualTo(new[] { (3, 14UL) }));

            var settled = new[] { Position(0), Position(100), Position(201), null };
            ToolBindingMatcher.RefreshUnbound(local, host, i => settled[i], i => $"slot-{i}");
            Assert.That(local[3].key, Is.EqualTo(Position(300)));
            Assert.That(ToolBindingMatcher.Match(local.Select(i => i.key).ToArray(), host),
                Is.EquivalentTo(new[] { (1, 11UL), (0, 12UL), (2, 13UL), (3, 14UL) }));
        }

        [Test]
        public void RetryDoesNotResolveAStillAmbiguousCollisionByOrder()
        {
            var local = new List<(int entity, string key)> { (0, Position(0)), (1, Position(0)) };
            ToolBindingMatcher.RefineDuplicates(local, i => $"slot-{i}");
            var host = new[] { Binding(Position(0), 11), Binding(Position(100), 12) };
            ToolBindingMatcher.RefreshUnbound(local, host, _ => Position(0), i => $"slot-{i}");
            Assert.That(ToolBindingMatcher.Match(local.Select(i => i.key).ToArray(), host), Is.Empty);
        }

        [Test]
        public void EqualChildrenRemainAmbiguousAndBackgroundDiscoveryRejectsApproximateMatches()
        {
            var local = new List<(int entity, string key)> { (100, Position(8)), (101, Position(8)) };
            ToolBindingMatcher.RefineDuplicates(local, _ => "same owner");
            string key = ToolBindingMatcher.WithDetail(Position(8), "same owner");
            Assert.That(ToolBindingMatcher.Match(local.Select(i => i.key).ToArray(),
                new[] { Binding(key, 1), Binding(key, 2) }), Is.Empty);
            var other = ToolBindingMatcher.WithDetail(Position(9), "same owner");
            Assert.That(ToolBindingMatcher.Match(new[] { other }, new[] { Binding(key, 1) }, exactOnly: true), Is.Empty);
            Assert.That(ToolBindingMatcher.Match(new[] { key }, new[] { Binding(key, 1) }, exactOnly: true),
                Is.EqualTo(new[] { (0, 1UL) }));
        }

        [Test]
        public void Matches39ExactAnd18ShiftedObjectsInReverseOrder()
        {
            var local = new string[57];
            var bindings = new EntityNetIdBinding[local.Length];
            for (int i = 0; i < local.Length; i++)
            {
                int x = (i - 45) * 100;
                local[i] = Position(x, -25, -101);
                string key = i < 39 ? local[i] : Position(x + 15, 25, -81);
                bindings[local.Length - 1 - i] = Binding(key, (ulong)(1000 + i));
            }

            var matches = ToolBindingMatcher.Match(local, bindings).ToArray();
            Assert.That(matches, Is.EquivalentTo(Enumerable.Range(0, 57).Select(i => (i, (ulong)(1000 + i)))));
            Assert.That(matches.Take(39).All(pair => pair.localIndex < 39), Is.True);
        }

        [Test]
        public void ExactMatchesResolveBeforeNearbyCandidates()
        {
            string[] local = { Position(0), Position(10) };
            var bindings = new[] { Binding(Position(5), 1), Binding(Position(0), 2) };
            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EqualTo(new[] { (0, 2UL), (1, 1UL) }));
        }

        [Test]
        public void RequiresMatchingIdentityAndExplicitPositionFormat()
        {
            string otherType = ToolBindingMatcher.PositionKey("Edge|Road:Two-Lane|North|5", 0, 0, 0);
            string otherGeometry = ToolBindingMatcher.PositionKey("Node|Road:Two-Lane|North|6", 0, 0, 0);
            string[] local = { Position(0), "Node|0|0|0" };
            var bindings = new[] { Binding(otherType, 1), Binding(otherGeometry, 2), Binding("Node|1|0|0", 3) };
            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.Empty);
            Assert.That(ToolBindingMatcher.Equivalent("old|key", "old|key"), Is.True);
            Assert.That(ToolBindingMatcher.Equivalent("Node|0|0|0", "Node|1|0|0"), Is.False);
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), otherType), Is.False);
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), otherGeometry), Is.False);
        }

        [Test]
        public void HorizontalDistanceIsRadialAndVerticalLimitIsSeparate()
        {
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), Position(-15, -50, 20)), Is.True);
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), Position(25, 50)), Is.True);
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), Position(25, 0, 1)), Is.False);
            Assert.That(ToolBindingMatcher.Equivalent(Position(0), Position(0, 51)), Is.False);
            Assert.That(ToolBindingMatcher.Equivalent(Position(int.MinValue), Position(int.MaxValue)), Is.False);
        }

        [Test]
        public void RejectsMultipleNeighborsInEitherDirectionEvenWhenOneIsCloser()
        {
            string[] local = { Position(0), Position(100), Position(120) };
            var bindings = new[] { Binding(Position(1), 1), Binding(Position(-20), 2), Binding(Position(101), 3) };
            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.Empty);
        }

        [Test]
        public void NearbyMatchesCannotBypassDuplicateKeysOrIds()
        {
            string[] local = { Position(0), Position(0), Position(100), Position(200), Position(300), Position(400) };
            var bindings = new[]
            {
                Binding(Position(1), 1),
                Binding(Position(101), 2), Binding(Position(101), 3),
                Binding(Position(201), 4), Binding(Position(301), 4),
                Binding(Position(401), 5)
            };
            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.EqualTo(new[] { (5, 5UL) }));
        }

        [Test]
        public void DuplicateNeighborsDoNotMakeADifferentCandidateUnique()
        {
            string[] local = { Position(0), Position(10), Position(10), Position(100) };
            var bindings = new[]
            {
                Binding(Position(1), 1), Binding(Position(101), 2), Binding(Position(110), 3), Binding(Position(110), 4)
            };
            Assert.That(ToolBindingMatcher.Match(local, bindings), Is.Empty);
        }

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
