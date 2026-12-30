extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class TrafficToolTests
    {
        private static TrafficPriority Sign(byte priority) =>
            new() { Priority = priority, Index = 6, Carriageway = 4, Group = 7, IsEnd = true };

        private static TrafficLink Turn(ulong id) => new()
        {
            TargetNetId = id,
            Target = new TrafficLane { Index = 8, Carriageway = 2, Group = 5, X = -3f, Y = 0.1f, Z = -0.5f },
            Method = 2, Unsafe = true
        };

        private static TrafficEdit Priority() => new()
        {
            NodeNetId = 1, EdgeNetId = 2,
            BeforePriorities = new[] { Sign(2) }, Priorities = new[] { Sign(3) }
        };

        private static TrafficEdit Connector() => new()
        {
            NodeNetId = 1, EdgeNetId = 2, Flags = TrafficEdit.Modify,
            Source = new TrafficLane { Index = 7, Carriageway = 1, Group = 2, X = 1.5f },
            BeforeLinks = new[] { Turn(3) }, Links = new[] { Turn(4) }
        };

        private static ToolActionCommand Request(TrafficEdit edit)
        {
            var cmd = new ToolActionCommand
            {
                ToolName = edit.Priorities != null ? TrafficTool.Priorities : TrafficTool.Connector,
                AwaitHost = true
            };
            foreach (ulong id in edit.References())
                cmd.References.Add(new EntityNetIdBinding { NetId = id, CanonicalKey = $"road-{id}" });
            cmd.Definitions.Add(new SerializedToolDefinition
            {
                OriginalNetId = edit.NodeNetId,
                Prefab = new NetPrefabKey("RoadPrefab", "Two-lane"),
                NetCourse = new NetCourseDto
                {
                    FixedIndex = -1, Length = 0.003f,
                    Start = new CoursePosDto { EntityNetId = edit.NodeNetId, Flags = 1, ParentMesh = -1 },
                    End = new CoursePosDto { EntityNetId = edit.NodeNetId, Flags = 2, ParentMesh = -1, CourseDelta = 1 }
                }
            });
            cmd.Definitions.Add(new SerializedToolDefinition
            {
                OriginalNetId = edit.Priorities != null ? edit.EdgeNetId : edit.NodeNetId,
                Extras = new ToolExtras { Traffic = edit }
            });
            return cmd;
        }

        private static TrafficEdit RoundTrip(TrafficEdit edit)
        {
            var options = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var bytes = MessagePackSerializer.Serialize<CommandBase>(Request(edit), options);
            var decoded = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, options);
            Assert.That(new ToolReplayGuard().GetRejection(decoded, true), Is.Null);
            return decoded.Definitions[1].Extras.Traffic;
        }

        [Test]
        public void PriorityKeepsLaneAndBothStatesWithoutAUiEntity()
        {
            var edit = RoundTrip(Priority());
            Assert.That(edit.Priorities[0].IsEnd, Is.True);
            Assert.That(edit.Priorities[0].Group, Is.EqualTo(7));
            Assert.That(edit.Priorities[0].Carriageway, Is.EqualTo(4));
            Assert.That(TrafficTool.SameSigns(edit.BeforePriorities, edit.Priorities), Is.False);
            Assert.That(TrafficTool.SameSigns(new[] { Sign(0) }, Array.Empty<TrafficPriority>()), Is.True);
            edit.Priorities = Array.Empty<TrafficPriority>();
            Assert.That(RoundTrip(edit).Priorities, Is.Empty);
        }

        [Test]
        public void ConnectorPreservesDistinctPreviousAndRequestedTurns()
        {
            var edit = RoundTrip(Connector());
            Assert.That(edit.References(), Is.EquivalentTo(new ulong[] { 1, 2, 3, 4 }));
            Assert.That(edit.Source.X, Is.EqualTo(1.5f));
            Assert.That(edit.Links[0].Target.Z, Is.EqualTo(-0.5f));
            Assert.That(edit.Links[0].Unsafe, Is.True);
            Assert.That(TrafficTool.SameLinks(edit.Links, Connector().Links), Is.True);
            Assert.That(TrafficTool.SameLinks(edit.BeforeLinks, edit.Links), Is.False);
            Assert.That(ToolExtras.CanResolve(new ToolExtras { Traffic = edit }, null), Is.False);
        }

        [Test]
        public void NativeLateralAxisCanDifferButTheWireAndLaneIdentityStayStrict()
        {
            var canonical = new TrafficLane { Index = 2, Group = 2, X = TrafficLane.ConnectorX(-2, false), Y = -0.2f };
            var native = new TrafficLane { Index = 2, Group = 2, X = TrafficLane.ConnectorX(-2, true), Y = -0.2f };
            Assert.That(canonical.X, Is.EqualTo(2));
            Assert.That(native.X, Is.EqualTo(-2));
            Assert.That(canonical.MatchesLocal(native), Is.True);
            Assert.That(canonical.Same(native), Is.False);
            native.Index++;
            Assert.That(canonical.MatchesLocal(native), Is.False);
            native.Index--;
            native.Group++;
            Assert.That(canonical.MatchesLocal(native), Is.False);
            native.Group--;
            native.Carriageway++;
            Assert.That(canonical.MatchesLocal(native), Is.False);
            native.Carriageway--;
            native.Y = 0.2f;
            Assert.That(canonical.MatchesLocal(native), Is.False);
            native.Y = -0.2f;
            native.X = -2.01f;
            Assert.That(canonical.MatchesLocal(native), Is.False);
        }

        [Test]
        public void GeneratedTurnsCanBeReorderedButNotDroppedOrSubstituted()
        {
            var requested = new[] { Turn(4), Turn(5) };
            Assert.That(TrafficTool.SameLinks(requested, new[] { Turn(5), Turn(4) }), Is.True);
            Assert.That(TrafficTool.SameLinks(requested, Array.Empty<TrafficLink>()), Is.False);
            Assert.That(TrafficTool.SameLinks(requested, new[] { Turn(4) }), Is.False);
            Assert.That(TrafficTool.SameLinks(requested, new[] { Turn(4), Turn(4) }), Is.False);
            var generated = new[] { Turn(4), Turn(5) };
            generated[1].Target.Index++;
            Assert.That(TrafficTool.SameLinks(requested, generated), Is.False);
            generated[1] = Turn(5);
            generated[1].Method = 16;
            Assert.That(TrafficTool.SameLinks(requested, generated), Is.False);
            generated[1] = Turn(5);
            generated[1].Unsafe = false;
            Assert.That(TrafficTool.SameLinks(requested, generated), Is.False);
        }

        [Test]
        public void ExplicitNoTurnsIsNotRemovalOfAnOverride()
        {
            var edit = Connector();
            edit.Links = Array.Empty<TrafficLink>();
            Assert.That(RoundTrip(edit).Links, Is.Empty);
            Assert.That(TrafficTool.SameLinks(edit.Links, null), Is.False);
            edit.Links = null;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Flags = TrafficEdit.Remove;
            Assert.That(RoundTrip(edit).Links, Is.Null);
            edit.BeforeLinks = null;
            Assert.That(edit.IsWellFormed(), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void UnlinkCanOnlyMarkTheVerifiedOriginalJunction(bool courseFirst)
        {
            var edit = Connector();
            edit.Flags = TrafficEdit.Remove;
            edit.Links = null;
            var cmd = Request(RoundTrip(edit));
            if (!courseFirst) cmd.Definitions.Reverse();
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(cmd, true), Is.Null);
            Assert.That(cmd.Definitions[0].OriginalNetId, Is.EqualTo(edit.NodeNetId));
            cmd.Definitions[0].OriginalNetId = edit.EdgeNetId;
            Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
        }

        [Test]
        public void RejectsBareCourseMismatchedToolAndMissingTargetWitnesses()
        {
            var guard = new ToolReplayGuard();
            var cmd = Request(Priority());
            cmd.Definitions.RemoveAt(1);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(Priority());
            cmd.ToolName = "Net Tool";
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.ToolName = TrafficTool.Connector;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(Connector());
            cmd.References.RemoveAll(r => r.NetId == 4);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(Connector());
            cmd.References.RemoveAll(r => r.NetId == 3);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void RejectsMixedJunctionsDuplicateLanesAndSpeculativeApplication()
        {
            var guard = new ToolReplayGuard();
            var cmd = Request(Connector());
            cmd.Definitions[0].NetCourse.Start.EntityNetId = 3;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(Connector());
            cmd.Definitions.Add(cmd.Definitions[1]);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd = Request(Priority());
            cmd.AwaitHost = false;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void RejectsMalformedOrUnknownPayloadBeforeSpawning()
        {
            var edit = Priority();
            edit.Priorities[0].Priority = 4;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Priorities = new[] { Sign(1), Sign(2) };
            Assert.That(edit.IsWellFormed(), Is.False);
            edit = Connector();
            edit.Flags = 255;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Flags = TrafficEdit.Create;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.BeforeLinks = null;
            Assert.That(edit.IsWellFormed(), Is.True);
            edit.Links[0].Target.X = float.NaN;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Links = new[] { Turn(4) };
            edit.Links[0].Method = 1;
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Links = new[] { Turn(4), Turn(4) };
            Assert.That(edit.IsWellFormed(), Is.False);
            edit.Links = new TrafficLink[TrafficEdit.Limit + 1];
            Assert.That(edit.IsWellFormed(), Is.False);
            Assert.That(new ToolExtras { Traffic = Priority(), Layer = 0 }.IsWellFormed(), Is.False);
        }
    }
}
