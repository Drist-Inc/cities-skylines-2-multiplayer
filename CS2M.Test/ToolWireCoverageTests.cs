extern alias ModAssembly;
using System;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Commands;
using CS2M.Commands.Data.City;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Commands.Handler.City;
using CS2M.Networking;
using CS2M.Systems;
using ModAssembly::MessagePack.Attributeless;
using NUnit.Framework;
using Pack = ModAssembly::MessagePack;
using Entity = Unity.Entities.Entity;

namespace CS2M.Test
{
    public class ToolWireCoverageTests
    {
        private CommandInternal _wire;

        [OneTimeSetUp]
        public void BuildModModel()
        {
            // Use the packaged serializer and the mod's graph, without registering
            // global network delegates or starting the game and its mod loader.
            var resolver = Pack.Resolvers.CompositeResolver.Create(
                CS2M.Util.ColossalResolver.Instance, Pack.Unity.Extension.UnityBlitResolver.Instance,
                Pack.Unity.UnityResolver.Instance, Pack.Resolvers.StandardResolver.Instance);
            var builder = Pack.MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure();
            var model = CS2M.Util.MessagePackExtensions.BetterGraphOf(builder, typeof(CommandBase),
                typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly).Build();
#if NET8_0_OR_GREATER
            _wire = (CommandInternal)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CommandInternal));
#else
            _wire = (CommandInternal)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(CommandInternal));
#endif
            typeof(CommandInternal).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(_wire, model);
        }

        private T RoundTrip<T>(T original) where T : CommandBase
        {
            byte[] data = _wire.Serialize(original);
            var buffer = new byte[data.Length + 19];
            data.CopyTo(buffer, 7);
            var copy = _wire.Deserialize(new ArraySegment<byte>(buffer, 7, data.Length));
            Array.Clear(buffer, 0, buffer.Length);
            Assert.That(copy, Is.TypeOf<T>());
            Assert.That(copy, Is.EqualTo(original).UsingPropertiesComparer());
            return (T)copy;
        }

        private ToolActionCommand Replay(ToolActionCommand original)
        {
            var copy = RoundTrip(original);
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(copy, validateDependencies: true), Is.Null, original.ToolName);
            Assert.That(guard.GetRejection(copy), Is.Null, original.ToolName);
            return copy;
        }

        private const ulong Owner = 0x8000000000000001UL;
        private static EntityNetIdBinding Link(ulong id) => new()
        {
            NetId = id, CanonicalKey = $"object-{id}", Detail = $"slot-{id}"
        };

        [Test]
        public void StampKeepsObjectOwnerRoadAndSurfaceInOrderThroughHostCommit()
        {
            var edit = new ToolActionCommand
            {
                SenderId = 3, ActionSeq = uint.MaxValue, ToolName = "Object Tool", AwaitHost = true,
                References = { Link(Owner), Link(2), Link(3), Link(4), Link(5) },
                Definitions =
                {
                    new SerializedToolDefinition
                    {
                        Prefab = new("BuildingPrefab", "Депо"), SubPrefab = new("ObjectPrefab", "Gate"),
                        OwnerNetId = Owner, OriginalNetId = 2, AttachedNetId = 3, RandomSeed = -321, Flags = 524288,
                        ObjectDef = new()
                        {
                            PosX = -1, PosY = 2, PosZ = 3, LocalPosX = 4, LocalPosY = 5, LocalPosZ = -6,
                            ScaleX = 0.8f, ScaleY = 1.1f, ScaleZ = 1.2f,
                            RotX = 0.1f, RotY = -0.2f, RotZ = 0.3f, RotW = 0.92736f,
                            LocalRotX = 0.4f, LocalRotY = 0.3f, LocalRotZ = -0.1f, LocalRotW = 0.86023f,
                            Elevation = -7.5f, Intensity = 0.65f, Age = 0.81f, IsDecoration = true,
                            ParentMesh = -1, GroupIndex = 8, Probability = 79, PrefabSubIndex = 13, ColorVariationNumber = 211
                        },
                        OwnerDef = new()
                        {
                            Prefab = new("BuildingPrefab", "Station"), PosX = 15, PosY = 16, PosZ = 17,
                            RotX = -0.3f, RotY = 0.1f, RotZ = 0.2f, RotW = 0.92736f
                        }
                    },
                    new SerializedToolDefinition
                    {
                        Prefab = new("RoadPrefab", "Access"), OwnerNetId = Owner,
                        NetCourse = new()
                        {
                            Start = new()
                            {
                                EntityNetId = 4, PosX = -8, PosY = 9, PosZ = 10,
                                RotX = 0.2f, RotY = -0.3f, RotZ = 0.1f, RotW = 0.92736f,
                                ElevX = -1, ElevY = 2, CourseDelta = 0.2f, SplitPosition = 0.25f, Flags = 3, ParentMesh = 6
                            },
                            End = new()
                            {
                                EntityNetId = 5, PosX = 17, PosY = 18, PosZ = 19,
                                RotX = -0.1f, RotY = 0.4f, RotZ = 0.3f, RotW = 0.86023f,
                                ElevX = 3, ElevY = -4, CourseDelta = 0.9f, SplitPosition = 0.75f, Flags = 8, ParentMesh = -1
                            },
                            Ax = -8, Ay = 9, Az = 10, Bx = 11, By = 12, Bz = 13,
                            Cx = 14, Cy = 15, Cz = 16, Dx = 17, Dy = 18, Dz = 19,
                            ElevX = -3, ElevY = 7, Length = 29.125f, FixedIndex = 11
                        },
                        Upgraded = new() { General = 0x80000001, Left = 32, Right = 128 },
                        Extras = new() { LocalCurve = new[] { -1f, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 } }
                    },
                    new SerializedToolDefinition
                    {
                        Prefab = new("SurfacePrefab", "Grass"), OwnerNetId = Owner,
                        AreaNodes = new()
                        {
                            new() { X = 11, Y = -12, Z = 13, Elevation = -0.5f },
                            new() { X = 14, Y = 15, Z = 16, Elevation = 0.25f },
                            new() { X = 17, Y = 18, Z = 22, Elevation = 1.5f }
                        },
                        Extras = new()
                        {
                            Layer = 2, LocalNodes = new LocalNodeDto[]
                            {
                                new() { X = 2, Y = 3, Z = 4, ParentMesh = 5 },
                                new() { X = 6, Y = 7, Z = 8, ParentMesh = -1 },
                                new() { X = 9, Y = 10, Z = 11, ParentMesh = 12 }
                            }
                        }
                    }
                }
            };
            ToolActionCommand host = Replay(edit);
            host.AssignedBindings.Add(Link(100));
            host.AssignedBindings.Add(Link(101));
            host.Decorations = new()
            {
                new() { Id = 101, OwnerId = 100, Prefab = "Sign", X = 15, Y = -2, Z = 23,
                    Qx = 0.3f, Qy = 0.1f, Qz = 0.2f, Qw = 0.92736f }
            };
            var entry = new ConstructionJournal().Append(host, _wire.Serialize);
            Assert.That(_wire.Deserialize(entry.Receipt), Is.EqualTo(host).UsingPropertiesComparer());
            Assert.That(_wire.Deserialize(entry.Action), Is.EqualTo(host).UsingPropertiesComparer());
        }

        [Test]
        public void SecondaryToolInputSurvivesHostValidationAndNetworkReplay()
        {
            var input = new ToolInputOverrides { InvertBrushFrame = 41, DezoneFrame = 73 };
            var brush = new BrushDefinitionDto
            {
                ToolPrefab = new("TerrainToolPrefab", "Shift"), LineAx = 1, LineAy = 2, LineAz = -3,
                LineBx = 4, LineBy = 5, LineBz = 6, Angle = 0.625f, Size = 24,
                Strength = input.BrushStrength(0.75f, 41), Time = 0.05f,
                TargetX = -7, TargetY = 8, TargetZ = 9, StartX = 10, StartY = 11, StartZ = 12
            };
            var terrain = Replay(new ToolActionCommand
            {
                SenderId = 1, ActionSeq = 2, BaseRevision = 0x100000001L, ToolName = "Terrain Tool", AwaitHost = true,
                Definitions = { new() { Prefab = new("BrushPrefab", "Round"), BrushDef = brush } }
            });
            Assert.That(terrain.Definitions[0].BrushDef.Strength, Is.EqualTo(-0.75f));
            var zone = Replay(new ToolActionCommand
            {
                SenderId = 1, ActionSeq = 3, ToolName = "Zone Tool", AwaitHost = true, References = { Link(Owner) },
                Definitions =
                {
                    new()
                    {
                        Prefab = new("ZonePrefab", "Office"), OriginalNetId = Owner,
                        Zoning = new()
                        {
                            Ax = 1, Ay = 2, Az = -3, Bx = 4, By = 5, Bz = 6, Cx = 7, Cy = 8, Cz = 9,
                            Dx = 10, Dy = 11, Dz = 12, Flags = input.ZoneFlags(16 | 4, 73)
                        }
                    }
                }
            });
            Assert.That(zone.Definitions[0].Zoning.Flags, Is.EqualTo(16u | 8u | 32u));
        }

        [Test]
        public void RoadAndServiceUpgradesPreserveReferencesAndPrefabAttachments()
        {
            var edge = Link(Owner);
            edge.Witness = new RoadWitness { Context = new byte[32], Points = new[] { 13.25f, -2f, 4f } };
            edge.Witness.Context[31] = 217;
            Replay(new ToolActionCommand
            {
                SenderId = 5, ActionSeq = 6, ToolName = "Net Tool", AwaitHost = true, References = { edge },
                Definitions =
                {
                    new()
                    {
                        OriginalNetId = Owner, Flags = 16, Upgraded = new() { Left = 4, Right = 8, General = 16 },
                        Extras = new()
                        {
                            Replacements = new SubReplacementDto[]
                            {
                                new() { Type = 1, AgeMask = 7, Side = -1, Prefab = new("ObjectPrefab", "Oak") }
                            },
                            ColorChannels = new[] { .1f, .2f, .3f, 1, .4f, .5f, .6f, .9f, .7f, .8f, .9f, .5f }
                        }
                    }
                }
            });
            Replay(new ToolActionCommand
            {
                SenderId = 5, ActionSeq = 7, ToolName = "Upgrade Tool", AwaitHost = true, References = { Link(Owner) },
                Definitions = { new() { OwnerNetId = Owner, Flags = 16, Prefab = new("ObjectPrefab", "Wing"),
                    AttachedPrefab = new("BuildingPrefab", "Clinic"), ObjectDef = new() { RotW = 1 } } }
            });
        }

        [Test]
        public void ExistingWaypointKeepsItsOwnIdentityAndItsStopWhenMoved()
        {
            Replay(new ToolActionCommand
            {
                SenderId = 3, ActionSeq = 19, ToolName = "Route Tool", AwaitHost = true,
                References = { Link(Owner), Link(7), Link(8) },
                Definitions =
                {
                    new()
                    {
                        OriginalNetId = Owner, RouteColor = new() { R = 17, G = 91, B = 204, A = 222 },
                        RouteWaypoints = new()
                        {
                            new() { X = -2, Y = 3, Z = 4, OriginalNetId = 7, ConnectionNetId = 8 },
                            new() { X = 5, Y = 6, Z = 7 }
                        }
                    }
                }
            });
        }

        [Test]
        public void DemolitionCannotLoseAnUnresolvedDependencyInTransit()
        {
            var removal = new ToolActionCommand
            {
                SenderId = 3, ActionSeq = 4, ToolName = "Area Tool", Removal = AreaRemoval.ParkAndBuildings,
                AwaitHost = true, References = { Link(Owner) }, Definitions = { new() { OriginalNetId = Owner, Flags = 4 } }
            };
            Replay(removal);
            removal.ToolName = "Bulldoze Tool";
            removal.Removal = AreaRemoval.None;
            Replay(removal);
            var definition = removal.Definitions[0];
            definition.MissingDeleteDependency = true;
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(RoundTrip(removal), true), Does.Contain("demolition"));
            definition.MissingDependency = true;
            Assert.That(guard.GetRejection(RoundTrip(removal), true), Does.Contain("dependency"));
        }

        [Test]
        public void SelectionKeepsEmptyAndAbsentDistrictListsDistinct()
        {
            RoundTrip(new MapTileUnlockCommand { SenderId = 6, TileNetId = Owner });
            var selection = new ServiceDistrictSyncCommand
            {
                SenderId = 6, TargetNetId = Owner, DistrictNetIds = new() { 5, 9 }, OverlayDistrictNetIds = new() { 10 }
            };
            var changed = RoundTrip(selection);
            Entity Resolve(ulong id) => new() { Index = (int)id + 100, Version = 1 };
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(changed.DistrictNetIds, Resolve, out var districts), Is.True);
            Assert.That(districts, Is.EqualTo(new[] { Resolve(5), Resolve(9) }));
            selection.DistrictNetIds.Clear();
            selection.OverlayDistrictNetIds = null;
            var clear = RoundTrip(selection);
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(clear.DistrictNetIds, Resolve, out districts), Is.True);
            Assert.That(districts, Is.Empty);
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(clear.OverlayDistrictNetIds, Resolve, out var overlay), Is.True);
            Assert.That(overlay, Is.Null);
        }

        [Test]
        public void LinePanelKeepsColorAndResolvesTheSecondaryModelInItsOwnSlot()
        {
            RoundTrip(new RouteColorCommand { SenderId = 3, RouteNetId = Owner, R = 28, G = 190, B = 254, A = 150 });
            var command = RoundTrip(new VehicleModelSyncCommand
            {
                SenderId = 3, TargetNetId = Owner,
                Models = new() { new() { Secondary = new("VehiclePrefab", "Tram") } }
            });
            var tram = new Entity { Index = 17, Version = 2 };
            Entity Resolve(NetPrefabKey key) => key.Name == "Tram" ? tram : Entity.Null;
            Assert.That(VehicleModelSyncHandler.TryResolveModels(command.Models, Resolve, out var models), Is.True);
            Assert.That(models, Is.EqualTo(new[] { (Entity.Null, tram) }));
        }

        [Test]
        public void WorldBlockCannotReadTheLastByteFromOutsideTheReceivedSegment()
        {
            var block = new WorldTransferCommand
            {
                SenderId = 2, Kind = WorldTransferKind.Block, TransferId = 42, BlockIndex = 5,
                Payload = new byte[WorldDownload.BlockSize]
            };
            block.Payload[0] = 137;
            block.Payload[block.Payload.Length - 1] = 255;
            RoundTrip(block);

            byte[] bytes = _wire.Serialize(block);
            var buffer = new byte[bytes.Length + 7];
            bytes.CopyTo(buffer, 7);
            // The final byte still exists in the backing array, but was not received.
            var truncated = new ArraySegment<byte>(buffer, 7, bytes.Length - 1);
            Assert.Throws<Pack.MessagePackSerializationException>(() => _wire.Deserialize(truncated));
        }
    }
}
