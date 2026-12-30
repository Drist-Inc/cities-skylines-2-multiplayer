extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.Commands.Data.City;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Helpers;
using CS2M.Systems;
using CS2M.Util;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using MsgPack::MessagePack.Formatters;
using MsgPack::MessagePack.Resolvers;
using NUnit.Framework;

namespace CS2M.Test
{
    public class CoreTests
    {
        [Test]
        public void IgnoreHelper_NestedScopesAndExceptions()
        {
            IgnoreHelper.Instance.ResetIgnore();
            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);

            using (IgnoreHelper.Instance.Scope())
            {
                Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
                Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.True);

                using (IgnoreHelper.Instance.Scope("road"))
                {
                    Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.True);
                    Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.False);
                    Assert.That(IgnoreHelper.Instance.IsIgnored("building"), Is.True);
                }

                Assert.That(IgnoreHelper.Instance.IsIgnored("road"), Is.True);
            }

            Assert.That(IgnoreHelper.Instance.IsIgnored(), Is.False);
        }

        [Test]
        public unsafe void SlicedPacketStream_RoundTripNonAlignedLength()
        {
            const int sliceSize = 100;
            const int payloadLen = 257; // 2 full slices + 57-byte tail slice

            byte[] original = new byte[payloadLen];
            for (int i = 0; i < payloadLen; i++)
            {
                original[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var writerStream = new SlicedPacketStream(sliceSize);
            writerStream.Write(original, 0, original.Length);
            writerStream.Flush();

            var slices = writerStream.GetSlices();
            Assert.That(slices.Count, Is.EqualTo(3));
            Assert.That(slices[0].Length, Is.EqualTo(100));
            Assert.That(slices[1].Length, Is.EqualTo(100));
            Assert.That(slices[2].Length, Is.EqualTo(57));
            Assert.That(writerStream.Length, Is.EqualTo(payloadLen));

            var readerStream = new SlicedPacketStream(sliceSize);
            foreach (byte[] slice in slices)
            {
                Assert.That(readerStream.AppendSlice(slice), Is.True);
            }

            Assert.That(readerStream.Length, Is.EqualTo(payloadLen));

            byte[] output = new byte[payloadLen];
            fixed (byte* ptr = output)
            {
                int read = readerStream.Read(ptr, payloadLen);
                Assert.That(read, Is.EqualTo(payloadLen));
            }

            Assert.That(output, Is.EqualTo(original));
        }

        [Test]
        public void LocaleLoader_ParsesFlatJsonWithEscapes()
        {
            const string sample = "{\n  \"A.Key\": \"Hello\\nWorld\",\n  \"B.Key\": \"Quote: \\\"ok\\\"\",\n  \"RU.Key\": \"Привет\"\n}";
            var dict = LocaleLoader.ParseFlatJsonObject(sample);
            Assert.That(dict["A.Key"], Is.EqualTo("Hello\nWorld"));
            Assert.That(dict["B.Key"], Is.EqualTo("Quote: \"ok\""));
            Assert.That(dict["RU.Key"], Is.EqualTo("Привет"));
        }

        [Test]
        public void RequiredCodeModsAreCheckedBeforeSharingTheMap()
        {
            var client = new PreconditionsCheckCommand { LoadedMods = new() { "Roads", "Extra", "Roads" }, Mods = new() };
            var check = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(check, new(), new() { "Trains", "Roads" }, client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            Assert.That(check.MissingMods, Is.EqualTo(new[] { "Trains" }));
            client.LoadedMods.Add("Trains");
            check = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(check, new(), new() { "Trains", "Roads" }, client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
            client.Mods.Add("ExtraProtocol");
            PreconditionsUtil.CheckMods(check, new(), new(), client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
        }

        [Test]
        public void FailedOrMissingInventoryCannotPassAsAnEmptyList()
        {
            var client = new PreconditionsCheckCommand { Mods = new() };
            var check = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(check, new(), new(), client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.MOD_LIST_UNAVAILABLE));
            client.LoadedMods = new();
            check = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(check, new(), null, client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.MOD_LIST_UNAVAILABLE));
            check = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(check, new(), new(), client);
            Assert.That(check.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
        }

        [Test]
        public void AllPhase1To3Commands_RoundTripSerialize()
        {
            IFormatterResolver resolver = CompositeResolver.Create(
                ColossalResolver.Instance,
                MsgPack::MessagePack.Unity.Extension.UnityBlitResolver.Instance,
                MsgPack::MessagePack.Unity.UnityResolver.Instance,
                StandardResolver.Instance
            );
            var options = MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure();
            var assemblies = new[]
            {
                typeof(CommandBase).Assembly,
                typeof(WorldTransferCommand).Assembly,
            };
            MessagePackSerializerOptions model = options.BetterGraphOf(typeof(CommandBase), assemblies).Build();

            var samples = new CommandBase[]
            {
                new PreconditionsSuccessCommand
                {
                    AssignedPlayerId = 2,
                    ServerUsername = "Host",
                    JoinedPlayerIds = new List<int> { 0, 1 },
                    JoinedPlayerNames = new List<string> { "Host", "Alice" }
                },
                new ClientLevelLoadedCommand { SenderId = 2 },
                new PlayerJoinedCommand { PlayerId = 2, Username = "Bob" },
                new PlayerLeftCommand { PlayerId = 2, Username = "Bob", Reason = "Timeout" },
                new FinishTransactionCommand { SenderId = 1 },
                new SpeedPauseCommand { SelectedSpeed = 2f, FrameIndex = 12345u, IsJoinBarrier = false },
                new SimulationTickCommand { ServerFrameIndex = 999u, SelectedSpeed = 1f, HasMoney = true, PlayerMoney = 500000 },
                new ToolActionCommand
                {
                    ActionSeq = 7,
                    ToolName = "Net Tool",
                    Definitions = new List<SerializedToolDefinition>
                    {
                        new SerializedToolDefinition
                        {
                            Prefab = new NetPrefabKey("RoadPrefab", "Two-Lane Road"),
                            OriginalNetId = 42,
                            Flags = 1u,
                            RandomSeed = 99,
                            NetCourse = new NetCourseDto
                            {
                                Start = new CoursePosDto { EntityNetId = 10, PosX = 1f, PosY = 2f, PosZ = 3f, RotW = 1f },
                                End = new CoursePosDto { EntityNetId = 11, PosX = 10f, PosY = 2f, PosZ = 30f, RotW = 1f },
                                Length = 28.4f
                            },
                            Upgraded = new UpgradedDto { General = 3u, Left = 1u, Right = 2u }
                        }
                    },
                    AssignedBindings = new List<EntityNetIdBinding>
                    {
                        new EntityNetIdBinding { NetId = 101, CanonicalKey = "RoadPrefab:Two-Lane Road|100|200|300" }
                    }
                },
                new EntityNetIdBindCommand
                {
                    ActionSeq = 7,
                    Bindings = new List<EntityNetIdBinding>
                    {
                        new EntityNetIdBinding { NetId = 101, CanonicalKey = "k1" }
                    }
                },
                new TaxRateCommand { Kind = TaxChangeKind.Area, Key = 1, Rate = 12 },
                new ServiceBudgetCommand { ServicePrefab = new NetPrefabKey("ServicePrefab", "Electricity"), Percentage = 110 },
                new ServiceFeeCommand { Resource = 2, Amount = 1.5f },
                new LoanChangeCommand { Amount = 50000 },
                new DevTreePurchaseCommand { NodePrefab = new NetPrefabKey("DevTreeNodePrefab", "Roads") },
                new MapTileUnlockCommand { TileNetId = 77 },
                new PolicyModifyCommand { IsCityTarget = true, PolicyPrefab = new NetPrefabKey("PolicyPrefab", "FreePublicTransport"), Active = true, Adjustment = 0f },
                new CustomNameCommand { IsCityTarget = false, TargetNetId = 55, Name = "New Moscow" },
                new RouteColorCommand { RouteNetId = 88, R = 10, G = 200, B = 50, A = 255 },
                new ServiceDistrictSyncCommand { TargetNetId = 55, DistrictNetIds = new List<ulong> { 10, 20 }, OverlayDistrictNetIds = new List<ulong> { 30 } },
                new VehicleModelSyncCommand { TargetNetId = 88, Models = new List<VehicleModelEntry> { new VehicleModelEntry { Primary = new NetPrefabKey("VehiclePrefab", "Bus01") } } },
                new PlayerCursorCommand { Username = "Alice", ToolName = "Net Tool", PosX = 12f, PosY = 34f, PosZ = 56f },
                new WorldChecksumCommand { RegisteredCount = 500, Hash = 0xDEADBEEFCAFEBABEUL, FrameIndex = 1234u, Money = 250000 },
                new ResyncRequestCommand { SenderId = 1 }
            };

            foreach (CommandBase original in samples)
            {
                byte[] bytes = MessagePackSerializer.Serialize(original, model);
                CommandBase decoded = MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
                Assert.That(decoded, Is.Not.Null, original.GetType().Name);
                Assert.That(decoded.GetType(), Is.EqualTo(original.GetType()), original.GetType().Name);
            }

            // Spot-check deep fields on ToolActionCommand
            byte[] toolBytes = MessagePackSerializer.Serialize(samples[7], model);
            var toolDecoded = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(toolBytes, model);
            Assert.That(toolDecoded.ToolName, Is.EqualTo("Net Tool"));
            Assert.That(toolDecoded.Definitions[0].Prefab.Name, Is.EqualTo("Two-Lane Road"));
            Assert.That(toolDecoded.Definitions[0].NetCourse.End.EntityNetId, Is.EqualTo(11UL));
            Assert.That(toolDecoded.AssignedBindings[0].NetId, Is.EqualTo(101UL));
        }

        // The native Colossal.Version serializer requires Unity's NativeList allocator.
        // Isolate only that unrelated field when exercising the mod lists outside Unity.
        private sealed class EmptyGameVersion : IMessagePackFormatter<Colossal.Version>
        {
            public void Serialize(ref MessagePackWriter writer, Colossal.Version value,
                MessagePackSerializerOptions options) => writer.WriteNil();

            public Colossal.Version Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
            {
                reader.ReadNil();
                return default;
            }
        }

        internal static MessagePackSerializerOptions HandshakeModel()
        {
            var resolver = CompositeResolver.Create(new IMessagePackFormatter[] { new EmptyGameVersion() },
                new IFormatterResolver[] { ColossalResolver.Instance, StandardResolver.Instance });
            return MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(WorldTransferCommand).Assembly)
                .Build();
        }

        [Test]
        public void ModListsRoundTripInBothHandshakeMessages()
        {
            var model = HandshakeModel();
            CommandBase RoundTrip(CommandBase value) =>
                MessagePackSerializer.Deserialize<CommandBase>(MessagePackSerializer.Serialize(value, model), model);
            var offer = new PreconditionsCheckCommand { LoadedMods = new() { "Roads" }, Mods = new() };
            var response = new PreconditionsErrorCommand
            {
                Errors = PreconditionsUtil.Errors.MODS_MISMATCH, MissingMods = new() { "Trains" }
            };
            Assert.That(((PreconditionsCheckCommand)RoundTrip(offer)).LoadedMods, Is.EqualTo(offer.LoadedMods));
            Assert.That(((PreconditionsErrorCommand)RoundTrip(response)).MissingMods, Is.EqualTo(response.MissingMods));
        }
    }
}
