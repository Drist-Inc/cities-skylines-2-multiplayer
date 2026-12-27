using System;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class NetworkDemolitionTests
    {
        private static ConstructionReceiver Behind()
        {
            var client = new ConstructionReceiver();
            client.Reset(7);
            client.Accept(8);
            client.Complete(8, "Missing object");
            client.Accept(9);
            client.Complete(9);
            return client;
        }

        private static EntityNetIdBinding Link(ulong id) => new()
        {
            NetId = id, CanonicalKey = $"pipe/{id}", Detail = $"connections/{id}"
        };

        private static ToolActionCommand Pipe() => new()
        {
            BaseRevision = 7, ActionSeq = 35, SenderId = 1, AwaitHost = true, ToolName = "Bulldoze Tool",
            Definitions = { new SerializedToolDefinition
            {
                OriginalNetId = 100, Flags = 4,
                NetCourse = new NetCourseDto
                {
                    Start = new CoursePosDto { EntityNetId = 101, PosY = -8 },
                    End = new CoursePosDto { EntityNetId = 102, PosY = -8 }
                }
            } },
            References = { Link(100), Link(101), Link(102) }
        };

        private static SelectionTarget Endpoints(ulong id) => id switch
        {
            100 => SelectionTarget.Edge(101, 102),
            101 or 102 or 104 => SelectionTarget.Node,
            _ => default
        };

        [TestCase(true)]
        [TestCase(false)]
        public void NewClickUsesCheckedJunctionsWithoutAcknowledgingAnEarlierFailedReplay(bool course)
        {
            var client = Behind();
            var cmd = Pipe();
            if (!course) cmd.Definitions[0].NetCourse = null;
            var journal = new ConstructionJournal();
            void Touch(ulong id) => journal.Append(new ToolActionCommand { References = { Link(id) } },
                _ => new byte[1]);
            for (ulong i = 1; i <= 8; i++) Touch(i);
            Touch(102);
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Is.Null);
            Assert.That(journal.CheckTargets(cmd, _ => true, out var reason), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Does.Contain("#102 changed since revision 7"));
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, Endpoints), Is.True);
            Assert.That(cmd.BaseRevision, Is.EqualTo(9));
            Assert.That(client.AppliedThrough, Is.EqualTo(7));
            Assert.That(client.FailedRevision, Is.EqualTo(8));
            Assert.That(journal.CheckTargets(cmd, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));

            Touch(101);
            client.Accept(10);
            client.Complete(10);
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, Endpoints), Is.False);
            Assert.That(journal.CheckTargets(cmd, _ => true, out var conflict), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(conflict, Does.Contain("#101 changed since revision 9"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AdjacentSegmentsShareOneJunctionAndRequireBothOuterNodes(bool complete)
        {
            var cmd = Pipe();
            cmd.Definitions.Add(new SerializedToolDefinition { OriginalNetId = 103, Flags = 4 });
            cmd.References.Add(Link(103));
            if (complete) cmd.References.Add(Link(104));
            var changed = ToolSelection.TryUseSelectionRevision(cmd, Behind(),
                id => id == 103 ? SelectionTarget.Edge(102, 104) : Endpoints(id));
            Assert.That(changed, Is.EqualTo(complete));
            Assert.That(cmd.BaseRevision, Is.EqualTo(complete ? 9 : 7));
        }

        [TestCase("gap")]
        [TestCase("queued")]
        [TestCase("missing node")]
        [TestCase("missing detail")]
        [TestCase("missing edge")]
        [TestCase("detached endpoint")]
        [TestCase("wrong endpoint")]
        [TestCase("same endpoint")]
        [TestCase("mixed batch")]
        [TestCase("building")]
        [TestCase("owner")]
        [TestCase("zoning")]
        [TestCase("upgrade")]
        [TestCase("unresolved")]
        [TestCase("replay")]
        [TestCase("non-authoritative")]
        [TestCase("other tool")]
        public void NeverMovesAnUnprovenSelectionForward(string scenario)
        {
            var client = Behind();
            var cmd = Pipe();
            var def = cmd.Definitions[0];
            Func<ulong, SelectionTarget> endpoints = Endpoints;
            switch (scenario)
            {
                case "gap": client.Observe(11); break;
                case "queued": client.Accept(10); break;
                case "missing node": cmd.References.RemoveAt(2); break;
                case "missing detail": cmd.References[0].Detail = ""; break;
                case "missing edge": endpoints = _ => default; break;
                case "detached endpoint": endpoints = id => id == 100 ? SelectionTarget.Edge(101, 0) : Endpoints(id); break;
                case "wrong endpoint": def.NetCourse.End.EntityNetId = 101; break;
                case "same endpoint": endpoints = id => id == 100 ? SelectionTarget.Edge(101, 101) : Endpoints(id); break;
                case "mixed batch": cmd.Definitions.Add(new SerializedToolDefinition()); break;
                case "building": def.ObjectDef = new ObjectDefinitionDto(); break;
                case "owner": def.OwnerNetId = 11; break;
                case "zoning": def.Zoning = new ZoningDto(); break;
                case "upgrade": def.Flags |= 8; break;
                case "unresolved": def.MissingDeleteDependency = true; break;
                case "replay": cmd.Revision = 8; break;
                case "non-authoritative": cmd.AwaitHost = false; break;
                case "other tool": cmd.ToolName = "Net Tool"; break;
            }
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, endpoints), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(7));
        }
    }
}
