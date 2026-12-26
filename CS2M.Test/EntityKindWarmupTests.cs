using CS2M.Systems;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class EntityKindWarmupTests
    {
        private static Entity Handle(int i) => new Entity { Index = i, Version = i + 1 };

        [Test]
        public void PreservesVersionsAcrossPagesAndMidScanAppends()
        {
            var pending = new EntityKindWarmup();
            for (int i = 1; i <= 2030; i++) pending.Add(Handle(i));
            for (int i = 1; i <= 1025; i++) Assert.That(pending.Take(), Is.EqualTo(Handle(i)));
            for (int i = 2031; i <= 3400; i++) pending.Add(Handle(i));
            for (int i = 1026; i <= 3400; i++) Assert.That(pending.Take(), Is.EqualTo(Handle(i)));
            Assert.That(pending.Count, Is.Zero);
            pending.Add(Handle(42));
            Assert.That(pending.Take(), Is.EqualTo(Handle(42)));
        }

        [Test]
        public void OneSlicePerRenderedFrameAndNewWorldDropsPendingWork()
        {
            var pending = new EntityKindWarmup();
            Assert.That(pending.BeginFrame(100), Is.False);
            pending.Add(Handle(2));
            Assert.That(pending.BeginFrame(100), Is.True);
            Assert.That(pending.BeginFrame(100), Is.False);
            Assert.That(pending.BeginFrame(101), Is.True);
            pending.Reset();
            Assert.That(pending.Count, Is.Zero);
            pending.Add(Handle(3));
            Assert.That(pending.BeginFrame(101), Is.True);
            Assert.That(pending.Take(), Is.EqualTo(Handle(3)));
        }

        [Test]
        public void LimitsPendingWorkWithoutDependingOnIdRange()
        {
            var pending = new EntityKindWarmup();
            for (int i = 0; i < EntityKindWarmup.Limit + 5; i++) pending.Add(Handle(i));
            Assert.That(pending.Count, Is.EqualTo(EntityKindWarmup.Limit));
            Assert.That(pending.Take(), Is.EqualTo(Handle(0)));
            pending.Reset();
            Assert.That(pending.Count, Is.Zero);
        }
    }
}
