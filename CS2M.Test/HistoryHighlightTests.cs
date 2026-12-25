using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class HistoryHighlightTests
    {
        private static ConstructionEvent Capture(ToolActionCommand command)
        {
            var history = new ConstructionHistory();
            history.Record(command, "applied");
            return history.Entries[0];
        }

        [Test]
        public void BuriedCurveUsesActualBezierMidpointAndRetainsNoDefinition()
        {
            var curve = new NetCourseDto
            {
                Ax = 0, Ay = -12, Az = 0, Bx = 0, By = -12, Bz = 40,
                Cx = 80, Cy = -12, Cz = 40, Dx = 80, Dy = -12, Dz = 0
            };
            var row = Capture(new ToolActionCommand
            {
                Definitions = { new SerializedToolDefinition { NetCourse = curve } }
            });
            curve.Dx = 800;
            Assert.That(row.X, Is.EqualTo(40));
            Assert.That(row.Y, Is.EqualTo(-12));
            Assert.That(row.Z, Is.EqualTo(30));
            Assert.That(row.Strokes, Has.Count.EqualTo(1));
            Assert.That(row.Strokes[0].Curved, Is.True);
        }

        [Test]
        public void DemolitionWithoutCourseUsesOriginalEdgeAndIgnoresParent()
        {
            var row = Capture(new ToolActionCommand
            {
                ToolName = "Bulldoze Tool",
                Definitions =
                {
                    new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto { PosX = 404 } },
                    new SerializedToolDefinition { Flags = 4, OriginalNetId = 29 }
                },
                References = { new EntityNetIdBinding { NetId = 29, CanonicalKey = "cm1|1200|-700|3400|2|e30,0|RoadPrefab:Road" } }
            });
            Assert.That(row.Demolition, Is.True);
            Assert.That(row.X, Is.EqualTo(12));
            Assert.That(row.Y, Is.EqualTo(-7));
            Assert.That(row.Z, Is.EqualTo(34));
            Assert.That(row.Strokes, Has.Count.EqualTo(1));
            Assert.That(row.Strokes[0].Curved, Is.False);
        }

        [Test]
        public void DeferredBuildKeepsItsPositionAndConstructionColor()
        {
            var row = Capture(new ToolActionCommand
            {
                AwaitHost = true, ToolName = "Object Tool",
                Definitions = { new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto { PosX = 25 } } }
            });
            Assert.That(row.Demolition, Is.False);
            Assert.That(row.HasPosition, Is.True);
            Assert.That(row.X, Is.EqualTo(25));
        }

        [Test]
        public void DemolishedBuildingKeepsOnlyAssetNameAndHeading()
        {
            var row = Capture(new ToolActionCommand
            {
                AwaitHost = true,
                Definitions = { new SerializedToolDefinition { Flags = 4, OriginalNetId = 6 } },
                References = { new EntityNetIdBinding { NetId = 6, CanonicalKey = "cm1|10|20|30|1|t10,0|BuildingPrefab:Station" } }
            });
            Assert.That(row.LotName, Is.EqualTo("Station"));
            Assert.That(row.LotType, Is.EqualTo("BuildingPrefab"));
            Assert.That(row.LotYaw, Is.EqualTo(System.Math.PI / 2).Within(.0001));
        }

        [Test]
        public void BigEditIsBoundedAndInvalidPointsCannotReachOverlay()
        {
            var cmd = new ToolActionCommand
            {
                Definitions = { new SerializedToolDefinition { NetCourse = new NetCourseDto { Bx = float.NaN, Dx = 10 } } }
            };
            Assert.That(Capture(cmd).HasPosition, Is.False);
            for (int i = 0; i < 1000; i++)
                cmd.Definitions.Add(new SerializedToolDefinition { Zoning = new ZoningDto { Bx = 8, Cx = 8, Cz = 8, Dz = 8 } });
            var row = Capture(cmd);
            Assert.That(row.Strokes, Has.Count.EqualTo(ConstructionEvent.MaxStrokes));
            Assert.That(row.X, Is.EqualTo(4));
            Assert.That(row.Z, Is.EqualTo(4));
        }

        [Test]
        public void RepeatedFocusExtendsLifetimeWithoutRestartingPulse()
        {
            var pulse = new HistoryPulse();
            var row = Capture(new ToolActionCommand
            {
                Definitions = { new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto { PosX = 10 } } }
            });
            pulse.Show(row, 10);
            Assert.That(pulse.Sample(10, out float opacity, out _), Is.True);
            Assert.That(opacity, Is.Zero);
            Assert.That(pulse.Sample(14, out opacity, out float wave), Is.True);
            Assert.That(opacity, Is.GreaterThan(.5f));
            pulse.Show(row, 14);
            Assert.That(pulse.Sample(14, out _, out float nextWave), Is.True);
            Assert.That(nextWave, Is.EqualTo(wave));
            Assert.That(pulse.Sample(18.9, out opacity, out _), Is.True);
            Assert.That(opacity, Is.LessThan(.1f));
            Assert.That(pulse.Sample(19, out _, out _), Is.False);
            Assert.That(pulse.Row, Is.Null);
        }
    }
}
