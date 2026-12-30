using System;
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

        [Test]
        public void OptionalComponentMustMatchExactlyBeforeRegistering()
        {
            var codec = DetailScalePatches.Bind(typeof(ScaleComponent));
            var empty = new DetailScalePatches.ScaleBatch();
            empty.Store(1, 0, Entity.Null, new float3(2f));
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
                batch.Store(1, 0, Target, new float3(2f));
                batch.Store(1, 1, Target, scale);
                Assert.That(batch.Count, Is.Zero);
            }
        }

        [Test]
        public void DragSubmitsOnlyItsLastValueOnceAfterAQuietInterval()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            for (int i = 1; i <= 100; i++)
            {
                batch.Store(2, 10 * i, Target, new float3(i));
                Assert.That(batch.TryTake(2, 10 * i + 9, out _, out _), Is.False);
            }
            Assert.That(batch.Count, Is.EqualTo(1));
            Assert.That(batch.TryTake(2, 1119, out _, out _), Is.False);
            Assert.That(batch.TryTake(2, 1120, out var entity, out var scale), Is.True);
            Assert.That(entity, Is.EqualTo(Target));
            Assert.That(scale, Is.EqualTo(new float3(100f)));
            Assert.That(batch.TryTake(2, 1200, out _, out _), Is.False);
        }

        [Test]
        public void DifferentTargetsRetainTheirOwnValuesAndDoNotSurviveReconnect()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            var other = new Entity { Index = 18, Version = 2 };
            batch.Store(2, 0, Target, new float3(1f));
            batch.Store(2, 5, other, new float3(2f));
            batch.Store(2, 10, Target, new float3(3f));
            Assert.That(batch.TryTake(2, 130, out var first, out var scale), Is.True);
            Assert.That(first, Is.EqualTo(other));
            Assert.That(scale, Is.EqualTo(new float3(2f)));
            Assert.That(batch.TryTake(3, 140, out _, out _), Is.False);
            Assert.That(batch.Count, Is.Zero);
        }

        [Test]
        public void StalledWorldCannotAccumulateOrReplayAnUnboundedBacklog()
        {
            var batch = new DetailScalePatches.ScaleBatch();
            for (int i = 1; i <= 1000; i++)
                batch.Store(1, 0, new Entity { Index = i, Version = 1 }, new float3(2f));
            Assert.That(batch.Count, Is.EqualTo(64));
            Assert.That(batch.TryTake(1, 6000, out _, out _), Is.False);
            Assert.That(batch.Count, Is.EqualTo(63));
        }
    }
}
