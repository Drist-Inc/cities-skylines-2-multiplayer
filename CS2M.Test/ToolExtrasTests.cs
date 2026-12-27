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
    public class ToolExtrasTests
    {
        private static SubReplacementDto Tree(sbyte side) => new()
        {
            Type = 1, Side = side, AgeMask = 5, Prefab = new NetPrefabKey("ObjectPrefab", "Oak")
        };

        private static ToolActionCommand RoundTrip(params SerializedToolDefinition[] definitions)
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var command = new ToolActionCommand { ToolName = "Net Tool", AwaitHost = true };
            command.Definitions.AddRange(definitions);
            byte[] data = MessagePackSerializer.Serialize<CommandBase>(command, model);
            return (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(data, model);
        }

        [Test]
        public void RoadUpgradePreservesSignedSidesAgeColorAndLocalCurve()
        {
            var extra = new ToolExtras
            {
                Replacements = new[] { Tree(-1), Tree(0), Tree(1) },
                ColorChannels = new[] { 1f, 0.1f, 0.2f, 1f, 0.3f, 0.4f, 0.5f, 0.75f, 0.6f, 0.7f, 0.8f, 0.5f },
                LocalCurve = new[] { -1f, 0f, 4f, 2f, 5f, 6f, 3f, -2f, 8f, 4f, 0f, 10f }
            };
            var command = RoundTrip(new SerializedToolDefinition { Upgraded = new UpgradedDto(), Extras = extra });
            var decoded = command.Definitions[0].Extras;
            Assert.That(decoded.IsWellFormed(), Is.True);
            Assert.That(decoded.Replacements, Has.Length.EqualTo(3));
            for (int i = 0; i < 3; i++)
            {
                var row = decoded.Replacements[i];
                Assert.That(row.Prefab.TypeName, Is.EqualTo("ObjectPrefab"));
                Assert.That(row.Prefab.Name, Is.EqualTo("Oak"));
                Assert.That(row.Side, Is.EqualTo(i - 1));
                Assert.That(row.Type, Is.EqualTo(1));
                Assert.That(row.AgeMask, Is.EqualTo(5));
            }
            Assert.That(decoded.LocalCurve, Is.EqualTo(extra.LocalCurve));
            Assert.That(decoded.ColorChannels, Is.EqualTo(extra.ColorChannels));
            Assert.That(decoded.Layer, Is.Null);
            Assert.That(ToolExtras.CanResolve(decoded, null), Is.False);
        }

        [Test]
        public void UnavailableTableRejectsReferencesButAllowsRemovingTheLastTree()
        {
            var data = new ToolExtras { Replacements = new[] { Tree(-1) } };
            Assert.That(data.IsWellFormed(), Is.True);
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data.Replacements = Array.Empty<SubReplacementDto>();
            Assert.That(ToolExtras.CanResolve(data, null), Is.True);
        }

        [Test]
        public void RemovingAllTreesRetainsAnExplicitEmptyBufferAndDistinguishesAbsentLayer()
        {
            var command = RoundTrip(new SerializedToolDefinition(),
                new SerializedToolDefinition { Extras = new ToolExtras { Replacements = Array.Empty<SubReplacementDto>() } },
                new SerializedToolDefinition { Extras = new ToolExtras { Layer = 0 } });
            Assert.That(command.Definitions[0].Extras, Is.Null);
            Assert.That(ToolExtras.CanResolve(null, null), Is.True);
            var clear = command.Definitions[1].Extras;
            Assert.That(clear.Replacements, Is.Empty);
            Assert.That(clear.Layer, Is.Null);
            Assert.That(ToolExtras.CanResolve(clear, null), Is.True);
            Assert.That(command.Definitions[2].Extras.Layer, Is.EqualTo(0));
            Assert.That(command.Definitions[2].Extras.Replacements, Is.Null);
        }

        [Test]
        public void AreaKeepsSurfaceAndOwnerRelativeMeshSlots()
        {
            var command = RoundTrip(new SerializedToolDefinition
            {
                Extras = new ToolExtras
                {
                    Layer = 2,
                    LocalNodes = new[]
                    {
                        new LocalNodeDto { X = 0.25f, Y = -1.5f, Z = 2, ParentMesh = -1 },
                        new LocalNodeDto { X = 8, Y = 4, Z = -0.5f, ParentMesh = 6 },
                        new LocalNodeDto { X = 3, Z = 5, ParentMesh = 7 }
                    }
                }
            });
            var data = command.Definitions[0].Extras;
            Assert.That(ToolExtras.CanResolve(data, null), Is.True);
            Assert.That(data.Layer, Is.EqualTo(2));
            Assert.That(data.LocalNodes, Has.Length.EqualTo(3));
            Assert.That(data.LocalNodes[0].X, Is.EqualTo(0.25f));
            Assert.That(data.LocalNodes[0].Y, Is.EqualTo(-1.5f));
            Assert.That(data.LocalNodes[0].ParentMesh, Is.EqualTo(-1));
            Assert.That(data.LocalNodes[1].Z, Is.EqualTo(-0.5f));
            Assert.That(data.LocalNodes[1].ParentMesh, Is.EqualTo(6));
        }

        [Test]
        public void RejectsInvalidGeometryAndLayerBeforeSpawn()
        {
            var data = new ToolExtras { LocalNodes = Array.Empty<LocalNodeDto>() };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data.LocalNodes = new LocalNodeDto[] { null };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data.LocalNodes[0] = new LocalNodeDto { Z = float.NaN };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data = new ToolExtras { Layer = 3 };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data = new ToolExtras { LocalCurve = new float[11] };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data.LocalCurve = new float[12];
            data.LocalCurve[11] = float.PositiveInfinity;
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data = new ToolExtras { ColorChannels = new float[13] };
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
            data.ColorChannels = new float[12];
            data.ColorChannels[0] = float.NaN;
            Assert.That(ToolExtras.CanResolve(data, null), Is.False);
        }

        [Test]
        public void RejectsAmbiguousTreeStateAndMissingPrefab()
        {
            var data = new ToolExtras { Replacements = new[] { Tree(1), Tree(1) } };
            Assert.That(data.IsWellFormed(), Is.False);
            data.Replacements[1] = Tree(-2);
            Assert.That(data.IsWellFormed(), Is.False);
            data.Replacements[1] = Tree(-1);
            data.Replacements[1].Type = 0;
            Assert.That(data.IsWellFormed(), Is.False);
            data.Replacements[1] = Tree(-1);
            data.Replacements[1].AgeMask = 32;
            Assert.That(data.IsWellFormed(), Is.False);
            data.Replacements[1] = Tree(-1);
            data.Replacements[1].Prefab = null;
            Assert.That(data.IsWellFormed(), Is.False);
            data.Replacements[1] = null;
            Assert.That(data.IsWellFormed(), Is.False);
        }
    }
}
