using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Entities;
using PreviewSelection = CS2M.Systems.ToolSelection.PreviewSelection;

namespace CS2M.Test
{
    public class ToolSelectionTests
    {
        private sealed class TrafficSelection
        {
            public Entity _selectedNode;
            public Entity Hovered => throw new InvalidOperationException();
        }

        private sealed class MarkingSelection
        {
            public sealed class Entry
            {
                public List<Entity> Nodes = new();
                public List<Entity> Edges = new();
            }
            public Entry ActiveEntry { get; set; }
        }

        private sealed class RoadSelection
        {
            public enum State { None, Picker, ManageRoads, ActionSelection, Editing, EditingSingle, EditingNonExistent }
            public sealed class Panel
            {
                public State Mode { get; set; }
                public Entity workingEntity = new() { Index = 42, Version = 1 };
            }
            public Panel roadBuilderUISystem = new();
        }

        private sealed class GizmoSelection
        {
            public Entity m_SelectedEntity = new() { Index = 1, Version = 3 };
            public List<Entity> m_SelectedEntities = new();
        }

        [TestCase("Traffic", "Traffic.Tools.PriorityToolSystem", true)]
        [TestCase("Traffic", "Traffic.Tools.LaneConnectorToolSystem", true)]
        [TestCase("Other", "Traffic.Tools.LaneConnectorToolSystem", false)]
        [TestCase("Traffic", "Traffic.Tools.OtherToolSystem", false)]
        public void PreviewRequiresKnownAssemblyAndTool(string assembly, string name, bool known)
        {
            var source = PreviewSelection.Identify(assembly, name);
            Assert.That(source, Is.EqualTo(known ? PreviewSelection.Source.Traffic : PreviewSelection.Source.Unknown));
        }

        [Test]
        public void TrafficReleasesTargetOnDeselectAndDoesNotInspectUnrelatedProperties()
        {
            var tool = new TrafficSelection { _selectedNode = new Entity { Index = 5, Version = 1 } };
            var reader = new PreviewSelection(tool.GetType(), PreviewSelection.Source.Traffic);
            Assert.That(reader.Read(tool), Is.True);
            Assert.That(reader.Targets, Is.EqualTo(new[] { tool._selectedNode }));
            tool._selectedNode = Entity.Null;
            Assert.That(reader.Read(tool), Is.False);
            Assert.That(reader.Targets, Is.Empty);
            Assert.Throws<MissingFieldException>(() => new PreviewSelection(typeof(GizmoSelection), PreviewSelection.Source.Traffic));
        }

        [Test]
        public void MarkingGroupPreservesOrderAndDoesNotChangeTheNativeLists()
        {
            var a = new Entity { Index = 7, Version = 1 };
            var b = new Entity { Index = 9, Version = 1 };
            var tool = new MarkingSelection { ActiveEntry = new() { Nodes = { a }, Edges = { b, b } } };
            var reader = new PreviewSelection(tool.GetType(), PreviewSelection.Source.Marking);
            Assert.That(reader.Read(tool), Is.True);
            Assert.That(reader.Targets, Is.EqualTo(new[] { a, b }));
            tool.ActiveEntry.Nodes.Clear();
            Assert.That(reader.Read(tool), Is.True);
            Assert.That(reader.Targets, Is.EqualTo(new[] { b }));
            Assert.That(tool.ActiveEntry.Edges, Has.Count.EqualTo(2));
            tool.ActiveEntry = null;
            Assert.That(reader.Read(tool), Is.False);
            Assert.That(reader.Targets, Is.Empty);
        }

        [Test]
        public void OnlyRoadPickerCanFallBackToPointer()
        {
            var tool = new RoadSelection();
            var reader = new PreviewSelection(tool.GetType(), PreviewSelection.Source.Road);
            foreach (RoadSelection.State mode in Enum.GetValues(typeof(RoadSelection.State)))
            {
                tool.roadBuilderUISystem.Mode = mode;
                Assert.That(reader.Read(tool), Is.EqualTo(mode != RoadSelection.State.Picker));
                bool selected = mode is RoadSelection.State.ActionSelection or RoadSelection.State.Editing or
                    RoadSelection.State.EditingSingle;
                Assert.That(reader.Targets, Has.Count.EqualTo(selected ? 1 : 0));
            }
        }

        [Test]
        public void GizmoBoundsSelectionAndKeepsPrimaryFirst()
        {
            var tool = new GizmoSelection();
            var reader = new PreviewSelection(tool.GetType(), PreviewSelection.Source.Gizmo);
            for (int i = 1; i <= 500; i++) tool.m_SelectedEntities.Add(new Entity { Index = i, Version = 3 });
            Assert.That(reader.Read(tool), Is.True);
            Assert.That(reader.Targets, Has.Count.EqualTo(ToolPreviewBatch.MaxPages * ToolPreviewBatch.PageSize / ToolPreviewBatch.Stride));
            Assert.That(reader.Targets[0], Is.EqualTo(tool.m_SelectedEntity));
            Assert.That(reader.Targets, Is.Unique);
            tool.m_SelectedEntity = Entity.Null;
            tool.m_SelectedEntities.Clear();
            Assert.That(reader.Read(tool), Is.False);
            Assert.That(reader.Targets, Is.Empty);
        }

        private static ConstructionReceiver Behind()
        {
            var client = new ConstructionReceiver();
            client.Reset(32);
            for (long revision = 33; revision <= 61; revision++)
            {
                client.Accept(revision);
                client.Complete(revision, revision == 33 ? ConstructionReceiver.IncompleteBindings : null);
            }
            return client;
        }

        private static SelectionTarget Resolve(ulong id) => id switch
        {
            100 => SelectionTarget.Edge(101, 102),
            101 or 102 => SelectionTarget.Node,
            1 or 2 or 3 => SelectionTarget.Object($"detail/{id}"),
            _ => default
        };

        private static EntityNetIdBinding Link(ulong id) => new()
        {
            NetId = id, CanonicalKey = $"key/{id}", Detail = id >= 100 ? $"network/{id}" : null
        };

        private static ToolActionCommand Edit(string tool, SerializedToolDefinition definition, params ulong[] targets)
        {
            var cmd = new ToolActionCommand
            {
                ActionSeq = 9, SenderId = 1, BaseRevision = 32, ToolName = tool,
                AwaitHost = true,
                Definitions = { definition }
            };
            foreach (var id in targets) cmd.References.Add(Link(id));
            return cmd;
        }

        private static ToolActionCommand Alley() => Edit("Net Tool", new SerializedToolDefinition
        {
            Prefab = new NetPrefabKey("RoadPrefab", "Alley"),
            NetCourse = new NetCourseDto
            {
                Start = new CoursePosDto { EntityNetId = 100, SplitPosition = .5f },
                End = new CoursePosDto { PosX = 20 }, Length = 20
            }
        }, 100, 101, 102);

        private static void CheckSelection(ToolActionCommand cmd, ConstructionReceiver client)
        {
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Is.Null);
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, Resolve), Is.True);
            Assert.That(cmd.BaseRevision, Is.EqualTo(61));
            Assert.That(client.AppliedThrough, Is.EqualTo(32));
            Assert.That(client.FailedRevision, Is.EqualTo(33));
            Assert.That(client.FailureReason, Is.EqualTo(ConstructionReceiver.IncompleteBindings));
        }

        [Test]
        public void AlleySplittingAnEdgeUsesBothJunctionsAndKeepsTheOriginalClickOnRetry()
        {
            var client = Behind();
            var cmd = Alley();
            var journal = new ConstructionJournal();
            void Touch(ulong id) => journal.Append(new ToolActionCommand { References = { Link(id) } },
                _ => Array.Empty<byte>());
            while (journal.Revision < 60) Touch(1);
            Touch(102);
            Assert.That(journal.CheckTargets(cmd, _ => true, out var reason), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Does.Contain("#102 changed since revision 32"));
            CheckSelection(cmd, client);
            Assert.That(journal.CheckTargets(cmd, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));

            Touch(101);
            client.Accept(62);
            client.Complete(62);
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, Resolve), Is.False);
            Assert.That(journal.CheckTargets(cmd, _ => true, out reason), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Does.Contain("#101 changed since revision 61"));
        }

        [Test]
        public void NewRoadCanStartAtAProvenNodeAndEndInOpenSpace()
        {
            var cmd = Alley();
            cmd.Definitions[0].NetCourse.Start = new CoursePosDto { EntityNetId = 101 };
            cmd.References.Clear();
            cmd.References.Add(new EntityNetIdBinding
            {
                NetId = 101, CanonicalKey = "node",
                Witness = new RoadWitness { Context = new byte[32], Points = new float[] { 1, 2, 3 } }
            });
            CheckSelection(cmd, Behind());
        }

        [Test]
        public void FreePlacementWithoutWorldReferencesDoesNotNeedANewerRevision()
        {
            var cmd = Alley();
            cmd.Definitions[0].NetCourse.Start = new CoursePosDto();
            cmd.References.Clear();
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Is.Null);
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, Behind(), Resolve), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(32));
        }

        [TestCase("missing junction")]
        [TestCase("missing geometry")]
        [TestCase("missing edge")]
        [TestCase("missing dependency")]
        [TestCase("unresolved owner")]
        [TestCase("gap")]
        [TestCase("queued")]
        public void UnverifiedSelectionKeepsTheAppliedRevision(string scenario)
        {
            var cmd = Alley();
            var client = Behind();
            switch (scenario)
            {
                case "missing junction": cmd.References.RemoveAt(2); break;
                case "missing geometry": cmd.References[1].Detail = null; break;
                case "missing edge": cmd.References.RemoveAt(0); break;
                case "missing dependency": cmd.Definitions[0].MissingDependency = true; break;
                case "unresolved owner":
                    cmd.Definitions.Add(new SerializedToolDefinition { OwnerNetId = 4, ObjectDef = new ObjectDefinitionDto() });
                    cmd.References.Add(Link(4));
                    break;
                case "gap": client.Observe(63); break;
                case "queued": client.Accept(62); break;
            }
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, client, Resolve), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(32));
        }

        [Test]
        public void MixedBatchRequiresTheAttachmentAndOwnerAsWellAsTheRoad()
        {
            var cmd = Alley();
            cmd.Definitions.Add(new SerializedToolDefinition
            {
                ObjectDef = new ObjectDefinitionDto(), OwnerNetId = 1, AttachedNetId = 2
            });
            cmd.References.Add(Link(1));
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, Behind(), Resolve), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(32));
            cmd.References.Add(Link(2));
            CheckSelection(cmd, Behind());
            Assert.That(cmd.References[3].Detail, Is.EqualTo("detail/1"));
            Assert.That(cmd.References[4].Detail, Is.EqualTo("detail/2"));
        }

        [TestCase("Object Tool")]
        [TestCase("Area Tool")]
        [TestCase("Upgrade Tool")]
        [TestCase("Zone Tool")]
        [TestCase("Terrain Tool")]
        public void ExistingTargetGetsItsLiveIdentityAtCapture(string tool)
        {
            var def = new SerializedToolDefinition { OriginalNetId = 1 };
            switch (tool)
            {
                case "Object Tool": def.ObjectDef = new ObjectDefinitionDto(); break;
                case "Area Tool": def.AreaNodes = new() { new(), new() { X = 10 }, new() { Z = 10 } }; break;
                case "Upgrade Tool": def.Upgraded = new UpgradedDto { General = 1 }; break;
                case "Zone Tool": def.Zoning = new ZoningDto(); break;
                case "Terrain Tool": def.BrushDef = new BrushDefinitionDto { Size = 8, Strength = 1 }; break;
            }
            var cmd = Edit(tool, def, 1);
            CheckSelection(cmd, Behind());
            Assert.That(cmd.References[0].Detail, Is.EqualTo("detail/1"));
        }

        [Test]
        public void RouteEditProvesTheLinePreviousWaypointAndConnectedStop()
        {
            var cmd = Edit("Route Tool", new SerializedToolDefinition
            {
                OriginalNetId = 1,
                RouteWaypoints = new()
                {
                    new() { OriginalNetId = 2, ConnectionNetId = 3 },
                    new() { X = 20 },
                    new() { ConnectionNetId = 3 }
                }
            }, 1, 2);
            Assert.That(ToolSelection.TryUseSelectionRevision(cmd, Behind(), Resolve), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(32));
            cmd.References.Add(Link(3));
            CheckSelection(cmd, Behind());
            foreach (var target in cmd.References)
                Assert.That(target.Detail, Is.EqualTo($"detail/{target.NetId}"));
        }

        [TestCase(AreaRemoval.District, "Area Tool")]
        [TestCase(AreaRemoval.Park, "Area Tool")]
        [TestCase(AreaRemoval.ParkAndBuildings, "Area Tool")]
        [TestCase(AreaRemoval.Upgrade, "Upgrade Tool")]
        [TestCase(AreaRemoval.TransportLine, "Route Tool")]
        public void PanelRemovalRequiresItsOwnProof(AreaRemoval removal, string tool)
        {
            var cmd = Edit(tool, new SerializedToolDefinition { OriginalNetId = 1, Flags = 4 }, 1);
            cmd.Removal = removal;
            var client = Behind();
            Assert.That(ToolSelection.TryUsePanelRevision(cmd, client), Is.False);
            Assert.That(cmd.BaseRevision, Is.EqualTo(32));
            cmd.References[0].Detail = "panel proof";
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Is.Null);
            Assert.That(ToolSelection.TryUsePanelRevision(cmd, client), Is.True);
            Assert.That(cmd.BaseRevision, Is.EqualTo(61));
            Assert.That(cmd.References[0].Detail, Is.EqualTo("panel proof"));
            Assert.That(client.AppliedThrough, Is.EqualTo(32));
        }
    }
}
