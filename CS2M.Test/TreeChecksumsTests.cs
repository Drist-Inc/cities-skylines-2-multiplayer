using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class TreeChecksumsTests
    {
        [Test]
        public void RebindingDoesNotChangeThePublishedSnapshotUntilNextSample()
        {
            var sectors = new SectorTable();
            var trees = new TreeChecksums<int>(sectors);
            trees.Add(1, 128);
            trees.Add(2, 204681);
            sectors.Begin();
            sectors.Put(1, 17);
            sectors.Finish(4, 123);
            ulong old = sectors.Digest(0);
            ulong last = sectors.MaxPage;
            Assert.That(trees.Remove(1), Is.True);
            Assert.That(trees.Remove(2), Is.True);
            trees.Add(1, 1);
            Assert.That(sectors.Digest(0), Is.EqualTo(old));
            Assert.That(sectors.MaxPage, Is.EqualTo(last));
            Assert.That(sectors.WorldHash, Is.EqualTo(123UL));
            Assert.That(sectors.Revision, Is.EqualTo(4));
            sectors.Begin();
            Assert.That(sectors.Digest(0), Is.EqualTo(SectorPrecision.Mix(1)));
            Assert.That(sectors.Digest(last), Is.Zero);
            Assert.That(sectors.Values(0)[127], Is.Zero);
            Assert.That(sectors.MaxPage, Is.Zero);
            sectors.Put(128, 99);
            sectors.Begin();
            Assert.That(sectors.Digest(0), Is.EqualTo(SectorPrecision.Mix(1)));
            Assert.That(sectors.Values(0)[127], Is.Zero);
        }

        [Test]
        public void ReverseRemovalChecksEveryHandleOnceIncludingReusedEntityIndices()
        {
            var sectors = new SectorTable();
            var trees = new TreeChecksums<(int index, int version)>(sectors);
            trees.Reserve(10);
            for (int i = 0; i < 10; ++i) trees.Add((i, 1), (ulong)i + 1);
            trees.Checked(23);
            Assert.That(trees.NeedsCheck(23), Is.False);
            Assert.That(trees.NeedsCheck(24), Is.True);
            var visited = new HashSet<int>();
            for (int i = trees.Count - 1; i >= 0; --i)
            {
                var entity = trees[i];
                Assert.That(visited.Add(entity.index), Is.True);
                if (entity.index % 2 == 0) trees.Remove(entity);
            }
            Assert.That(visited, Has.Count.EqualTo(10));
            Assert.That(trees.Count, Is.EqualTo(5));
            Assert.That(trees.Remove((0, 1)), Is.False);
            trees.Add((0, 2), 80);
            Assert.That(trees.Contains((0, 1)), Is.False);
            Assert.That(trees.Contains((0, 2)), Is.True);
            sectors.Begin();
            Assert.That(sectors.Values(0)[0], Is.Zero);
            Assert.That(sectors.Values(0)[79], Is.EqualTo(SectorPrecision.Mix(80)));
            trees.Reset();
            Assert.That(trees.NeedsCheck(23), Is.True);
            Assert.That(trees.Count, Is.Zero);
            Assert.That(trees.Sum, Is.Zero);
            Assert.That(trees.Xor, Is.Zero);
            Assert.That(sectors.Digest(0), Is.Zero);
            Assert.That(sectors.Revision, Is.EqualTo(-1));
        }

        [Test]
        public void ManyEditsMatchFullRebuildIncludingMixedAndSparsePages()
        {
            var random = new Random(9301);
            var sectors = new SectorTable();
            var trees = new TreeChecksums<int>(sectors);
            var live = new Dictionary<int, ulong>();
            for (int sample = 0; sample < 40; ++sample)
            {
                for (int i = 0; i < 45; ++i)
                {
                    int handle = random.Next(480);
                    if (live.Remove(handle))
                    {
                        Assert.That(trees.Remove(handle), Is.True);
                        continue;
                    }
                    ulong id = (ulong)handle + 1 + (handle % 13 == 0 ? 204800UL : 0UL);
                    live.Add(handle, id);
                    trees.Add(handle, id);
                }
                sectors.Begin();
                var expected = new SectorTable();
                expected.Begin();
                ulong xor = 0, sum = 0;
                foreach (ulong id in live.Values)
                {
                    ulong hash = SectorPrecision.Mix(id);
                    xor ^= hash;
                    sum = unchecked(sum + hash);
                    expected.Put(id, hash);
                }
                ulong dynamicHash = SectorPrecision.Mix((ulong)sample);
                sectors.Put(512, dynamicHash);
                expected.Put(512, dynamicHash);
                Assert.That(trees.Count, Is.EqualTo(live.Count));
                Assert.That(trees.Sum, Is.EqualTo(sum));
                Assert.That(trees.Xor, Is.EqualTo(xor));
                Assert.That(sectors.MaxPage, Is.EqualTo(expected.MaxPage));
                foreach (ulong page in Enumerable.Range(0, 4).SelectMany(p => new[] { (ulong)p, 1600UL + (ulong)p }))
                {
                    Assert.That(sectors.Digest(page), Is.EqualTo(expected.Digest(page)));
                    Assert.That(sectors.Values(page), Is.EqualTo(expected.Values(page)));
                }
            }
        }
    }
}
