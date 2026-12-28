using System.Reflection;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolReplayGuardTests
    {
        [Test]
        public void DemolitionStopsBeforePreviewIfOneOfTenTargetsIsUnknown()
        {
            var guard = new ToolReplayGuard();
            var cmd = new ToolActionCommand { ActionSeq = 17, ToolName = "Bulldoze Tool" };
            for (ulong id = 1; id <= 10; id++)
            {
                cmd.Definitions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    Flags = 4,
                    ObjectDef = new ObjectDefinitionDto { RotW = 1 }
                });
                cmd.References.Add(Reference(id));
            }
            Assert.That(guard.GetRejection(cmd), Is.Null);
            cmd.Definitions[7].OriginalNetId = 0;
            Assert.That(guard.GetRejection(cmd), Does.Contain("original target"));
            cmd.Definitions[7].OriginalNetId = 8;
            cmd.Definitions[7].MissingDeleteDependency = true;
            Assert.That(guard.GetRejection(cmd), Does.Contain("dependency"));
            cmd.Definitions[7].MissingDeleteDependency = false;
            cmd.References.RemoveAt(7);
            Assert.That(guard.GetRejection(cmd), Does.Contain("identity"));
            Assert.That(guard.GetRejection(Road()), Is.Null);
        }

        [Test]
        public void RoadDemolitionRequiresOriginalButAllowsFreeEndpoints()
        {
            var cmd = Road();
            var guard = new ToolReplayGuard();
            cmd.Definitions[0].Flags = 4;
            cmd.Definitions[0].OriginalNetId = 228;
            cmd.References.Add(Reference(228));
            Assert.That(guard.GetRejection(cmd), Is.Null);
            cmd.Definitions[0].NetCourse.Start.EntityNetId = 600;
            Assert.That(guard.GetRejection(cmd), Does.Contain("endpoint"));
        }

        private static ToolActionCommand Road() => new()
        {
            Definitions =
            {
                new SerializedToolDefinition
                {
                    Prefab = new NetPrefabKey("RoadPrefab", "Alley"),
                    NetCourse = new NetCourseDto
                    {
                        Start = new CoursePosDto(),
                        End = new CoursePosDto { PosX = 12f },
                        Length = 12f
                    }
                }
            }
        };

        private static ToolReplayGuard Diverged()
        {
            var guard = new ToolReplayGuard();
            guard.ObserveChecksum(false);
            guard.ObserveChecksum(false);
            return guard;
        }

        private static EntityNetIdBinding Reference(ulong id) => new()
        {
            NetId = id,
            CanonicalKey = ToolBindingMatcher.PositionKey("Node|Alley", (int)id * 100, 0, 0)
        };

        [Test]
        public void DeferredRoadNeedsReferencesEvenBeforeFirstChecksum()
        {
            var guard = new ToolReplayGuard();
            var road = Road();
            road.AwaitHost = true;
            Assert.That(guard.GetRejection(road), Is.Null);
            road.Definitions[0].NetCourse.Start.EntityNetId = 32;
            Assert.That(guard.GetRejection(road), Does.Contain("endpoint"));
            road.References.Add(Reference(32));
            Assert.That(guard.GetRejection(road), Is.Null);
            road.Definitions[0].OwnerNetId = 33;
            Assert.That(guard.GetRejection(road), Does.Contain("identity"));
            road.References.Add(Reference(33));
            Assert.That(guard.GetRejection(road), Is.Null);
            Assert.That(ToolReplayGuard.VerifyDemolition(road, _ => true), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AttachmentHasExactlyOneSourceAndMissingDependenciesFailClosed(bool deferred)
        {
            var guard = new ToolReplayGuard();
            var definition = new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() };
            var cmd = new ToolActionCommand { AwaitHost = deferred, Definitions = { definition } };
            Assert.That(guard.GetRejection(cmd), Is.Null);
            definition.AttachedPrefab = new NetPrefabKey("BuildingPrefab", "School");
            Assert.That(guard.GetRejection(cmd), Is.Null);
            definition.MissingDependency = true;
            Assert.That(guard.GetRejection(cmd), Does.Contain("dependency"));
            definition.MissingDependency = false;
            definition.AttachedPrefab.Name = "";
            Assert.That(guard.GetRejection(cmd), Does.Contain("prefab"));
            definition.AttachedPrefab = new NetPrefabKey("BuildingPrefab", "School");
            definition.AttachedNetId = 77;
            cmd.References.Add(Reference(77));
            Assert.That(guard.GetRejection(cmd), Does.Contain("Ambiguous"));
            definition.AttachedPrefab = null;
            Assert.That(guard.GetRejection(cmd), Is.Null);
        }

        [Test]
        public void BlocksOnlyUnverifiedDependenciesFromSecondMismatchUntilChecksumsMatch()
        {
            var guard = new ToolReplayGuard();
            ToolActionCommand mixed = Road();
            mixed.Definitions[0].NetCourse.End.EntityNetId = 12;
            var building = new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() };
            mixed.Definitions.Insert(0, building);
            var buildingOnly = new ToolActionCommand { Definitions = { building } };
            ToolActionCommand independent = Road();
            independent.References = null;

            guard.ObserveChecksum(false);
            Assert.That(guard.GetRejection(mixed), Is.Null);
            for (int i = 2; i <= 10; i++)
            {
                guard.ObserveChecksum(false);
                Assert.That(guard.ConsecutiveMismatches, Is.EqualTo(i));
                Assert.That(guard.GetRejection(mixed), Is.Not.Null);
                Assert.That(guard.GetRejection(buildingOnly), Is.Null);
                Assert.That(guard.GetRejection(independent), Is.Null);
            }

            guard.ObserveChecksum(true);
            Assert.That(guard.ConsecutiveMismatches, Is.Zero);
            Assert.That(guard.GetRejection(mixed), Is.Null);
            guard.ObserveChecksum(false);
            Assert.That(guard.GetRejection(mixed), Is.Null);
        }

        [Test]
        public void ResetReleasesDependencyCheck()
        {
            ToolReplayGuard guard = Diverged();
            ToolActionCommand cmd = Road();
            cmd.Definitions[0].OriginalNetId = 7;
            cmd.References = null;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            guard.Reset();
            Assert.That(guard.ConsecutiveMismatches, Is.Zero);
            Assert.That(guard.GetRejection(cmd), Is.Null);
        }

        [Test]
        public void EveryDistinctDependencyMustBeCoveredIncludingBothEndpoints()
        {
            ToolReplayGuard guard = Diverged();
            ToolActionCommand cmd = Road();
            SerializedToolDefinition road = cmd.Definitions[0];
            road.OriginalNetId = 1;
            road.OwnerNetId = 2;
            road.AttachedNetId = 3;
            road.NetCourse.Start.EntityNetId = 4;
            road.NetCourse.End.EntityNetId = 5;
            cmd.Definitions.Add(new SerializedToolDefinition { OwnerNetId = 2, AttachedNetId = 6 });
            for (ulong id = 1; id <= 6; id++) cmd.References.Add(Reference(id));
            Assert.That(guard.GetRejection(cmd), Is.Null);

            foreach (EntityNetIdBinding reference in cmd.References)
            {
                ulong original = reference.NetId;
                reference.NetId = 99;
                Assert.That(guard.GetRejection(cmd), Is.Not.Null, $"Missing dependency {original}");
                reference.NetId = original;
            }
        }

        [Test]
        public void AssignedBindingsCannotSupplyAMissingTargetIdentity()
        {
            ToolReplayGuard guard = Diverged();
            var cmd = new ToolActionCommand
            {
                Definitions = { new SerializedToolDefinition { OriginalNetId = 12 } },
                AssignedBindings = { Reference(12) }
            };
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.References.Add(Reference(12));
            Assert.That(guard.GetRejection(cmd), Is.Null);
        }

        [Test]
        public void RejectsMalformedAndDuplicateReferencesAfterDivergence()
        {
            ToolReplayGuard guard = Diverged();
            ToolActionCommand cmd = Road();
            cmd.Definitions[0].NetCourse.Start.EntityNetId = 7;
            cmd.References.Add(null);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.References[0] = Reference(0);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            foreach (string key in new[] { null, "", "  " })
            {
                cmd.References[0] = new EntityNetIdBinding { NetId = 7, CanonicalKey = key };
                Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            }
            cmd.References[0] = Reference(7);
            cmd.References.Add(Reference(7));
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void IndependentCoursesStillRequireValidGeometry()
        {
            ToolReplayGuard guard = Diverged();
            ToolActionCommand cmd = Road();
            NetCourseDto course = cmd.Definitions[0].NetCourse;
            course.Length = -1;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            course.Length = 12;
            course.Start.PosX = float.NaN;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void RejectsMissingDefinitionsAndNullEntries()
        {
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(null), Is.Not.Null);
            Assert.That(guard.GetRejection(new ToolActionCommand { Definitions = null }), Is.Not.Null);
            Assert.That(guard.GetRejection(new ToolActionCommand()), Is.Not.Null);
            ToolActionCommand cmd = Road();
            cmd.Definitions.Add(null);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [Test]
        public void RequiresValidPrefabOrOriginalEntityAndBothEndpoints()
        {
            var guard = new ToolReplayGuard();
            ToolActionCommand cmd = Road();
            SerializedToolDefinition road = cmd.Definitions[0];
            road.Prefab = new NetPrefabKey("RoadPrefab", "");
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            road.Prefab = null;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            road.OriginalNetId = 12;
            Assert.That(guard.GetRejection(cmd), Is.Null);
            road.NetCourse.Start = null;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            road.NetCourse.Start = new CoursePosDto();
            road.NetCourse.End = null;
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        public void RejectsNonFiniteValuesInEveryToolGeometryField(float invalid)
        {
            var guard = new ToolReplayGuard();
            ToolActionCommand cmd = Road();
            NetCourseDto course = cmd.Definitions[0].NetCourse;
            var obj = new ObjectDefinitionDto();
            var owner = new OwnerDefinitionDto();
            var brush = new BrushDefinitionDto { Size = 8, Strength = -1 };
            var zone = new ZoningDto();
            var area = new AreaNodeDto();
            cmd.Definitions.Add(new SerializedToolDefinition { ObjectDef = obj, OwnerDef = owner });
            cmd.Definitions.Add(new SerializedToolDefinition { BrushDef = brush });
            cmd.Definitions.Add(new SerializedToolDefinition { Zoning = zone });
            cmd.Definitions.Add(new SerializedToolDefinition { AreaNodes = new() { area, new(), new() } });
            foreach (object part in new object[] { course, course.Start, course.End, obj, owner, brush, zone, area })
            {
                foreach (PropertyInfo field in part.GetType().GetProperties())
                {
                    if (field.PropertyType != typeof(float)) continue;
                    object original = field.GetValue(part);
                    field.SetValue(part, invalid);
                    Assert.That(guard.GetRejection(cmd), Is.Not.Null, $"{part.GetType().Name}.{field.Name}");
                    field.SetValue(part, original);
                }
            }

            Assert.That(guard.GetRejection(cmd), Is.Null);
        }

        [Test]
        public void BrushAllowsLoweringButRejectsAnInvalidSizeOrNegativeTime()
        {
            var guard = new ToolReplayGuard();
            var brush = new BrushDefinitionDto { Size = 8, Strength = -0.5f };
            var cmd = new ToolActionCommand { Definitions = { new SerializedToolDefinition { BrushDef = brush } } };
            Assert.That(guard.GetRejection(cmd), Is.Null);
            brush.Size = 0;
            Assert.That(guard.GetRejection(cmd), Does.Contain("brush"));
            brush.Size = -1;
            Assert.That(guard.GetRejection(cmd), Does.Contain("brush"));
            brush.Size = 8;
            brush.Time = -1;
            Assert.That(guard.GetRejection(cmd), Does.Contain("brush"));
        }

        [Test]
        public void PermanentDefinitionsCannotBypassThePreview()
        {
            var cmd = Road();
            cmd.Definitions[0].Flags = 1; // CreationFlags.Permanent
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Does.Contain("Permanent"));
        }
    }
}
