extern alias UnityCore;
using System;
using System.Collections.Generic;
using CS2M.Mods;
using Game.Areas;
using NUnit.Framework;
using Unity.Entities;
using Color32 = UnityCore::UnityEngine.Color32;
using Patch = CS2M.Injections.DistrictColorPatches;

namespace CS2M.Test
{
    public class DistrictColorTests
    {
        private struct MockColor : IComponentData
        {
            public Color32 m_Area, m_Name;
            public MockColor(Color32 area, Color32 name) { m_Area = area; m_Name = name; }
            internal static bool Store(EntityManager manager, Entity target, MockColor value) => true;
        }

        private sealed class MockNames
        {
            internal void MarkDirty(AreaType type) { }
        }

        private static readonly Entity District = new() { Index = 42, Version = 1 };
        private static readonly Color32 Blue = new(0, 64, 255, 255);
        private static readonly Color32 Black = new(0, 0, 0, 255);

        [Test]
        public void EncodesOpaqueBlackAndAbsentOverridesDifferently()
        {
            var codec = Patch.Bind(typeof(MockColor), typeof(MockNames));
            var pair = Patch.Encode(Blue, Black);
            Assert.That(pair, Is.EqualTo(new byte[] { 0, 64, 255, 255, 0, 0, 0, 255 }));
            Assert.That(codec.IsValid(pair), Is.True);
            Assert.That(codec.IsValid(new byte[8]), Is.True);
            Assert.That(codec.IsValid(null), Is.False);
            Assert.That(codec.IsValid(new byte[9]), Is.False);
            pair[7] = 127;
            Assert.That(codec.IsValid(pair), Is.False);
            pair[7] = 255;
            pair[3] = 0;
            Assert.That(codec.IsValid(pair), Is.False);
            Assert.Throws<NotSupportedException>(() => Patch.Bind(typeof(MockColor), typeof(object)));
        }

        [Test]
        public void CoalescesBothSlidersBeforeSendingOneDistrict()
        {
            var batch = new Patch.ColorBatch();
            var original = new byte[8];
            var sent = new List<(Entity Target, byte[] Value)>();
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> changes) { sent.AddRange(changes); return true; }
            batch.Store(1, 0, District, original, false, Black);
            batch.Store(1, 10, District, original, true, Black);
            batch.Store(1, 40, District, original, false, Blue);
            batch.Flush(1, 139, _ => original, Submit);
            Assert.That(sent, Is.Empty);
            batch.Flush(1, 140, _ => original, Submit);
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Target, Is.EqualTo(District));
            Assert.That(sent[0].Value, Is.EqualTo(Patch.Encode(Blue, Black)));
            Assert.That(original, Is.EqualTo(new byte[8]));
        }

        [Test]
        public void ResetBeforeFirstCommitCancelsThePendingColorOnly()
        {
            var batch = new Patch.ColorBatch();
            var original = new byte[8];
            batch.Store(1, 0, District, original, false, Black);
            batch.Store(1, 0, District, original, true, Blue);
            batch.Reset(1, 25, true);
            byte[] request = null;
            batch.Flush(1, 125, _ => original, changes => { request = changes[0].Value; return true; });
            Assert.That(request, Is.EqualTo(Patch.Encode(Black, default)));
            batch.Reset(1, 150, false);
            byte[] reset = null;
            batch.Flush(1, 250, _ => request, changes => { reset = changes[0].Value; return true; });
            Assert.That(reset, Is.EqualTo(original));
        }

        [Test]
        public void PreservesConcurrentNameAndDropsConflictingArea()
        {
            var batch = new Patch.ColorBatch();
            var other = new Entity { Index = 43, Version = 1 };
            foreach (var target in new[] { District, other })
                batch.Store(1, 0, target, new byte[8], false, Blue);
            var sent = new List<(Entity Target, byte[] Value)>();
            batch.Flush(1, 100, entity => entity == District ? Patch.Encode(default, Black) : Patch.Encode(Black, default),
                changes => { sent.AddRange(changes); return true; });
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Target, Is.EqualTo(District));
            Assert.That(sent[0].Value, Is.EqualTo(Patch.Encode(Blue, Black)));
        }

        [Test]
        public void PendingResetDoesNotEraseAnotherPlayersColor()
        {
            var batch = new Patch.ColorBatch();
            batch.Store(1, 0, District, new byte[8], false, Blue);
            batch.Flush(1, 100, _ => new byte[8], _ => true);
            batch.Reset(1, 125, false);
            batch.Flush(1, 225, _ => Patch.Encode(Black, default), _ => throw new Exception("Conflicting reset"));
            Assert.That(batch.Empty, Is.True);
        }

        [Test]
        public void InvalidAndExpiredValuesCannotReachTheHost()
        {
            var batch = new Patch.ColorBatch();
            Assert.That(batch.Store(1, 0, District, new byte[7], true, Blue), Is.False);
            Assert.That(batch.Store(1, 0, District, new byte[8], false, new Color32(1, 2, 3, 0)), Is.False);
            Assert.That(batch.Empty, Is.True);
            batch.Store(1, 0, District, new byte[8], false, Blue);
            batch.Flush(1, 15101, _ => throw new Exception("Expired target"), _ => false);
            Assert.That(batch.Empty, Is.True);
        }

        [Test]
        public void NoRetryAfterRejectionAndNoReplayAcrossSessions()
        {
            var batch = new Patch.ColorBatch();
            int submits = 0;
            bool Reject(IReadOnlyList<(Entity Target, byte[] Value)> changes) { submits++; return false; }
            batch.Store(1, 0, District, new byte[8], true, Blue);
            Assert.That(batch.Flush(1, 100, _ => new byte[8], Reject), Is.False);
            batch.Flush(1, 150, _ => new byte[8], Reject);
            batch.Store(1, 151, District, new byte[8], false, Black);
            batch.Flush(2, 300, _ => new byte[8], Reject);
            Assert.That(submits, Is.EqualTo(1));
            Assert.That(batch.Empty, Is.True);
        }

        [Test]
        public void BoundsTheColorBatchAndSkipsMissingTargets()
        {
            var batch = new Patch.ColorBatch();
            for (int i = 1; i <= ModChanges.MaxItems + 2; i++)
                batch.Store(1, 0, new Entity { Index = i }, new byte[8], false, Black);
            var counts = new List<int>();
            byte[] Read(Entity target) => target.Index == 1 ? null : new byte[8];
            bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> changes) { counts.Add(changes.Count); return true; }
            batch.Flush(1, 100, Read, Submit);
            batch.Flush(1, 101, Read, Submit);
            Assert.That(counts.Count, Is.EqualTo(2));
            Assert.That(counts[0] + counts[1], Is.EqualTo(ModChanges.MaxItems + 1));
            Assert.That(counts, Is.All.LessThanOrEqualTo(ModChanges.MaxItems));
        }
    }
}
