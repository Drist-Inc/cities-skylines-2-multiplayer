extern alias MsgPack;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class DirectEditTests
    {
        private MessagePackSerializerOptions _model;

        [OneTimeSetUp]
        public void BuildModel() => _model = MessagePackSerializerOptions.Standard.Configure()
            .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
            .Build();

        private byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, _model);
        private CommandBase Decode(byte[] packet) => MessagePackSerializer.Deserialize<CommandBase>(packet, _model);

        private static EntityNetIdBinding Link(ulong id) =>
            new() { NetId = id, CanonicalKey = $"target-{id}", Detail = $"selection-{id}" };

        private static ToolActionCommand Move()
        {
            var road = new RoadWitness.Builder();
            road.Add(2, "Alley", 0, 0, new float[] { 0, 1, 0 });
            road.Add(4, "Alley", 0, 0, new float[] { 60, 1, 0 });
            road.Add(3, "Alley", 2, 4, new float[] { 0, 1, 0, 20, 1, 0, 40, 1, 0, 60, 1, 0 });
            return new ToolActionCommand
            {
                ToolName = "Move It", SenderId = 7, ActionSeq = 10, AwaitHost = true, EditKind = DirectEditKind.Transform,
                References =
                {
                    Link(1), Link(2), new EntityNetIdBinding
                    {
                        NetId = 3, CanonicalKey = "Edge|Alley", Witness = road.Finish(3, "Alley")
                    },
                    Link(4), Link(5), Link(6)
                },
                Definitions =
                {
                    new SerializedToolDefinition
                    {
                        OriginalNetId = 1, AttachedNetId = 6,
                        Move = new() { Kind = MovedKind.Object, Elevated = true, ElevationX = 3, ElevationFlags = 1 },
                        ObjectDef = new() { PosX = -125, PosY = 3, PosZ = 27, RotY = 0.6f, RotW = 0.8f }
                    },
                    new SerializedToolDefinition
                    {
                        OriginalNetId = 2, Move = new() { Kind = MovedKind.Node },
                        ObjectDef = new() { PosX = 7, PosY = 1, RotW = 1 }
                    },
                    new SerializedToolDefinition
                    {
                        OriginalNetId = 3, Move = new() { Kind = MovedKind.Edge, Elevated = true, ElevationY = -2 },
                        NetCourse = new()
                        {
                            Start = new() { EntityNetId = 2 }, End = new() { EntityNetId = 4 },
                            Ax = 7, Ay = 1, Bx = 24, By = 1, Bz = -4, Cx = 41, Cy = 1, Cz = 8, Dx = 60, Dy = 1
                        }
                    },
                    new SerializedToolDefinition
                    {
                        OriginalNetId = 5, Move = new() { Kind = MovedKind.Surface },
                        ObjectDef = new() { PosX = 2, PosZ = 2, RotW = 1 },
                        AreaNodes = new() { new(), new() { X = 6 }, new() { Z = 6 } }
                    }
                }
            };
        }

        [TestCase("Move It")]
        [TestCase("Net Tool")]
        [TestCase("Bulldoze Tool")]
        public void MixedSelectionSurvivesWireAndDispatchesByKind(string name)
        {
            var selection = Move();
            selection.ToolName = name;
            var copy = (ToolActionCommand)Decode(Encode(selection));
            Assert.That(copy, Is.EqualTo(selection).UsingPropertiesComparer());
            Assert.That(DirectEdits.Handles(copy), Is.True);
            Assert.That(new ToolReplayGuard().GetRejection(copy, true), Is.Null);
            Assert.That(new ToolReplayGuard().GetRejection(copy), Is.Null);
        }

        [TestCase("unknown kind")]
        [TestCase("vanilla")]
        [TestCase("no confirmation")]
        [TestCase("no pose")]
        [TestCase("invalid rotation")]
        [TestCase("invalid position")]
        [TestCase("invalid elevation")]
        [TestCase("invalid flags")]
        [TestCase("missing parent")]
        [TestCase("missing proof")]
        [TestCase("duplicate target")]
        [TestCase("missing curve")]
        [TestCase("invalid curve")]
        [TestCase("missing endpoint")]
        [TestCase("missing endpoint reference")]
        [TestCase("zero endpoint")]
        [TestCase("identical endpoints")]
        [TestCase("edge as endpoint")]
        [TestCase("short surface")]
        [TestCase("mixed deletion")]
        public void InvalidMemberRejectsWholeGesture(string issue)
        {
            var cmd = Move();
            var item = cmd.Definitions[0];
            var edge = cmd.Definitions[2];
            switch (issue)
            {
                case "unknown kind": item.Move.Kind = (MovedKind)255; break;
                case "vanilla": cmd.EditKind = DirectEditKind.None; break;
                case "no confirmation": cmd.AwaitHost = false; break;
                case "no pose": item.ObjectDef = null; break;
                case "invalid rotation": item.ObjectDef.RotW = 0; break;
                case "invalid position": item.ObjectDef.PosX = -100001; break;
                case "invalid elevation": item.Move.ElevationX = float.NaN; break;
                case "invalid flags": item.Move.ElevationFlags = 16; break;
                case "missing parent": cmd.References.RemoveAt(5); break;
                case "missing proof": cmd.References[2].Witness = null; break;
                case "duplicate target": cmd.Definitions.Add(item); break;
                case "missing curve": edge.NetCourse = null; break;
                case "invalid curve": edge.NetCourse.Cz = float.PositiveInfinity; break;
                case "missing endpoint": edge.NetCourse.Start = null; break;
                case "missing endpoint reference": cmd.References.RemoveAt(3); break;
                case "zero endpoint": edge.NetCourse.End.EntityNetId = 0; break;
                case "identical endpoints": edge.NetCourse.End.EntityNetId = edge.NetCourse.Start.EntityNetId; break;
                case "edge as endpoint": edge.NetCourse.Start.EntityNetId = edge.OriginalNetId; break;
                case "short surface": cmd.Definitions[3].AreaNodes.RemoveAt(1); break;
                case "mixed deletion": item.Flags = (uint)Game.Tools.CreationFlags.Delete; break;
                default: Assert.Fail(issue); break;
            }
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void AuthorReceivesWholeTransformOnceInHostOrderAlongsideVanillaEdits()
        {
            var journal = new ConstructionJournal();
            var host = Move();
            host.SenderId = 0;
            var first = journal.Append(host, Encode);
            var vanilla = journal.Append(new ToolActionCommand
            {
                SenderId = 7, ActionSeq = 9, ToolName = "Object Tool",
                Definitions = { new SerializedToolDefinition { Prefab = new("BuildingPrefab", "School") } }
            }, Encode);
            var guest = journal.Append(Move(), Encode);
            Assert.That(journal.TryGetReceipt(7, 10, out var duplicate), Is.True);
            Assert.That(duplicate, Is.SameAs(guest.Action));
            Assert.That(journal.TryGetReceipt(0, 10, out _), Is.False);
            Assert.That(journal.Revision, Is.EqualTo(3));

            var packets = new List<byte[]>();
            Assert.That(journal.TryReplay(0, 7, 0, packets.Add), Is.True);
            Assert.That(packets, Is.EqualTo(new[] { first.Action, vanilla.Receipt, guest.Action }));
            Assert.That(Decode(packets[1]), Is.TypeOf<EntityNetIdBindCommand>());
            Assert.That(((ToolActionCommand)Decode(packets[2])).EditKind, Is.EqualTo(DirectEditKind.Transform));
            var receiver = new ConstructionReceiver();
            foreach (var packet in packets)
            {
                var cmd = Decode(packet);
                var revision = cmd is ToolActionCommand edit ? edit.Revision : ((EntityNetIdBindCommand)cmd).Revision;
                Assert.That(receiver.Accept(revision), Is.True);
            }
            Assert.That(receiver.Accept(((ToolActionCommand)Decode(duplicate)).Revision), Is.False);
            Assert.That(receiver.ReceivedThrough, Is.EqualTo(3));
        }

        [Test, NonParallelizable]
        public void ManualRetryPreservesKindRevisionAndSelectionProofs()
        {
            var sequence = ToolSyncState.NextActionSeq;
            try
            {
                ToolSyncState.NextActionSeq = 25;
                var old = Move();
                old.BaseRevision = 42;
                var review = new ConstructionReview();
                review.Enter("city", "player");
                review.Remember(old, sent: false);
                var history = new ConstructionHistory();
                var outbox = new ConstructionOutbox();
                bool Retry() => review.Retry(8, history, cmd => new ToolReplayGuard().GetRejection(cmd, true) == null,
                    cmd => outbox.Enqueue(cmd, 0));
                Assert.That(Retry(), Is.True);
                Assert.That(Retry(), Is.False);
                var sent = new List<ToolActionCommand>();
                outbox.Pump(0, sent.Add);
                Assert.That(sent, Has.Count.EqualTo(1));
                Assert.That(sent[0].SenderId, Is.EqualTo(8));
                Assert.That(sent[0].ActionSeq, Is.EqualTo(25));
                Assert.That(sent[0].EditKind, Is.EqualTo(DirectEditKind.Transform));
                Assert.That(sent[0].BaseRevision, Is.EqualTo(42));
                Assert.That(sent[0].Definitions, Is.EqualTo(old.Definitions));
                Assert.That(sent[0].References, Is.EqualTo(old.References));
            }
            finally { ToolSyncState.NextActionSeq = sequence; }
        }
    }
}
