using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.Commands.Data.Tools;
using CS2M.Mods;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    [NonParallelizable]
    public class EcsCaptureTests
    {
        private const string Schema = "example.palette.v1";
        private static readonly Entity A = new() { Index = 1, Version = 1 };
        private static readonly Entity B = new() { Index = 2, Version = 1 };

        private sealed class Palette : IEcsProperty
        {
            public readonly Dictionary<Entity, byte[]> Values = new() { [A] = new byte[] { 1 }, [B] = new byte[] { 2 } };
            public readonly List<Entity> Writes = new();
            public Action<Entity, byte[]> OnWrite;
            public bool IsValid(byte[] value) => value[0] != 255;
            byte[] IEcsProperty.Read(EntityManager em, Entity target) => Read(target);
            void IEcsProperty.Write(EntityManager em, Entity target, byte[] value) => Write(target, value);
            public byte[] Read(Entity target) => Values[target];
            public void Write(Entity target, byte[] value)
            {
                Assert.That(ModChanges.Applying && IgnoreHelper.Instance.IsIgnored(), Is.True);
                Writes.Add(target);
                if (OnWrite != null) OnWrite(target, value);
                else Values[target] = value;
            }
        }

        private static EntityNetIdBinding Identify(Entity target) =>
            new() { NetId = (ulong)target.Index, CanonicalKey = "object", Detail = "shape" };

        private static bool UnexpectedSubmit(IReadOnlyList<(Entity Target, byte[] Value)> changes) =>
            throw new AssertionException("Unexpected network submission");

        private static bool Capture(Palette codec, Entity[] targets, Action edit,
            Func<IReadOnlyList<(Entity Target, byte[] Value)>, bool> submit = null,
            Func<Entity, EntityNetIdBinding> identify = null) =>
            ModChanges.TryCaptureValues(targets, edit, codec.Read, codec.Write, codec.IsValid,
                identify ?? Identify, submit ?? UnexpectedSubmit);

        [TearDown]
        public void Clear()
        {
            ModChanges.Clear();
            Assert.That(ModChanges.Applying, Is.False);
            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);
        }

        [Test]
        public void ExternalCodecUsesSharedRegistryAndOnlyOwnerCanRemoveIt()
        {
            var codec = new Palette();
            Assert.That(ModChanges.RegisterExternal("Invalid", codec, ModPropertyTarget.Edge), Is.False);
            Assert.That(ModChanges.RegisterExternal(Schema, codec, ModPropertyTarget.District), Is.True);
            Assert.That(ModChanges.RegisterExternal(Schema, new Palette(), ModPropertyTarget.Edge), Is.False);
            Assert.That(ModChanges.UnregisterExternal(Schema, new Palette()), Is.False);
            Assert.That(ModChanges.RequiredSchemas, Does.Contain("District/" + Schema));
            Assert.That(ModChanges.UnregisterExternal(Schema, codec), Is.True);
            Assert.That(ModChanges.IsRegistered(Schema), Is.False);
            Assert.That(ModChanges.TryCapture(Schema, new[] { A }, () => Assert.Fail()), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RepeatedWritesFreezeOneFinalDeltaAndRestoreBeforeQueueing(bool accepted)
        {
            var codec = new Palette();
            var targets = new[] { A, B };
            byte[] buffer = codec.Values[A];
            int calls = 0;
            bool result = Capture(codec, targets, () =>
            {
                Assert.That(ModChanges.Applying && IgnoreHelper.Instance.IsIgnored(), Is.True);
                Assert.That(Capture(codec, targets, () => Assert.Fail()), Is.False);
                targets[0] = B;
                buffer[0] = 3;
                buffer[0] = 4;
            }, changes =>
            {
                calls++;
                Assert.That(ModChanges.Applying || IgnoreHelper.Instance.IsIgnored(), Is.False);
                Assert.That(codec.Values[A][0], Is.EqualTo(1));
                Assert.That(codec.Writes, Is.EqualTo(new[] { A }));
                Assert.That(changes, Has.Count.EqualTo(1));
                buffer[0] = 5;
                Assert.That(changes[0].Target, Is.EqualTo(A));
                Assert.That(changes[0].Value[0], Is.EqualTo(4));
                return accepted;
            });
            Assert.That(result, Is.EqualTo(accepted));
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void NoOpAndIgnoredCaptureDoNotSendOrRewrite()
        {
            var codec = new Palette();
            Assert.That(Capture(codec, new[] { A }, () =>
            {
                codec.Values[A][0] = 8;
                codec.Values[A][0] = 1;
                codec.Values[B][0] = 7; // An unrelated object is outside the selection.
            }), Is.True);
            Assert.That(codec.Values[B][0], Is.EqualTo(7));
            using (IgnoreHelper.Instance.Scope())
                Assert.That(Capture(codec, new[] { A }, () => Assert.Fail()), Is.False);
            Assert.That(codec.Writes, Is.Empty);
        }

        [Test]
        public void AsyncDelegateIsRejectedBeforeItCanChangeAnyValue()
        {
            var codec = new Palette();
            Assert.That(Capture(codec, new[] { A }, async () =>
            {
                codec.Values[A][0] = 8;
                await System.Threading.Tasks.Task.CompletedTask;
            }), Is.False);
            Assert.That(codec.Values[A][0], Is.EqualTo(1));
            Assert.That(codec.Writes, Is.Empty);
        }

        [Test]
        public void ReplayAndRollbackSuppressEchoAndRestoreTheCallersIgnoreScope()
        {
            var codec = new Palette();
            var writes = new List<byte>();
            void Write(int i, byte[] value)
            {
                writes.Add(value[0]);
                Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
                Assert.That(ModChanges.Applying, Is.True);
                Assert.That(Capture(codec, new[] { A }, () => Assert.Fail()), Is.False);
                Assert.That(ModChanges.ApplyValues(1, null, null, null, null), Is.EqualTo("Recursive mod edit"));
                codec.Values[A] = value;
                if (value[0] == 3) throw new InvalidOperationException();
            }
            Assert.Throws<InvalidOperationException>(() => ModChanges.ApplyValues(1, _ => new byte[] { 1 },
                _ => new byte[] { 3 }, _ => codec.Values[A], Write));
            Assert.That(writes, Is.EqualTo(new byte[] { 3, 1 }));
            Assert.That(codec.Values[A][0], Is.EqualTo(1));
            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);
            using (IgnoreHelper.Instance.Scope())
            {
                Assert.That(ModChanges.ApplyValues(1, _ => new byte[] { 1 }, _ => new byte[] { 2 },
                    _ => codec.Values[A], Write), Is.Null);
                Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
            }
        }

        [Test]
        public void ThrowingEditRollsBackAllTargetsInReverseOrder()
        {
            var codec = new Palette();
            Assert.Throws<InvalidOperationException>(() => Capture(codec, new[] { A, B }, () =>
            {
                codec.Values[A][0] = codec.Values[B][0] = 3;
                throw new InvalidOperationException();
            }));
            Assert.That(codec.Writes, Is.EqualTo(new[] { B, A }));
            Assert.That(codec.Values[A][0], Is.EqualTo(1));
            Assert.That(codec.Values[B][0], Is.EqualTo(2));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ThrowingOrSilentUndoFailureStillRestoresOtherTargets(bool throws)
        {
            var codec = new Palette();
            codec.OnWrite = (target, value) =>
            {
                if (target == A) codec.Values[target] = value;
                else if (throws) throw new InvalidOperationException();
            };
            Assert.Throws<AggregateException>(() => Capture(codec, new[] { A, B },
                () => codec.Values[A][0] = codec.Values[B][0] = 3));
            Assert.That(codec.Writes, Is.EqualTo(new[] { B, A }));
            Assert.That(codec.Values[A][0], Is.EqualTo(1));
        }

        [Test]
        public void BadOrAmbiguousSelectionAndInvalidBaselineNeverRunTheGesture()
        {
            var codec = new Palette();
            void Fail() => Assert.Fail();
            Assert.That(Capture(codec, null, Fail), Is.False);
            Assert.That(Capture(codec, Array.Empty<Entity>(), Fail), Is.False);
            Assert.That(Capture(codec, Enumerable.Repeat(A, 65).ToArray(), Fail), Is.False);
            Assert.That(Capture(codec, new[] { A, Entity.Null }, Fail), Is.False);
            Assert.That(Capture(codec, new[] { A, B }, Fail, identify: _ => Identify(A)), Is.False);
            Assert.That(Capture(codec, new[] { A, B }, Fail, identify: e => e == B ? null : Identify(e)), Is.False);
            codec.Values[B][0] = 255;
            Assert.That(Capture(codec, new[] { A, B }, Fail), Is.False);
            Assert.That(codec.Writes, Is.Empty);
        }

        [Test]
        public void ChangedIdentityOrInvalidResultRestoresWithoutSubmission()
        {
            var codec = new Palette();
            bool stale = false;
            Assert.That(Capture(codec, new[] { A }, () =>
            {
                stale = true;
                codec.Values[A][0] = 4;
            }, identify: e => Identify(stale ? B : e)), Is.False);
            Assert.That(codec.Values[A][0], Is.EqualTo(1));
            foreach (var invalid in new[] { null, Array.Empty<byte>(), new byte[4097], new byte[] { 255 } })
            {
                Assert.That(Capture(codec, new[] { A }, () => codec.Values[A] = invalid), Is.False);
                Assert.That(codec.Values[A][0], Is.EqualTo(1));
            }
        }

        [TestCase(512, true)]
        [TestCase(513, false)]
        public void SixtyFourKiBLimitIncludesBeforeAndAfter(int size, bool accepted)
        {
            var codec = new Palette();
            var targets = Enumerable.Range(1, 64).Select(i => new Entity { Index = i, Version = 1 }).ToArray();
            foreach (var target in targets) codec.Values[target] = new byte[size];
            Assert.That(Capture(codec, targets, () =>
            {
                foreach (var target in targets) codec.Values[target][0] = 1;
            }, changes => changes.Count == 64), Is.EqualTo(accepted));
            Assert.That(targets.Select(e => codec.Values[e][0]), Is.All.Zero);
        }
    }
}
