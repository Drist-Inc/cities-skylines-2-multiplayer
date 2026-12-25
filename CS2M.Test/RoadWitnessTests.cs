extern alias MsgPack;
using System;
using System.Globalization;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class RoadWitnessTests
    {
        private static RoadWitness Junction(bool reversed = false, string change = null)
        {
            var builder = new RoadWitness.Builder();
            ulong far = change == "node" ? 9UL : 3UL;
            bool First() => builder.Add(1, "Node:Точка", 0, 0, new[] { 10f, 20f, 30f });
            bool Center() => builder.Add(2, "Node:Точка", 0, 0, new[] { 22f, 20f, 30f });
            bool Last() => builder.Add(far, change == "node-prefab" ? "Node:B" : "Node:A", 0, 0,
                new[] { 34f, 20f, 30f });
            bool West() => builder.Add(7, "Road:A", 1, 2, new[] { 10f, 20f, 30f, 14f, 20f, 30f,
                18f, 20f, 30f, 22f, 20f, 30f });
            bool East() => builder.Add(change == "edge" ? 12UL : 8UL, change == "prefab" ? "Road:B" : "Road:A",
                change == "direction" ? far : 2UL, change == "direction" ? 2UL : far,
                new[] { 22f, 20f, 30f, 26f, 20f, 30f, 30f, 20f, 30f, 34f, 20f, 30f });
            Assert.That(reversed ? East() && Last() && West() && Center() && First()
                : First() && Center() && West() && Last() && East(), Is.True);
            return builder.Finish(change == "root" ? 1UL : 2UL, change switch
            {
                "owner" => "owner:99/subnet:42",
                "subnet" => "owner:98/subnet:41",
                _ => "owner:98/subnet:42"
            });
        }

        [Test]
        public void CultureAndBufferOrderHaveNoEffect()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
                var a = Junction();
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                var b = Junction(reversed: true);
                Assert.That(RoadWitness.Matches(a, b), Is.True);
                Assert.That(a.Context, Has.Length.EqualTo(32));
            }
            finally { CultureInfo.CurrentCulture = previous; }
        }

        [TestCase("direction")]
        [TestCase("node")]
        [TestCase("edge")]
        [TestCase("node-prefab")]
        [TestCase("prefab")]
        [TestCase("owner")]
        [TestCase("subnet")]
        [TestCase("root")]
        public void IdenticalPositionsCannotHideAChangedDependency(string change)
        {
            Assert.That(RoadWitness.Matches(Junction(), Junction(change: change)), Is.False);
        }

        [Test]
        public void EachNodeAndEachControlPointHasItsOwnThreeDimensionalLimit()
        {
            var original = Junction();
            for (int i = 0; i < original.Points.Length; i += 3)
            {
                var moved = Junction();
                moved.Points[i] += 0.015f;
                Assert.That(RoadWitness.Matches(original, moved), Is.True);
                moved.Points[i + 1] += 0.015f;
                Assert.That(RoadWitness.Matches(original, moved), Is.False);
                moved.Points[i + 2] = float.NaN;
                Assert.That(RoadWitness.Matches(original, moved), Is.False);
            }
        }

        [Test]
        public void UnboundOrIncompleteInputsCannotAuthorizeEdits()
        {
            var builder = new RoadWitness.Builder();
            Assert.That(builder.Add(7, "Road:A", 1, 2, new float[12]), Is.True);
            Assert.That(builder.Finish(7, "context"), Is.Null);
            Assert.That(builder.Add(0, "Node:A", 0, 0, new float[3]), Is.False);
            Assert.That(builder.Add(1, "", 0, 0, new float[3]), Is.False);
            Assert.That(builder.Add(1, "Node:A", 0, 0, new[] { float.NaN, 0, 0 }), Is.False);
            Assert.That(builder.Add(8, "Road:A", 1, 1, new float[12]), Is.False);
            Assert.That(RoadWitness.Matches(null, Junction()), Is.False);
            Assert.That(RoadWitness.Matches(Junction(), null), Is.False);
            var truncated = Junction();
            truncated.Points = new float[3];
            Assert.That(RoadWitness.Matches(Junction(), truncated), Is.False);
            truncated.Context = Array.Empty<byte>();
            Assert.That(RoadWitness.Matches(truncated, truncated), Is.False);
        }

        [Test]
        public void LargeNeighborhoodsCannotBePartiallyCaptured()
        {
            var builder = new RoadWitness.Builder();
            for (int i = 0; i < RoadWitness.MaxValues / 3; i++)
                Assert.That(builder.Add((ulong)i + 1, "Node:A", 0, 0, new float[3]), Is.True);
            Assert.That(builder.Add(99, "Node:A", 0, 0, new float[3]), Is.False);
            Assert.That(builder.Finish(1, "context"), Is.Null);
            var oversized = new RoadWitness { Context = new byte[32], Points = new float[RoadWitness.MaxValues + 3] };
            Assert.That(RoadWitness.Matches(oversized, oversized), Is.False);
        }

        [Test]
        public void OptionalWitnessRoundTripsWithTheExistingCommand()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var command = new ToolActionCommand();
            command.References.Add(new EntityNetIdBinding { NetId = 2, Witness = Junction() });
            command.References.Add(new EntityNetIdBinding { NetId = 3 });
            byte[] wire = MessagePackSerializer.Serialize<CommandBase>(command, model);
            var copy = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(wire, model);
            Assert.That(RoadWitness.Matches(command.References[0].Witness, copy.References[0].Witness), Is.True);
            Assert.That(copy.References[1].Witness, Is.Null);
        }
    }
}
