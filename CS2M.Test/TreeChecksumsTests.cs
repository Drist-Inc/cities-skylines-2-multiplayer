using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class TreeChecksumsTests
    {
        private const string Pine = "TreePrefab:Pine";
        private const string Oak = "TreePrefab:Oak";
        private static ulong Hash(ulong id) =>
            SectorPrecision.TreeFingerprint(id, SectorPrecision.PrefabHash(id % 3 == 0 ? Pine : Oak),
                (int)(id % 100) - 30.25f, (int)(id % 41) - 10.1f);

        private static SectorRecord Tree(ulong id, float x, float y, string prefab = Pine, params ulong[] links)
        {
            const float z = -824.2f;
            return new SectorRecord
            {
                Id = id, X = x, Y = y, Z = z, Detail = "rotation", Links = links,
                Key = ToolBindingMatcher.PositionKey("64|t0,10|" + prefab,
                    (int)Math.Round(x * 100f), (int)Math.Round(y * 100f), (int)Math.Round(z * 100f)),
                Fingerprint = SectorPrecision.TreeFingerprint(id, SectorPrecision.PrefabHash(prefab), x, z)
            };
        }

        [TestCase(2UL)]
        [TestCase(204681UL)]
        public void SwappedTreeIdsChangeTheWorldAndSectorHashesUntilThePermutationIsApplied(ulong other)
        {
            var sectors = new SectorTable();
            var trees = new TreeChecksums<int>(sectors);
            var host = new[] { Tree(1, 200, 17), Tree(other, -315, 18) };
            var local = new[] { Tree(1, -315, 22), Tree(other, 200, 15) };
            ulong Publish(SectorRecord[] rows)
            {
                for (int i = 0; i < rows.Length; ++i) trees.Add(i, rows[i].Id, rows[i].Fingerprint);
                sectors.Begin();
                return SectorPrecision.World(trees.Xor, trees.Sum, trees.Count);
            }
            ulong expected = Publish(host);
            ulong digest = sectors.Digest(0);
            trees.Remove(0);
            trees.Remove(1);
            Assert.That(Publish(local), Is.Not.EqualTo(expected));
            Assert.That(sectors.Digest(0), Is.Not.EqualTo(digest));
            var map = SectorPlan.Match(local, host);
            Assert.That(map, Is.EqualTo(new[] { 1, 0 }));
            for (int i = 0; i < map.Length; ++i)
            {
                Assert.That(SectorPrecision.MatchesTreeBinding(local[map[i]], host[i]), Is.True);
                Assert.That(SectorPrecision.MatchesTreeBinding(local[i], host[i]), Is.False);
                trees.Remove(map[i]);
            }
            for (int i = 0; i < map.Length; ++i)
            {
                var candidate = local[map[i]];
                trees.Add(map[i], host[i].Id, SectorPrecision.TreeFingerprint(host[i].Id,
                    SectorPrecision.PrefabHash(Pine), candidate.X, candidate.Z));
            }
            sectors.Begin();
            Assert.That(SectorPrecision.World(trees.Xor, trees.Sum, trees.Count), Is.EqualTo(expected));
            Assert.That(sectors.Digest(0), Is.EqualTo(digest));
        }

        [Test]
        public void TreeEvidenceIgnoresHeightAndSmallDriftButChecksSpeciesAndRoadOwnership()
        {
            var a = Tree(4, 101.049f, 20, Pine, 66, 73, 79);
            var b = Tree(4, 101.051f, 29, Pine, 66, 73, 79);
            Assert.That(Tree(4, 101.048f, 150).Fingerprint, Is.EqualTo(a.Fingerprint));
            Assert.That(Tree(4, 101.049f, 20, Oak).Fingerprint, Is.Not.EqualTo(a.Fingerprint));
            Assert.That(SectorPrecision.TreeFingerprint(4, SectorPrecision.PrefabHash(Pine), a.X, a.Z + 10),
                Is.Not.EqualTo(a.Fingerprint));
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo(SectorPrecision.Rounding));
            b.Links[0]++;
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo("bindings"));
            b.Links[0]--;
            b.Fingerprint++;
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo("unexplained-hash"));

            var host = Tree(9, a.X, 19, Pine, 66, 73, 79);
            Assert.That(host.Key, Is.Not.EqualTo(a.Key));
            Assert.That(SectorPrecision.BindingKey(host), Is.EqualTo(SectorPrecision.BindingKey(a)));
            Assert.That(SectorPrecision.MatchesTreeBinding(a, host), Is.True);
            host.Links[2]++;
            Assert.That(SectorPrecision.MatchesTreeBinding(a, host), Is.False);
            host.Links[2]--;
            host.Fingerprint++;
            Assert.That(SectorPrecision.MatchesTreeBinding(a, host), Is.False);
            host.Fingerprint--;
            host.X += 1;
            Assert.That(SectorPrecision.MatchesTreeBinding(a, host), Is.False);
        }

        [Test]
        public void RebindingDoesNotChangeThePublishedSnapshotUntilNextSample()
        {
            var sectors = new SectorTable();
            var trees = new TreeChecksums<int>(sectors);
            trees.Add(1, 128, Hash(128));
            trees.Add(2, 204681, Hash(204681));
            sectors.Begin();
            sectors.Put(1, 17);
            sectors.Finish(4, 123);
            ulong old = sectors.Digest(0);
            ulong last = sectors.MaxPage;
            Assert.That(trees.Remove(1), Is.True);
            Assert.That(trees.Remove(2), Is.True);
            trees.Add(1, 1, Hash(1));
            Assert.That(sectors.Digest(0), Is.EqualTo(old));
            Assert.That(sectors.MaxPage, Is.EqualTo(last));
            Assert.That(sectors.WorldHash, Is.EqualTo(123UL));
            Assert.That(sectors.Revision, Is.EqualTo(4));
            sectors.Begin();
            Assert.That(sectors.Digest(0), Is.EqualTo(Hash(1)));
            Assert.That(sectors.Digest(last), Is.Zero);
            Assert.That(sectors.Values(0)[127], Is.Zero);
            Assert.That(sectors.MaxPage, Is.Zero);
            sectors.Put(128, 99);
            sectors.Begin();
            Assert.That(sectors.Digest(0), Is.EqualTo(Hash(1)));
            Assert.That(sectors.Values(0)[127], Is.Zero);
        }

        [Test]
        public void ReverseRemovalChecksEveryHandleOnceIncludingReusedEntityIndices()
        {
            var sectors = new SectorTable();
            var trees = new TreeChecksums<(int index, int version)>(sectors);
            trees.Reserve(10);
            for (int i = 0; i < 10; ++i) trees.Add((i, 1), (ulong)i + 1, Hash((ulong)i + 1));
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
            trees.Add((0, 2), 80, Hash(80));
            Assert.That(trees.Contains((0, 1)), Is.False);
            Assert.That(trees.Contains((0, 2)), Is.True);
            sectors.Begin();
            Assert.That(sectors.Values(0)[0], Is.Zero);
            Assert.That(sectors.Values(0)[79], Is.EqualTo(Hash(80)));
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
                    trees.Add(handle, id, Hash(id));
                }
                sectors.Begin();
                var expected = new SectorTable();
                expected.Begin();
                ulong xor = 0, sum = 0;
                foreach (ulong id in live.Values)
                {
                    ulong hash = Hash(id);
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
