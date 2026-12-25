using System.Reflection;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolReplayGuardTests
    {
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

        [Test]
        public void BlocksMixedCommandFromSecondThroughTenthMismatchUntilChecksumsMatch()
        {
            var guard = new ToolReplayGuard();
            ToolActionCommand mixed = Road();
            var building = new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() };
            mixed.Definitions.Insert(0, building);
            var buildingOnly = new ToolActionCommand { Definitions = { building } };

            guard.ObserveChecksum(false);
            Assert.That(guard.GetRejection(mixed), Is.Null);
            for (int i = 2; i <= 10; i++)
            {
                guard.ObserveChecksum(false);
                Assert.That(guard.ConsecutiveMismatches, Is.EqualTo(i));
                Assert.That(guard.GetRejection(mixed), Is.Not.Null);
                Assert.That(guard.GetRejection(buildingOnly), Is.Null);
            }

            guard.ObserveChecksum(true);
            Assert.That(guard.ConsecutiveMismatches, Is.Zero);
            Assert.That(guard.GetRejection(mixed), Is.Null);
            guard.ObserveChecksum(false);
            Assert.That(guard.GetRejection(mixed), Is.Null);
        }

        [Test]
        public void ResetAllowsNewRoadWithUnassignedEndpointIdsAndZeroRotations()
        {
            var guard = new ToolReplayGuard();
            guard.ObserveChecksum(false);
            guard.ObserveChecksum(false);
            Assert.That(guard.GetRejection(Road()), Is.Not.Null);
            guard.Reset();
            Assert.That(guard.ConsecutiveMismatches, Is.Zero);
            Assert.That(guard.GetRejection(Road()), Is.Null);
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
        public void RejectsNonFiniteValuesInEveryCourseAndEndpointField(float invalid)
        {
            var guard = new ToolReplayGuard();
            ToolActionCommand cmd = Road();
            NetCourseDto course = cmd.Definitions[0].NetCourse;
            foreach (object part in new object[] { course, course.Start, course.End })
            {
                foreach (PropertyInfo field in part.GetType().GetProperties())
                {
                    if (field.PropertyType != typeof(float)) continue;
                    object original = field.GetValue(part);
                    field.SetValue(part, invalid);
                    Assert.That(guard.GetRejection(cmd), Is.Not.Null, field.Name);
                    field.SetValue(part, original);
                }
            }

            Assert.That(guard.GetRejection(cmd), Is.Null);
        }
    }
}
