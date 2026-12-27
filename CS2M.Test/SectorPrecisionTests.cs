using System;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class SectorPrecisionTests
    {
        private const string Prefab = "RoadPrefab:Small Road Asymmetric";

        private static SectorRecord Edge(ulong id, float x)
        {
            var row = new SectorRecord
            {
                Id = id, X = x, Y = 891.5f, Z = 122.1f, Detail = "same-context",
                Key = ToolBindingMatcher.PositionKey("2|e8,0|" + Prefab, (int)Math.Round(x * 100f), 89150, 12210),
                Links = new ulong[] { 70, 72 },
                Curve = new[] { 899.4f, 891.5f, 122.1f, 902f, 891.5f, 122.1f,
                    905f, 891.5f, 122.1f, 907.4f, 891.5f, 122.1f }
            };
            row.Fingerprint = SectorPrecision.Fingerprint(row, Prefab);
            return row;
        }

        private static ulong World(params SectorRecord[] rows)
        {
            ulong xor = 0, sum = 0;
            foreach (var row in rows)
            {
                xor ^= row.Fingerprint;
                sum = unchecked(sum + row.Fingerprint);
            }
            return SectorPrecision.World(xor, sum, rows.Length);
        }

        private static void Sample(SectorTable table, params SectorRecord[] rows)
        {
            table.Begin();
            foreach (var row in rows) table.Put(row.Id, row.Fingerprint);
            table.Finish(4, World(rows));
        }

        [Test]
        public void RoundingNeedsTwoIndependentSurveysAndDoesNotRewriteTheTable()
        {
            var local = new[] { Edge(202866, 903.441f) };
            var host = new[] { Edge(202866, 903.451f) };
            var same = Edge(4, 94f);
            var table = new SectorTable();
            var agreement = new SectorAgreement();
            ulong target = World(same, host[0]);
            Sample(table, same, local[0]);
            Assert.That(local[0].Key, Is.Not.EqualTo(host[0].Key));
            Assert.That(local[0].Fingerprint, Is.Not.EqualTo(host[0].Fingerprint));
            Assert.That(agreement.Verify(table, 4, 2, target, local, host, true), Is.True);
            Assert.That(agreement.Verify(table, 4, 2, target, local, host, true), Is.True);
            Assert.That(agreement.Confirmed, Is.False);
            Sample(table, same, local[0]);
            Assert.That(agreement.Verify(table, 4, 2, target, local, host, true), Is.True);
            Assert.That(agreement.Current(table, 4, 2, target), Is.True);
            Assert.That(table.WorldHash, Is.EqualTo(World(same, local[0])));
            ulong offset = local[0].Id - 1;
            Assert.That(table.Values(offset / SectorTable.Width)[offset % SectorTable.Width], Is.EqualTo(local[0].Fingerprint));
        }

        [Test]
        public void TwoRoundingSurveysReleaseTheBlockedConstructionRevision()
        {
            var local = new[] { Edge(202866, 903.441f) };
            var host = new[] { Edge(202866, 903.451f) };
            var table = new SectorTable();
            var agreement = new SectorAgreement();
            var stream = new ConstructionReceiver();
            stream.Reset(2);
            stream.Accept(3);
            stream.Complete(3, ConstructionReceiver.IncompleteBindings);
            stream.Accept(4);
            stream.Complete(4);

            Sample(table, local);
            Assert.That(agreement.Verify(table, 4, 1, World(host), local, host, true), Is.True);
            Assert.That(agreement.ConfirmBindings(stream), Is.False);
            Assert.That(stream.AppliedThrough, Is.EqualTo(2));

            Sample(table, local);
            Assert.That(agreement.Verify(table, 4, 1, World(host), local, host, true), Is.True);
            Assert.That(agreement.ConfirmBindings(stream), Is.True);
            Assert.That(stream.AppliedThrough, Is.EqualTo(4));
            Assert.That(stream.FailedRevision, Is.Zero);
            Assert.That(agreement.ConfirmBindings(stream), Is.False);
        }

        [TestCase("rejected")]
        [TestCase("pending")]
        [TestCase("gap")]
        [TestCase("newer")]
        [TestCase("changed")]
        public void RoundingCannotClearUnverifiedConstruction(string scenario)
        {
            var local = new[] { Edge(202866, 903.441f) };
            var host = new[] { Edge(202866, 903.451f) };
            var table = new SectorTable();
            var agreement = new SectorAgreement();
            var stream = new ConstructionReceiver();
            stream.Reset(2);
            stream.Accept(3);
            stream.Complete(3, ConstructionReceiver.IncompleteBindings);
            stream.Accept(4);
            if (scenario != "pending") stream.Complete(4, scenario == "rejected" ? "Rejected edit" : null);

            for (int i = 0; i < 2; ++i)
            {
                Sample(table, local);
                Assert.That(agreement.Verify(table, 4, 1, World(host), local, host, true), Is.True);
            }
            Assert.That(agreement.Confirmed, Is.True);
            if (scenario == "gap") stream.Observe(5);
            if (scenario == "newer")
            {
                stream.Accept(5);
                stream.Complete(5);
            }
            if (scenario == "changed") Sample(table, Edge(202866, 905f));
            Assert.That(agreement.ConfirmBindings(stream), Is.False);
            Assert.That(stream.FailedRevision, Is.EqualTo(3));
            Assert.That(stream.AppliedThrough, Is.EqualTo(2));
        }

        [Test]
        public void JunctionNeedsEveryOrderedEndpointEvenWithMatchingContext()
        {
            SectorRecord Node(float x)
            {
                var row = Edge(70, x);
                row.Key = ToolBindingMatcher.PositionKey("1||" + Prefab, (int)Math.Round(x * 100f), 89150, 12210);
                row.Links = new ulong[] { 105, 70, 72, 106, 73, 70 };
                row.Curve = null;
                row.Fingerprint = SectorPrecision.Fingerprint(row, Prefab);
                return row;
            }
            var a = Node(903.441f);
            var b = Node(903.451f);
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo(SectorPrecision.Rounding));
            b.Links[4]++;
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo("bindings"));
            a.Links = b.Links = Array.Empty<ulong>();
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo("unverified-node"));
        }

        [Test]
        public void ControlPointCanCrossQuantizationBoundaryWithoutChangingCenter()
        {
            var a = Edge(1, 903.441f);
            var b = Edge(1, 903.441f);
            a.Curve[0] = 899.449f;
            b.Curve[0] = 899.451f;
            a.Fingerprint = SectorPrecision.Fingerprint(a, Prefab);
            b.Fingerprint = SectorPrecision.Fingerprint(b, Prefab);
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo(SectorPrecision.Rounding));
            b.Curve[0] += 0.1f;
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo("curve"));
        }

        [Test]
        public void PartialSecondSurveyCannotConfirmAnEarlierCandidate()
        {
            var a = new[] { Edge(1, 903.441f) };
            var b = new[] { Edge(1, 903.451f) };
            var table = new SectorTable();
            var agreement = new SectorAgreement();
            Sample(table, a);
            Assert.That(agreement.Verify(table, 4, 1, World(b), a, b, true), Is.True);
            Sample(table, a);
            Assert.That(agreement.Verify(table, 4, 1, World(b), a, b, false), Is.False);
            Sample(table, a);
            Assert.That(agreement.Verify(table, 4, 1, World(b), a, b, true), Is.True);
            Assert.That(agreement.Confirmed, Is.False);
        }

        [TestCase("local")]
        [TestCase("host")]
        [TestCase("revision")]
        [TestCase("count")]
        public void AnySnapshotChangeRevokesConfirmation(string change)
        {
            var a = new[] { Edge(7, 903.441f) };
            var b = new[] { Edge(7, 903.451f) };
            var table = new SectorTable();
            var agreement = new SectorAgreement();
            for (int i = 0; i < 2; i++)
            {
                Sample(table, a);
                Assert.That(agreement.Verify(table, 4, 1, World(b), a, b, true), Is.True);
            }
            Assert.That(agreement.Confirmed, Is.True);
            if (change == "local") Sample(table, Edge(7, 903.6f));
            Assert.That(agreement.Current(table, change == "revision" ? 5 : 4, change == "count" ? 2 : 1,
                change == "host" ? World(b) + 1 : World(b)), Is.False);
            Assert.That(agreement.Confirmed, Is.False);
        }

        [Test]
        public void OmittedOrDuplicatedDifferencesCannotExplainTheWorld()
        {
            var a = new[] { Edge(1, 903.441f), Edge(202866, 903.441f) };
            var b = new[] { Edge(1, 903.451f), Edge(202866, 903.451f) };
            var table = new SectorTable();
            Sample(table, a);
            ulong target = World(b);
            Assert.That(table.Explains(4, 2, target, a, b, true), Is.True);
            Assert.That(table.Explains(4, 2, target, a, b, false), Is.False);
            Assert.That(table.Explains(4, 2, target, new[] { a[0] }, new[] { b[0] }, true), Is.False);
            Assert.That(table.Explains(4, 2, target, new[] { a[0], a[0] }, new[] { b[0], b[0] }, true), Is.False);
            Assert.That(table.Explains(4, 2, target + 1, a, b, true), Is.False);
            Assert.That(table.Explains(4, 3, target, a, b, true), Is.False);
            Assert.That(table.Explains(5, 2, target, a, b, true), Is.False);
        }

        [TestCase("prefab")]
        [TestCase("shape")]
        [TestCase("context")]
        [TestCase("bindings")]
        [TestCase("unverified-links")]
        [TestCase("unverified-edge")]
        [TestCase("curve")]
        [TestCase("invalid-curve")]
        [TestCase("position")]
        [TestCase("invalid-key")]
        [TestCase("unexplained-hash")]
        [TestCase("missing-host")]
        public void SameLocationIsNotProofOfIdentity(string reason)
        {
            var a = Edge(1, 903.441f);
            var b = Edge(1, 903.451f);
            switch (reason)
            {
                case "prefab": b.Key = b.Key.Replace(Prefab, "RoadPrefab:Other"); break;
                case "shape": b.Key = b.Key.Replace("e8,0", "e9,0"); break;
                case "context": b.Detail = "different"; break;
                case "bindings": Array.Reverse(b.Links); break;
                case "unverified-links": b.Links = null; break;
                case "unverified-edge": b.Curve = null; break;
                case "curve": b.Curve[4] += 0.03f; break;
                case "invalid-curve": b.Curve[4] = float.NaN; break;
                case "position": b = Edge(1, 903.463f); break;
                case "invalid-key": b.X = 903.459f; break;
                case "unexplained-hash": b.Fingerprint++; break;
                case "missing-host": b.Fingerprint = 0; break;
            }
            Assert.That(SectorPrecision.Classify(a, b), Is.EqualTo(reason));
        }
    }
}
