using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Tools;
using CS2M.Mods;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    [NonParallelizable]
    public class PropertyBatchTests
    {
        private const string Schema = "example.palette.v1";

        private sealed class Palette : IObjectProperty
        {
            public bool IsValid(byte[] value) => value[0] != 255;
            public byte[] Read(EntityManager em, Entity target) => throw new NotSupportedException();
            public void Write(EntityManager em, Entity target, byte[] value) => throw new NotSupportedException();
        }

        private static ToolActionCommand Request(int count, int size = 1)
        {
            var cmd = new ToolActionCommand { EditKind = DirectEditKind.Property, ToolName = Schema, AwaitHost = true };
            for (int i = 0; i < count; i++)
            {
                ulong id = (ulong)i + 1;
                cmd.References.Add(new EntityNetIdBinding { NetId = id, CanonicalKey = $"district-{id}", Detail = "shape" });
                cmd.Definitions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    Property = new PropertyChange
                    {
                        Schema = Schema, Before = new byte[size], After = Enumerable.Repeat((byte)1, size).ToArray()
                    }
                });
            }
            return cmd;
        }

        [TearDown]
        public void Clear() => ModChanges.Clear();

        [Test]
        public void RegistrationIncludesTargetKindAndChecksAllProofsAndSizeLimits()
        {
            var guard = new ToolReplayGuard();
            Assert.That(ModChanges.Register(Schema, new Palette(), (ModPropertyTarget)250), Is.False);
            Assert.That(ModChanges.Register(Schema, new Palette(), ModPropertyTarget.District), Is.True);
            Assert.That(ModChanges.RequiredSchemas, Does.Contain("District/" + Schema));
            Assert.That(guard.GetRejection(Request(64, 512)), Is.Null);
            Assert.That(guard.GetRejection(Request(65)), Is.Not.Null);
            Assert.That(guard.GetRejection(Request(64, 513)), Is.Not.Null);
            var cmd = Request(2);
            cmd.Definitions[1].Property.After[0] = 255;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.Definitions[1].Property.Schema = "other";
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.References.Reverse();
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.Definitions[1].OriginalNetId = 1;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            ModChanges.Clear();
            Assert.That(ModChanges.Register(Schema, new Palette(), ModPropertyTarget.Edge), Is.True);
            Assert.That(guard.GetRejection(Request(1)), Is.Not.Null);
        }

        [Test]
        public void StaleLastTargetPreventsEveryWrite()
        {
            var items = Request(3).Definitions;
            var result = ModChanges.ApplyBatch(items, i => new byte[] { (byte)(i == 2 ? 1 : 0) },
                (_, _) => Assert.Fail("premature write"), _ => Assert.Fail("premature update"));
            Assert.That(result, Does.Contain("#3"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExceptionOrSilentFailureRollsBackMutationsInReverseOrder(bool throws)
        {
            var values = new byte[3];
            var order = new List<int>();
            void Write(int i, byte[] value)
            {
                order.Add(i);
                values[i] = value[0];
                if (i != 1 || value[0] == 0) return;
                if (throws) throw new InvalidOperationException();
                values[i] = 2;
            }
            Assert.Throws<InvalidOperationException>(() => ModChanges.ApplyBatch(Request(3).Definitions,
                i => new[] { values[i] }, Write, _ => { }));
            Assert.That(values, Is.All.Zero);
            Assert.That(order, Is.EqualTo(throws ? new[] { 0, 1, 1, 0 } : new[] { 0, 1, 2, 2, 1, 0 }));
        }

        [Test]
        public void OneFailedRollbackDoesNotPreventRestoringOtherTargets()
        {
            var values = new byte[3];
            void Write(int i, byte[] value)
            {
                if (i == 1 && value[0] == 0) throw new InvalidOperationException();
                values[i] = value[0];
                if (i == 2 && value[0] == 1) throw new InvalidOperationException();
            }
            var result = Assert.Throws<AggregateException>(() => ModChanges.ApplyBatch(Request(3).Definitions,
                i => new[] { values[i] }, Write, _ => { }));
            Assert.That(result.InnerExceptions, Has.Count.EqualTo(2));
            Assert.That(values, Is.EqualTo(new byte[] { 0, 1, 0 }));
        }
    }
}
