extern alias MsgPack;
extern alias UnityCore;
using Transform = Game.Objects.Transform;
using JobHandle = UnityCore::Unity.Jobs.JobHandle;
using Entities = UnityCore::Unity.Collections.NativeArray<Unity.Entities.Entity>;
using Poses = UnityCore::Unity.Collections.NativeArray<Game.Objects.Transform>;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Mods;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Entity = Unity.Entities.Entity;

namespace CS2M.Test
{
    public class DirectEditTests
    {
        private MessagePackSerializerOptions _model;

        [Test]
        public void TerrainSweepCoversBothHalfCurvesWithoutRefreshingDistantHandles()
        {
            var sweep = new TransformSync.TerrainSweep();
            sweep.Include(new Unity.Mathematics.float2(float.NaN, 0));
            Assert.That(sweep.HasBounds, Is.False);
            sweep.Include(new Colossal.Mathematics.Bezier4x3(
                new Unity.Mathematics.float3(-284, 442, -1309),
                new Unity.Mathematics.float3(-34, 442, -957),
                new Unity.Mathematics.float3(-34, 443, -906),
                new Unity.Mathematics.float3(-285, 446, -1157)));
            sweep.Include(new Unity.Mathematics.float2(-284, -1230));
            Assert.That(sweep.HasBounds, Is.True);
            Assert.That(sweep.Bounds.min, Is.EqualTo(new Unity.Mathematics.float2(-301, -1325)));
            Assert.That(sweep.Bounds.max, Is.EqualTo(new Unity.Mathematics.float2(-80.5f, -965.5f)));
        }

        [OneTimeSetUp]
        public void BuildModel() => _model = MessagePackSerializerOptions.Standard.Configure()
            .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
            .Build();

        private byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, _model);
        private CommandBase Decode(byte[] packet) => MessagePackSerializer.Deserialize<CommandBase>(packet, _model);

        private static EntityNetIdBinding Link(ulong id) =>
            new() { NetId = id, CanonicalKey = $"target-{id}", Detail = $"selection-{id}" };

        private sealed class ExampleProperty : IObjectProperty
        {
            public byte Value = 1;
            public bool Fail;
            public bool IsValid(byte[] value) => value.Length == 1 && value[0] <= 3;
            public byte[] Read(Unity.Entities.EntityManager em, Unity.Entities.Entity target) => new[] { Value };
            public void Write(Unity.Entities.EntityManager em, Unity.Entities.Entity target, byte[] value) => Store(value);
            public void Store(byte[] value)
            {
                Value = value[0];
                if (Fail && Value == 2) throw new System.InvalidOperationException();
            }
        }

        [Test, NonParallelizable]
        public void ThirdPartyPropertyIsOrderedVerifiedAndRolledBackOnFailure()
        {
            const string schema = "example.newtool.v1";
            var codec = new ExampleProperty();
            var change = new PropertyChange { Schema = schema, Before = new byte[] { 1 }, After = new byte[] { 2 } };
            var cmd = new ToolActionCommand
            {
                SenderId = 7, ActionSeq = 10, ToolName = schema, AwaitHost = true, EditKind = DirectEditKind.Property,
                References = { Link(19) },
                Definitions = { new() { OriginalNetId = 19, Property = change } }
            };
            var guard = new ToolReplayGuard();
            try
            {
                Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
                Assert.That(ModChanges.Register("../bad", codec), Is.False);
                Assert.That(ModChanges.Register(schema, codec), Is.True);
                Assert.That(ModChanges.Register(schema, new ExampleProperty()), Is.False);
                Assert.That(ModSupport.Instance.RequiredModsForSync, Does.Contain("property/" + schema));
                Assert.That(guard.GetRejection(cmd, true), Is.Null);
                var journal = new ConstructionJournal();
                var entry = journal.Append(cmd, Encode);
                var replay = (ToolActionCommand)Decode(entry.Receipt);
                Assert.That(replay.Revision, Is.EqualTo(1));
                Assert.That(guard.GetRejection(replay), Is.Null);
                int updates = 0;
                string Apply() => ModChanges.ApplyBatch(replay.Definitions,
                    _ => new[] { codec.Value }, (_, value) => codec.Store(value), _ => updates++);
                codec.Fail = true;
                Assert.Throws<System.InvalidOperationException>(() => Apply());
                Assert.That(codec.Value, Is.EqualTo(1));
                codec.Fail = false;
                Assert.That(Apply(), Is.Null);
                Assert.That(codec.Value, Is.EqualTo(2));
                Assert.That(Apply(), Is.Not.Null);
                Assert.That(updates, Is.EqualTo(2));
                foreach (var invalid in new[] { null, new byte[0], new byte[] { 1 }, new byte[] { 4 },
                    new byte[ModChanges.MaxBytes + 1] })
                {
                    change.After = invalid;
                    Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
                }
                change.After = new byte[] { 2 };
                cmd.EditKind = DirectEditKind.None;
                Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            }
            finally { ModChanges.Clear(); }
        }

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

        private sealed class UnknownEditor
        {
            public Entity Hovered => throw new System.InvalidOperationException();
            public void A(Entity target, Transform pose) { }
            public void B(Entity[] targets, Transform[] poses) { }
            public JobHandle C(JobHandle dependency, Entities targets, Poses poses, int extra) => dependency;
            public JobHandle WrongOrder(JobHandle dependency, Poses poses, Entities targets) => dependency;
            public void Incomplete(Entity[] targets) { }
            public static void Static(Entity target, Transform pose) { }
            public bool Query(Entity target, Transform pose) => false;
        }

        [TestCase("A", true)]
        [TestCase("B", true)]
        [TestCase("C", true)]
        [TestCase("WrongOrder", false)]
        [TestCase("Incomplete", false)]
        [TestCase("Static", false)]
        [TestCase("Query", false)]
        [TestCase("get_Hovered", false)]
        public void DetectMovementByArgumentsWithoutReadingToolState(string method, bool expected)
        {
            var prefix = ToolSelection.MovementPrefix(typeof(UnknownEditor).GetMethod(method));
            Assert.That(prefix != null, Is.EqualTo(expected));
        }

        [Test]
        public void UnknownToolUsesOnlyRequestedTargetsAndTheLatestPose()
        {
            var a = new Entity { Index = 8, Version = 1 };
            var b = new Entity { Index = 8, Version = 2 };
            var pose = new Transform(new Unity.Mathematics.float3(1, 2, 3), Unity.Mathematics.quaternion.identity);
            var expected = ToolSelection.Pair(new[] { a }, new[] { pose });
            Assert.That(expected.Keys, Is.EquivalentTo(new[] { a }));
            Assert.That(TransformSync.UpdateExpected(expected, ToolSelection.Pair(new[] { a }, new[] { pose })), Is.False);
            pose.m_Position.x += 1;
            Assert.That(TransformSync.UpdateExpected(expected, ToolSelection.Pair(new[] { a }, new[] { pose })), Is.True);
            SerializedToolDefinition Object(ulong id, float x) => new()
            {
                OriginalNetId = id,
                Move = new MoveProperties { Kind = MovedKind.Object },
                ObjectDef = new ObjectDefinitionDto { PosX = x, PosY = 2, PosZ = 3, RotW = 1 }
            };
            var before = new Dictionary<Entity, SerializedToolDefinition> { [a] = Object(1, 1) };
            Assert.That(TransformSync.TryCollect(before, _ => Object(1, 2), out var changed, out _, expected), Is.True);
            Assert.That(changed, Has.Count.EqualTo(1));
            Assert.That(TransformSync.TryCollect(before, _ => Object(1, 4), out _, out _, expected), Is.False);
            Assert.That(TransformSync.TryCollect(before, _ => null, out _, out _, expected), Is.False);
            before[a] = Object(1, 2);
            before[b] = Object(2, 1);
            Assert.That(TransformSync.TryCollect(before, e => e == a ? Object(1, 2) : Object(2, 3),
                out _, out _, expected), Is.False, "Unchanged target cannot claim a background change");
            Assert.That(ToolSelection.Pair(new[] { a, b }, new[] { pose, pose }), Has.Count.EqualTo(2));
            Assert.That(ToolSelection.Pair(new[] { a, a }, new[] { pose, pose }), Is.Null);
            Assert.That(ToolSelection.Pair(new[] { Entity.Null }, new[] { pose }), Is.Null);
            Assert.That(ToolSelection.Pair(new[] { a }, new Transform[0]), Is.Null);
            Assert.That(ToolSelection.Pair(new Entity[0], new Transform[0]), Is.Null);
            Assert.That(ToolSelection.Pair(new Entity[DirectEdits.Limit + 1], new Transform[DirectEdits.Limit + 1]), Is.Null);
        }

        [Test]
        public void UnknownEditorSendsOnlyFinalChangesWithDependenciesAndNoLocalHandles()
        {
            var original = Move();
            var result = (ToolActionCommand)Decode(Encode(original));
            var before = new Dictionary<Entity, SerializedToolDefinition>();
            for (int i = 0; i < original.Definitions.Count; i++)
                before.Add(new Entity { Index = 500 + i }, original.Definitions[i]);
            SerializedToolDefinition Read(Entity entity) => result.Definitions[entity.Index - 500];
            Assert.That(TransformSync.TryCollect(before, Read, out var changes, out var ids), Is.True);
            Assert.That(changes, Is.Empty);
            Assert.That(ids, Is.Empty);
            result.Definitions[0].ObjectDef.PosZ += 8;
            result.Definitions[2].NetCourse.Cx += 7;
            result.Definitions[3].AreaNodes[1].Z += 3;
            Assert.That(TransformSync.TryCollect(before, Read, out changes, out ids), Is.True);
            Assert.That(changes, Has.Count.EqualTo(3));
            Assert.That(ids, Is.EquivalentTo(new ulong[] { 1, 2, 3, 4, 5, 6 }));
            var cmd = new ToolActionCommand
            {
                ToolName = "Transform", SenderId = 12, ActionSeq = 2, AwaitHost = true,
                EditKind = DirectEditKind.Transform, References = original.References, Definitions = changes
            };
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(cmd, true), Is.Null);
            var packet = new ConstructionJournal().Append(cmd, Encode).Receipt;
            var replay = (ToolActionCommand)Decode(packet);
            Assert.That(guard.GetRejection(replay, true), Is.Null);
            Assert.That(replay.Definitions[0].ObjectDef.PosZ, Is.EqualTo(35));
            Assert.That(replay.Definitions[1].NetCourse.Cx, Is.EqualTo(48));
            Assert.That(replay.Definitions[2].AreaNodes[1].Z, Is.EqualTo(3));
            result.Definitions[2].NetCourse.End.EntityNetId = 7;
            Assert.That(TransformSync.TryCollect(before, Read, out _, out _), Is.False);
            Assert.That(TransformSync.TryCollect(before, _ => null, out _, out _), Is.False);
        }

        private static ChildPose Lamp(ulong id, float x, ulong owner = 3) =>
            new() { Id = id, OwnerId = owner, Prefab = "StreetlightSingle03", Qw = 1, X = x };

        [Test]
        public void OnlyHostCommitsCanCarryAnOutcomeToTheAuthor()
        {
            var cmd = Move();
            cmd.ToolName = "Third-party editor";
            cmd.Outcome = new EcsOutcome { Roots = new ulong[] { 3 }, Count = 3, Digest = 41,
                Children = new() { Lamp(205127, -279.32f), Lamp(1202, -325.65f) } };
            cmd.AssignedBindings = new() { Link(205127) };
            Assert.That(DirectEdits.Validate(cmd), Is.Not.Null);
            var replay = (ToolActionCommand)Decode(new ConstructionJournal().Append(cmd, Encode).Receipt);
            Assert.That(new ToolReplayGuard().GetRejection(replay, true), Is.Null);
            Assert.That(replay.Outcome.Children, Is.EqualTo(cmd.Outcome.Children).UsingPropertiesComparer());
            Assert.That(replay.AssignedBindings, Has.Count.EqualTo(1));
            replay.Revision = 0;
            replay.AssignedBindings.Clear();
            Assert.That(DirectEdits.Validate(replay), Is.Not.Null);
            replay.Revision = 1;
            replay.Definitions.RemoveAll(d => d.Move.Kind != MovedKind.Object);
            replay.References.RemoveAll(r => r.NetId != 1 && r.NetId != 6);
            Assert.That(DirectEdits.Validate(replay), Is.Null);
        }

        [Test]
        public void ResultCheckAlsoReachesTheAuthorOfAnAlreadyAppliedEdit()
        {
            var cmd = new ToolActionCommand { SenderId = 4, ActionSeq = 3,
                Outcome = new EcsOutcome { Roots = new ulong[] { 3 }, Count = 3, Digest = 123,
                    Children = new() { Lamp(17, 0), Lamp(18, 3) } } };
            var packet = new ConstructionJournal().Append(cmd, Encode);
            var receipt = (EntityNetIdBindCommand)Decode(packet.Receipt);
            Assert.That(receipt.Outcome, Is.EqualTo(cmd.Outcome).UsingPropertiesComparer());
            Assert.That(EcsOutcome.Valid(receipt.Outcome, receipt.Revision), Is.True);
            receipt.Outcome.Roots = new ulong[] { 3, 3 };
            Assert.That(EcsOutcome.Valid(receipt.Outcome, receipt.Revision), Is.False);
        }

        [Test]
        public void StrictChildrenRequireTheSameSlotPoseAndOwner()
        {
            var a = Lamp(11, 0);
            a.Proof = "building/slot-a";
            var b = Lamp(0, 0);
            b.Proof = "building/slot-b";
            int Match() => ChildPose.PlanBindings(new() { a }, new() { b })[0];
            Assert.That(Match(), Is.EqualTo(-1));
            b.Proof = null;
            Assert.That(Match(), Is.EqualTo(-1));
            b.Proof = a.Proof;
            Assert.That(Match(), Is.Zero);
            b.X = .02f;
            Assert.That(Match(), Is.EqualTo(-1));
            b.X = 0;
            b.OwnerId = 7;
            Assert.That(Match(), Is.EqualTo(-1));
        }

        [Test]
        public void InvalidMovementSnapshotsAreRejectedBeforeReplay()
        {
            var cmd = Move();
            cmd.Revision = 74;
            cmd.Outcome = new EcsOutcome { Roots = new ulong[] { 3 }, Count = 3000 };
            foreach (var bad in new[] { null, Lamp(0, 0), Lamp(3, 0), Lamp(17, 0), Lamp(18, 0, 17),
                Lamp(ulong.MaxValue, 0), Lamp(18, float.NaN), Lamp(18, 0, 0), Lamp(18, 0, ulong.MaxValue),
                new ChildPose { Id = 18, OwnerId = 3, Prefab = "lamp", Qw = float.PositiveInfinity } })
            {
                cmd.Outcome.Children = new() { Lamp(17, 1), bad };
                Assert.That(DirectEdits.Validate(cmd), Is.Not.Null);
            }
            cmd.Outcome.Children = new();
            for (int i = 0; i <= ChildPose.Limit; i++) cmd.Outcome.Children.Add(Lamp(100UL + (ulong)i, i));
            Assert.That(DirectEdits.Validate(cmd), Is.Not.Null);
        }

        [Test]
        public void Revision74RoadArrowsUseFinalPlacementEvenWhenBothIdsSurvive()
        {
            ChildPose Arrow(ulong id, float x, float y, float z) => new()
            {
                Id = id, OwnerId = 201656, Prefab = "NA RoadArrow Left180",
                X = x, Y = y, Z = z, Qw = 1
            };
            var host = new List<ChildPose>
            {
                Arrow(1170, -319.573914f, 445.568665f, -1109.75854f),
                Arrow(1176, -322.501801f, 445.551483f, -1110.82129f)
            };
            var client = new List<ChildPose>
            {
                Arrow(1170, -322.50177f, 445.551453f, -1110.82129f),
                Arrow(1176, -319.573914f, 445.568665f, -1109.75842f)
            };
            Assert.That(ChildPose.PlanBindings(host, client), Is.EqualTo(new[] { 1, 0 }));
            Assert.That(ChildPose.PlanBindings(host, host), Is.EqualTo(new[] { 0, 1 }));
            client[1].Id = client[0].Id;
            Assert.That(ChildPose.PlanBindings(host, client), Is.Null);
        }

        [Test]
        public void RoadMovementMatchesReusedAndRegeneratedChildrenTogether()
        {
            var host = new List<ChildPose> { Lamp(1170, -319.573914f), Lamp(1176, -322.501801f),
                Lamp(205127, -279.32f), Lamp(1202, -325.65f) };
            var local = new List<ChildPose> { Lamp(1170, -322.50177f), Lamp(1176, -319.573914f),
                Lamp(0, -325.64f), Lamp(1203, -279.32f) };
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(new[] { 1, 0, 3, 2 }));
            local[3].OwnerId++;
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            local[3] = Lamp(1203, -279.32f);
            local[3].Prefab = "ParkingSign";
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            local[3] = Lamp(1203, -260);
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            local.RemoveAt(3);
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            Assert.That(ChildPose.PlanBindings(local, host), Does.Contain(-1));
            Assert.That(ChildPose.PlanBindings(null, local), Is.Null);
        }

        [Test]
        public void AnUnrelatedMissingLampCannotBlockArrowRepairOrStealAnId()
        {
            var host = new List<ChildPose> { Lamp(1170, 3), Lamp(1176, 6), Lamp(205127, 10, 4) };
            var local = new List<ChildPose> { Lamp(1176, 3), Lamp(1170, 6) };
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(new[] { 0, 1, -1 }));
            local.Add(Lamp(0, 10, 4));
            Assert.That(ChildPose.PlanBindings(host, local, id => id == 205127), Is.EqualTo(new[] { 0, 1, -1 }));
            Assert.That(ChildPose.PlanBindings(host, local, id => false), Is.EqualTo(new[] { 0, 1, 2 }));
            local[0].Id = 205127;
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(new[] { 0, 1, -1 }));
            local[2].Id = 1176;
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(new[] { -1, -1, -1 }));
        }

        [Test]
        public void DenseSignsRequireAnUnambiguousMatchRegardlessOfBufferOrder()
        {
            var host = new List<ChildPose> { Lamp(100, 1), Lamp(101, 2), Lamp(102, 3) };
            var local = new List<ChildPose> { Lamp(0, 3), Lamp(0, 1), Lamp(0, 2) };
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(new[] { 1, 2, 0 }));
            local[2].X = 1;
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            local.Reverse();
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
            local[0].X = 1.6f;
            Assert.That(ChildPose.PlanBindings(host, local), Does.Contain(-1));
        }

        [TestCase("Move It")]
        [TestCase("Future tool with no registered adapter")]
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

        [Test]
        public void OnlyHostCommitCanReplaceTheWrittenCurveAfterPreviewRollback()
        {
            var cmd = Move();
            var journal = new ConstructionJournal();
            var replay = (ToolActionCommand)Decode(journal.Append(cmd, Encode).Receipt);
            var segment = replay.References[2];
            var local = Move().References[2].Witness;
            // Same endpoints. The client retained a different control point.
            local.Points[6] += 133.7624f;
            bool Matches(bool client) => TransformSync.MatchesRoad(replay, segment, segment.CanonicalKey, local, client, out _);
            Assert.That(Matches(false), Is.False);
            Assert.That(Matches(true), Is.True);
            Assert.That(RoadWitness.Matches(segment.Witness, local), Is.False);
            replay.Revision = 0;
            Assert.That(Matches(true), Is.False);
            replay.Revision = 1;
            replay.EditKind = DirectEditKind.None;
            Assert.That(Matches(true), Is.False);
            replay.EditKind = DirectEditKind.Transform;
            local.Context[0] ^= 1;
            Assert.That(Matches(true), Is.False);
            local.Context[0] ^= 1;
            local.Points[local.Points.Length - 1] = float.NaN;
            Assert.That(Matches(true), Is.False);
            local.Points[local.Points.Length - 1] = 0;
            replay.Definitions.RemoveAt(2);
            Assert.That(Matches(true), Is.False);
        }

        [Test]
        public void ConfirmedNodeMoveUsesItsFullIdentityEvenWhenTheOldPositionKeyDrifted()
        {
            var cmd = Move();
            var node = cmd.References[1];
            RoadWitness Node(float x, string prefab, float height = 0)
            {
                var b = new RoadWitness.Builder();
                b.Add(node.NetId, prefab, 0, 0, new[] { x, 1, 0 });
                return b.Finish(node.NetId, "branch-3", new[] { height, height, 1f });
            }
            node.CanonicalKey = "cm1|0|100|0|Alley";
            node.Witness = Node(0, "Alley");
            const string actualKey = "cm1|200|100|0|Alley";
            var actual = Node(2, "Alley");
            Assert.That(ToolBindingMatcher.Equivalent(node.CanonicalKey, actualKey), Is.False);
            bool Matches(bool client) => TransformSync.MatchesRoad(cmd, node, actualKey, actual, client, out _);
            Assert.That(Matches(true), Is.False);
            cmd.Revision = 42;
            Assert.That(Matches(false), Is.False);
            Assert.That(Matches(true), Is.True);
            actual = Node(0, "Alley", 1f);
            Assert.That(Matches(true), Is.True);
            Assert.That(Matches(false), Is.False);
            actual = Node(2, "Highway");
            Assert.That(Matches(true), Is.False);
            actual = Node(2, "Alley");
            cmd.Definitions.RemoveAt(1);
            Assert.That(Matches(true), Is.False);
        }

        [Test]
        public void MovementIgnoresBufferOrderButPreservesJunctionAndOwnership()
        {
            var first = new MovementTopology();
            Assert.That(first.Add("owner", 7, "Owner"), Is.True);
            Assert.That(first.Add("branch", 3, "Road", 2, 4), Is.True);
            var reversed = new MovementTopology();
            reversed.Add("branch", 3, "Road", 2, 4);
            reversed.Add("owner", 7, "Owner");
            Assert.That(reversed.Describe(), Is.EqualTo(first.Describe()));
            foreach (var other in new[] { (3UL, "Road", 4UL, 2UL), (3UL, "Other", 2UL, 4UL),
                (3UL, "Road", 2UL, 5UL), (5UL, "Road", 2UL, 4UL) })
            {
                var changed = new MovementTopology();
                changed.Add("owner", 7, "Owner");
                changed.Add("branch", other.Item1, other.Item2, other.Item3, other.Item4);
                Assert.That(changed.Describe(), Is.Not.EqualTo(first.Describe()));
            }
            Assert.That(first.Add("branch", 3, "Road", 2, 4), Is.False);
            Assert.That(first.Add("branch", 5, "Road", 0, 4), Is.False);
            Assert.That(first.Add("middle", 0, "Road"), Is.False);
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
