extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class RouteSyncTests
    {
        private static ToolActionCommand Line() => new()
        {
            SenderId = 2,
            ActionSeq = 1,
            AwaitHost = true,
            ToolName = "Route Tool",
            Definitions =
            {
                new SerializedToolDefinition
                {
                    Prefab = new NetPrefabKey("TransportLinePrefab", "Bus"),
                    RouteColor = new RouteColorDto { R = 17, G = 91, B = 204, A = 222 },
                    RouteWaypoints = new()
                    {
                        new RouteWaypointDto { X = 5, Z = 7, ConnectionNetId = 3 },
                        new RouteWaypointDto { X = 10, Y = 4, Z = 6 },
                        new RouteWaypointDto { X = 5, Z = 7, ConnectionNetId = 3 }
                    }
                }
            },
            References = { new EntityNetIdBinding { NetId = 3, CanonicalKey = "stop" } }
        };

        [Test]
        public void AuthorAndOtherClientsReceiveTheSameColoredLoopWithFreePoint()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var cmd = Line();
            var entry = new ConstructionJournal().Append(cmd, value => MessagePackSerializer.Serialize(value, model));
            Assert.That(entry.Receipt, Is.EqualTo(entry.Action));
            var copy = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(entry.Receipt, model);
            Assert.That(new ToolReplayGuard().GetRejection(copy), Is.Null);
            var def = copy.Definitions[0];
            var c = def.RouteColor;
            Assert.That((c.R, c.G, c.B, c.A), Is.EqualTo(((byte)17, (byte)91, (byte)204, (byte)222)));
            Assert.That(def.RouteWaypoints.ConvertAll(w => w.ConnectionNetId), Is.EqualTo(new ulong[] { 3, 0, 3 }));
            Assert.That(def.RouteWaypoints[1].Y, Is.EqualTo(4f));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EditingRequiresTheLineStopAndPreviousWaypointIdentities(bool hosting)
        {
            var guard = new ToolReplayGuard();
            var cmd = Line();
            var def = cmd.Definitions[0];
            def.Prefab = null;
            def.RouteColor = null;
            def.OriginalNetId = 7;
            def.RouteWaypoints[0].OriginalNetId = 8;
            cmd.References.Add(new EntityNetIdBinding { NetId = 7, CanonicalKey = "line" });
            cmd.References.Add(new EntityNetIdBinding { NetId = 8, CanonicalKey = "waypoint" });
            Assert.That(guard.GetRejection(cmd, hosting), Is.Null);
            foreach (var reference in cmd.References.ToArray())
            {
                cmd.References.Remove(reference);
                Assert.That(guard.GetRejection(cmd, hosting), Does.Contain("identity"));
                cmd.References.Add(reference);
            }
            def.MissingDependency = true;
            Assert.That(guard.GetRejection(cmd, hosting), Does.Contain("dependency"));
        }

        [Test]
        public void NewPointCanBeUnconnectedButStillRequiresHostConfirmationAndRoutePrefab()
        {
            var guard = new ToolReplayGuard();
            var cmd = Line();
            var def = cmd.Definitions[0];
            def.RouteWaypoints = new() { new RouteWaypointDto() };
            cmd.References.Clear();
            Assert.That(guard.GetRejection(cmd), Is.Null);
            cmd.AwaitHost = false;
            Assert.That(guard.GetRejection(cmd, true), Does.Contain("host"));
            cmd.AwaitHost = true;
            def.Prefab = null;
            Assert.That(guard.GetRejection(cmd), Does.Contain("prefab"));
        }

        [Test]
        public void TwoLinesNeverShareAPreviewEvenWhenTheirStopIdsMatch()
        {
            var guard = new ToolReplayGuard();
            var cmd = Line();
            cmd.Definitions.Add(new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() });
            Assert.That(guard.GetRejection(cmd, true), Is.Null);
            var second = Line().Definitions[0];
            second.RouteWaypoints.RemoveAt(2);
            cmd.Definitions.Add(second);
            Assert.That(guard.GetRejection(cmd, true), Does.Contain("Multiple routes"));
            Assert.That(guard.GetRejection(cmd), Does.Contain("Multiple routes"));
            cmd.Definitions.RemoveAt(0);
            Assert.That(guard.GetRejection(cmd), Is.Null);
        }

        [Test]
        public void InvalidPointRejectsTheEntireBatch()
        {
            var guard = new ToolReplayGuard();
            var cmd = Line();
            var points = cmd.Definitions[0].RouteWaypoints;
            cmd.Definitions.Insert(0, new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() });
            foreach (var point in new[]
                     {
                         null, new RouteWaypointDto { X = float.NaN },
                         new RouteWaypointDto { Y = float.PositiveInfinity },
                         new RouteWaypointDto { Z = float.NegativeInfinity }
                     })
            {
                points[1] = point;
                Assert.That(guard.GetRejection(cmd), Does.Contain("waypoint"));
            }
            points.Clear();
            Assert.That(guard.GetRejection(cmd), Does.Contain("waypoints"));
        }

        [Test]
        public void ConcurrentStopEditInvalidatesOnlyRoutesUsingThatStop()
        {
            var journal = new ConstructionJournal();
            journal.Append(new ToolActionCommand
            {
                References = { new EntityNetIdBinding { NetId = 3, CanonicalKey = "stop" } }
            }, _ => Array.Empty<byte>());
            var cmd = Line();
            Assert.That(journal.CheckTargets(cmd, _ => true, out _), Is.EqualTo(ConstructionResult.Rejected));
            var other = Line();
            other.References[0].NetId = 9;
            other.Definitions[0].RouteWaypoints[0].ConnectionNetId = 9;
            other.Definitions[0].RouteWaypoints[2].ConnectionNetId = 9;
            Assert.That(journal.CheckTargets(other, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));
            cmd.BaseRevision = journal.Revision;
            Assert.That(journal.CheckTargets(cmd, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));
        }
    }
}
