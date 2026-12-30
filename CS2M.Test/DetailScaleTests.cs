using System;
using System.Collections.Generic;
using CS2M.Injections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Test
{
    public class DetailScaleTests
    {
        private struct ScaleComponent : IComponentData
        {
            public float3 m_Scale;
            public ScaleComponent(float3 value) => m_Scale = value;
        }

        private struct ExtendedComponent : IComponentData
        {
            public float3 m_Scale;
            public int Flags;
            public ExtendedComponent(float3 value) { m_Scale = value; Flags = 0; }
        }

        private static readonly Entity Target = new() { Index = 17, Version = 2 };

        private static byte[] Scale(float value) => DetailScalePatches.Encode(new float3(value));

        [Test]
        public void OptionalComponentMustMatchExactlyBeforeRegistering()
        {
            var codec = DetailScalePatches.Bind(typeof(ScaleComponent));
            var empty = new DetailScalePatches.ScaleBatch();
            empty.Store(1, 0, Entity.Null, Scale(1), new float3(2f));
            Assert.That(empty.Count, Is.Zero);
            Assert.That(codec.IsValid(DetailScalePatches.Encode(new float3(.001f, 1f, 100f))), Is.True);
            Assert.That(codec.IsValid(null), Is.False);
            Assert.That(codec.IsValid(new byte[11]), Is.False);
            Assert.That(codec.IsValid(new byte[13]), Is.False);
            Assert.Throws<NotSupportedException>(() => DetailScalePatches.Bind(typeof(ExtendedComponent)));
            Assert.Throws<NotSupportedException>(() => DetailScalePatches.Bind(typeof(float3)));
        }

        [Test]
        public void ScaleUsesThreeLittleEndianSinglesAndOnlyExactUnitResets()
        {
            var scale = new float3(1f, .5f, 2f);
            var bytes = DetailScalePatches.Encode(scale);
            Assert.That(bytes, Is.EqualTo(new byte[] { 0, 0, 128, 63, 0, 0, 0, 63, 0, 0, 0, 64 }));
            Assert.That(DetailScalePatches.TryDecode(bytes, out var decoded), Is.True);
            Assert.That(decoded, Is.EqualTo(scale));
            Assert.That(DetailScalePatches.IsUnit(new float3(1f)), Is.True);
            Assert.That(DetailScalePatches.IsUnit(new float3(1f, 1.00001f, 1f)), Is.False);
        }

        [TestCase(0f)]
        [TestCase(-1f)]
        [TestCase(.00099f)]
        [TestCase(100.01f)]
        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        public void RejectsInvalidAxisInEitherDirection(float invalid)
        {
            var codec = DetailScalePatches.Bind(typeof(ScaleComponent));
            var batch = new DetailScalePatches.ScaleBatch();
            for (int i = 0; i < 3; i++)
            {
                var scale = new float3(1f);
                scale[i] = invalid;
                Assert.That(codec.IsValid(DetailScalePatches.Encode(scale)), Is.False);
                batch.Store(1, 0, Target, Scale(1), new float3(2f));
                batch.Store(1, 1, Target, Scale(1), scale);
                Assert.That(batch.Count, Is.Zero);
            }
        }

        [Test]
        public void DragSubmitsOnlyItsLastValueOnceAfterAQuietInterval()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            var sent = new List<(Entity Target, byte[] Value)>();
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> changes) { sent.AddRange(changes); return true; }
            for (int i = 1; i <= 100; i++)
            {
                batch.Store(2, 10 * i, Target, Scale(1), new float3(i));
                batch.Flush(2, 10 * i + 9, _ => Scale(1), Submit);
            }
            Assert.That(batch.Count, Is.EqualTo(1));
            batch.Flush(2, 1119, _ => Scale(1), Submit);
            Assert.That(sent, Is.Empty);
            batch.Flush(2, 1120, _ => Scale(1), Submit);
            batch.Flush(2, 1200, _ => Scale(1), Submit);
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Target, Is.EqualTo(Target));
            Assert.That(sent[0].Value, Is.EqualTo(Scale(100)));
        }

        [Test]
        public void DifferentTargetsRetainTheirOwnValuesAndDoNotSurviveReconnect()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            var other = new Entity { Index = 18, Version = 2 };
            batch.Store(2, 0, Target, Scale(1), new float3(1f));
            batch.Store(2, 5, other, Scale(1), new float3(2f));
            batch.Store(2, 10, Target, Scale(1), new float3(3f));
            var sent = new List<(Entity Target, byte[] Value)>();
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> changes) { sent.AddRange(changes); return true; }
            batch.Flush(2, 125, _ => Scale(1), Submit);
            Assert.That(batch.Count, Is.EqualTo(1));
            batch.Flush(3, 140, _ => Scale(1), Submit);
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Target, Is.EqualTo(other));
            Assert.That(sent[0].Value, Is.EqualTo(Scale(2)));
            Assert.That(batch.Empty, Is.True);
        }

        [Test]
        public void StalledWorldCannotAccumulateOrReplayAnUnboundedBacklog()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            for (int i = 1; i <= 1000; i++)
                batch.Store(1, 0, new Entity { Index = i, Version = 1 }, Scale(1), new float3(2f));
            Assert.That(batch.Count, Is.EqualTo(64));
            batch.Flush(1, 6000, _ => throw new Exception("Stale target"), _ => false);
            Assert.That(batch.Empty, Is.True);
        }

        [Test]
        public void FirstScaleIsFrozenEvenWhenAnotherPlayerChangesItDuringTheDrag()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            var initial = Scale(1);
            batch.Store(2, 0, Target, initial, new float3(2f));
            Scale(3).CopyTo(initial, 0);
            batch.Store(2, 100, Target, initial, new float3(4f));
            var other = new Entity { Index = 18, Version = 2 };
            batch.Store(2, 100, other, Scale(2), new float3(4f));
            var sent = new List<(Entity Target, byte[] Value)>();
            batch.Flush(2, 220, e => e == Target ? Scale(3) : Scale(2), changes =>
            {
                sent.AddRange(changes);
                return true;
            });
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Target, Is.EqualTo(other));
            Assert.That(sent[0].Value, Is.EqualTo(Scale(4)));
        }

        [TestCase(true, 2f, 1)]
        [TestCase(true, 3f, 0)]
        [TestCase(true, 1f, 0)]
        [TestCase(false, 2f, 0)]
        public void FollowUpRequiresBothReceiptAndMatchingState(bool confirmed, float actual, int expected)
        {
            var batch = new DetailScalePatches.ScaleBatch();
            batch.Store(1, 0, Target, Scale(1), new float3(2));
            batch.Flush(1, 120, _ => Scale(1), _ => true);
            batch.Store(1, 125, Target, Scale(1), new float3(4));
            var sent = new List<(Entity Target, byte[] Value)>();
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> changes) { sent.AddRange(changes); return true; }
            batch.Flush(1, 150, _ => Scale(actual), Submit, confirmed);
            batch.Flush(1, 245, _ => Scale(actual), Submit);
            Assert.That(sent.Count, Is.EqualTo(expected));
            if (expected > 0) Assert.That(sent[0].Value, Is.EqualTo(Scale(4)));
        }

        [Test]
        public void NoSubmissionForResetToOriginalMissingOrInvalidTarget()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            batch.Store(1, 0, Target, Scale(1), new float3(2f));
            batch.Store(1, 10, Target, Scale(1), new float3(1f));
            batch.Flush(1, 130, _ => Scale(1), _ => throw new Exception("Unexpected submit"));
            Assert.That(batch.Empty, Is.True);
            foreach (var current in new[] { null, Scale(float.NaN), new byte[11] })
            {
                batch.Store(1, 0, Target, Scale(1), new float3(2f));
                batch.Flush(1, 130, _ => current, _ => throw new Exception("Unexpected submit"));
                Assert.That(batch.Empty, Is.True);
            }
        }
    }
}
