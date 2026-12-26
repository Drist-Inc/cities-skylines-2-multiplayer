using System.Collections.Generic;
using System.Linq;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class NetworkOrderTests
    {
        [Test]
        public void DifferentBufferOrdersChooseTheSameSurvivingEdgeAfterDemolition()
        {
            foreach (var ids in new[] { new ulong[] { 70, 5, 28 }, new ulong[] { 28, 70, 5 } })
            {
                var order = JunctionOrder.Plan(ids, new[] { 100f, 100f, 100f });
                var sorted = order.Select(i => ids[i]).ToArray();
                Assert.That(sorted, Is.EqualTo(new ulong[] { 5, 28, 70 }));
                Assert.That(sorted.First(id => id != 5), Is.EqualTo(28UL));
                Assert.That(JunctionOrder.Plan(sorted, new[] { 100f, 100f, 100f }), Is.Null);
            }
        }

        [Test]
        public void DistinctPrioritiesKeepTheirSlotsWhileTiesAreSorted()
        {
            var ids = new[] { 30UL, 11UL, 20UL, ulong.MaxValue, 1UL, 9UL };
            var order = JunctionOrder.Plan(ids, new[] { 1f, 2f, 1f, 3f, 1f, 2f });
            Assert.That(order, Is.EqualTo(new[] { 4, 5, 2, 3, 0, 1 }));
            Assert.That(JunctionOrder.Plan(new ulong[] { 11, 3 }, new[] { 2f, 1f }), Is.Null);
        }

        [Test]
        public void InvalidOrIncompleteJunctionsDoNotProduceAPartialOrder()
        {
            var ids = new ulong[] { 3, 2, 1 };
            Assert.That(JunctionOrder.Plan(ids, new[] { 1f, 1f }), Is.Null);
            Assert.That(JunctionOrder.Plan(ids, new[] { 1f, 1f, float.NaN }), Is.Null);
            Assert.That(JunctionOrder.Plan(new ulong[] { 3, 2, 0 }, new float[3]), Is.Null);
            Assert.That(JunctionOrder.Plan(new ulong[] { 3, 2, 3 }, new[] { 1f, 1f, 2f }), Is.Null);
        }

        [Test]
        public void NeighborhoodUsesShortestDistanceFromAnySeedAndStopsAfterTwoEdges()
        {
            var visited = new List<int>();
            JunctionOrder.Visit(new[] { 0, 2, 0 }, node =>
            {
                visited.Add(node);
                return new[] { node - 1, node + 1 };
            });
            Assert.That(visited, Is.EquivalentTo(new[] { -2, -1, 0, 1, 2, 3, 4 }));
        }

        [Test]
        public void UnsupportedJunctionsDoNotOpenAnotherBranch()
        {
            var visited = new List<int>();
            JunctionOrder.Visit(new[] { 0 }, node =>
            {
                visited.Add(node);
                return node == 1 ? null : new[] { node + 1 };
            });
            Assert.That(visited, Is.EqualTo(new[] { 0, 1 }));
        }
    }
}
