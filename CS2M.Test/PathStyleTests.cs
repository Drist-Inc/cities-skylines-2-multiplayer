extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Mods;
using ModAssembly::HarmonyLib;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class PathStyleTests
    {
        private struct StairStyle : IComponentData
        {
            public int Value, Finishes, Decorations;
        }

        private struct StairGroup : IComponentData
        {
            public long Id;
            public StairGroup(long id) => Id = id;
        }

        private const long Group = 0x4123456789abcdef;

#if NET472
        [Test]
        public void HookRedirectsOnlyAnUnambiguousStyleWriteWithTheSameStackSignature()
        {
            var setter = typeof(EntityManager).GetMethods().Single(m => m.Name == "SetComponentData" &&
                m.IsGenericMethod && m.GetParameters()[0].ParameterType == typeof(Entity));
            var getter = typeof(EntityManager).GetMethods().Single(m => m.Name == "GetComponentData" &&
                m.IsGenericMethod && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Entity));
            var group = setter.MakeGenericMethod(typeof(StairGroup));
            CodeInstruction Write() => new(OpCodes.Call, setter.MakeGenericMethod(typeof(StairStyle)));
            var code = new[] { Write(), new CodeInstruction(OpCodes.Call, group),
                new CodeInstruction(OpCodes.Call, getter.MakeGenericMethod(typeof(StairStyle))) };
            var output = PathStylePatches.RouteWrites(code, typeof(StairStyle)).ToArray();
            var hook = (MethodInfo)output[0].operand;
            Assert.That(hook.IsStatic, Is.True);
            Assert.That(hook.ReturnType, Is.EqualTo(typeof(void)));
            Assert.That(hook.GetParameters().Select(p => p.ParameterType),
                Is.EqualTo(new[] { typeof(EntityManager).MakeByRefType(), typeof(Entity), typeof(StairStyle) }));
            Assert.That(output[1].operand, Is.EqualTo(group));
            var preview = (MethodInfo)output[2].operand;
            Assert.That(preview.IsStatic, Is.True);
            Assert.That(preview.ReturnType, Is.EqualTo(typeof(StairStyle)));
            Assert.Throws<NotSupportedException>(() => PathStylePatches.RouteWrites(output, typeof(StairStyle)).ToArray());
            Assert.Throws<NotSupportedException>(() => PathStylePatches.RouteWrites(new[] { Write(), Write() },
                typeof(StairStyle)).ToArray());
        }
#endif

        [TestCase(0)]
        [TestCase(2)]
        public void FollowUpWaitsForReceiptEvenWhenItRestoresTheVisibleStyle(int finalStyle)
        {
            var queue = new PathStylePatches.StyleQueue();
            var edge = new Entity { Index = 17, Version = 2 };
            var live = State();
            var writes = new List<byte[]>();
            bool Store(int style) => queue.Store(1, new() { [edge] = State(style) }, _ => live);
            bool Flush(bool busy, bool confirmed) => queue.Flush(1, busy, confirmed, _ => live, batch =>
            {
                writes.Add(batch.Single().Value);
                return true;
            });
            Assert.That(Store(1), Is.True);
            Assert.That(Flush(false, false), Is.True);
            Assert.That(Store(3), Is.True);
            Assert.That(Store(finalStyle), Is.True);
            Assert.That(Flush(true, false), Is.True);
            Assert.That(queue.Project(edge), Is.EqualTo(State(finalStyle)));
            Assert.That(writes.Count, Is.EqualTo(1));
            live = State(1);
            Assert.That(Flush(false, true), Is.True);
            Assert.That(writes, Is.EqualTo(new[] { State(1), State(finalStyle) }));
            live = State(finalStyle);
            Assert.That(Flush(false, true), Is.True);
            Assert.That(queue.Empty, Is.True);
            Assert.That(writes.Count, Is.EqualTo(2));
        }

        [TestCase(false, false)]
        [TestCase(true, true)]
        public void RejectionOrConcurrentRegroupDropsTheWholeFollowUp(bool confirmed, bool regroup)
        {
            var queue = new PathStylePatches.StyleQueue();
            var first = new Entity { Index = 1, Version = 1 };
            var second = new Entity { Index = 2, Version = 1 };
            Assert.That(queue.Store(1, new() { [first] = State(1) }, _ => State()), Is.True);
            Assert.That(queue.Flush(1, false, false, _ => State(), _ => true), Is.True);
            Assert.That(queue.Store(1, new() { [first] = State(2), [second] = State(2) }, _ => State()), Is.True);
            byte[] Read(Entity target) => target == first ? State(1) : State(group: regroup ? Group : 0);
            int count = 0;
            Assert.That(queue.Flush(1, false, confirmed, Read, _ => ++count > 0), Is.False);
            Assert.That(queue.Flush(1, false, true, Read, _ => ++count > 0), Is.True);
            Assert.That(count, Is.Zero);
            Assert.That(queue.Empty, Is.True);
        }

        [Test]
        public void RejoiningDiscardsSentAndQueuedStylesEvenIfTheSameEntityIsReused()
        {
            var queue = new PathStylePatches.StyleQueue();
            var edge = new Entity { Index = 1, Version = 1 };
            Assert.That(queue.Store(1, new() { [edge] = State(1) }, _ => State()), Is.True);
            Assert.That(queue.Flush(1, false, false, _ => State(), _ => true), Is.True);
            Assert.That(queue.Store(1, new() { [edge] = State(2) }, _ => State()), Is.True);
            Assert.That(queue.Flush(2, false, true, _ => State(1), _ => throw new InvalidOperationException()), Is.True);
            Assert.That(queue.Project(edge), Is.Null);
            Assert.That(queue.Empty, Is.True);
        }

        private static byte[] State(int value = 0, int finishes = 0, int decorations = 0, long group = 0)
        {
            var bytes = new byte[20];
            PathStylePatches.Put(bytes, 0, value);
            PathStylePatches.Put(bytes, 4, finishes);
            PathStylePatches.Put(bytes, 8, decorations);
            PathStylePatches.Put(bytes, 12, group, 8);
            return bytes;
        }

        [Test]
        public void TypedCodecChangesOnlyStyleFieldsWhenEditingAGroup()
        {
            var codec = PathStylePatches.Bind(typeof(StairStyle), typeof(StairGroup));
            var value = State(group: Group);
            codec.WriteStyle(value, new StairStyle { Value = 1, Finishes = 0x010203, Decorations = 0x040500 });
            Assert.That(value, Is.EqualTo(new byte[]
            {
                1, 0, 0, 0, 3, 2, 1, 0, 0, 5, 4, 0, 239, 205, 171, 137, 103, 69, 35, 65
            }));
            Assert.That(codec.IsValid(value), Is.True);
            Assert.That(codec.IsValid(State()), Is.True);
            Assert.That(codec.IsValid(null), Is.False);
            Assert.That(codec.IsValid(new byte[19]), Is.False);
            Assert.That(codec.IsValid(new byte[21]), Is.False);
            Assert.Throws<NotSupportedException>(() => PathStylePatches.Bind(typeof(StairGroup), typeof(StairStyle)));
        }

        [Test]
        public void WidthShiftSpacingAndTextureUpperBoundsAreInclusive()
        {
            int width = (12 ^ 2) << 9;
            int spacing = 19 << 13;
            int mode = 2 << 27;
            int support = (1 << 8) | (1 << 4);
            int side = 2 << 18;
            int decor = (160 << 10) | (2 << 18) | (2 << 20);
            foreach (int shift in new[] { -14, 14 })
            {
                int value = width | spacing | mode | support | side | ((shift & 31) << 20);
                Assert.That(PathStylePatches.Valid(State(value, 0x0fa0a0a0, decor, Group)), Is.True);
            }
        }

        [TestCase(1 << 26)] // Save-file extension marker.
        [TestCase(1 << 29)] // Legacy decorations stored in the style.
        [TestCase(3 << 27)]
        [TestCase((13 ^ 2) << 9)]
        [TestCase(20 << 13)]
        [TestCase((1 << 8) | (2 << 4))]
        [TestCase(3 << 18)]
        [TestCase(5 << 20)]
        [TestCase(27 << 20)]
        public void DisallowsStylesThatTheNativeLoaderWouldRewrite(int value) =>
            Assert.That(PathStylePatches.Valid(State(value)), Is.False);

        [Test]
        public void RejectsReservedDataAndInvalidTextureOrGroupIds()
        {
            foreach (int finishes in new[] { 161, 161 << 8, 161 << 16, 1 << 28, -1 })
                Assert.That(PathStylePatches.Valid(State(finishes: finishes)), Is.False);
            foreach (int decor in new[] { 128, 161 << 10, 3 << 18, 3 << 20, -1 })
                Assert.That(PathStylePatches.Valid(State(decorations: decor)), Is.False);
            Assert.That(PathStylePatches.Valid(State(group: -1)), Is.False);
            Assert.That(PathStylePatches.Valid(State(group: 42)), Is.False);
            Assert.That(PathStylePatches.Valid(State(group: BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0))), Is.True);
        }

        [Test]
        public void RegroupOnOneEdgeCancelsTheEntireConnectedStyleEditBeforeWriting()
        {
            var actions = new List<SerializedToolDefinition>();
            for (ulong id = 1; id <= 2; id++)
                actions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    Property = new PropertyChange
                    {
                        Schema = PathStylePatches.Schema,
                        Before = State(group: Group),
                        After = State(1, group: Group)
                    }
                });
            int writes = 0;
            var rejection = ModChanges.ApplyBatch(actions, i => State(group: i == 0 ? Group : 0),
                (_, _) => writes++, _ => writes++);
            Assert.That(rejection, Is.Not.Null);
            Assert.That(writes, Is.Zero);
        }
    }
}
