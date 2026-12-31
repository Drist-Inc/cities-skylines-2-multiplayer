extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Commands.Data.Tools;
using CS2M.Commands.Handler.City;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Entities;
using Junction = Game.Prefabs.CompositionFlags.General;

namespace CS2M.Test
{
    public class CityManagementTests
    {
        private static Entity Local(int index) => new() { Index = index, Version = 1 };

        [TestCase(typeof(TaxRateHandler))]
        [TestCase(typeof(ServiceBudgetHandler))]
        [TestCase(typeof(ServiceFeeHandler))]
        [TestCase(typeof(RouteColorHandler))]
        [TestCase(typeof(MapTilePurchaseHandler))]
        [TestCase(typeof(CS2M.Injections.MapTilePurchasePatch))]
        public void ReplayDelegatesBindToInstalledGameMethods(Type handler)
        {
            Assert.DoesNotThrow(() => RuntimeHelpers.RunClassConstructor(handler.TypeHandle));
        }

        [Test]
        public void TotalRateAndCityRenameUseTheExistingPacketTypes()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(TaxRateCommand).Assembly)
                .Build();
            CommandBase Copy(CommandBase command) => MessagePackSerializer.Deserialize<CommandBase>(
                MessagePackSerializer.Serialize(command, model), model);

            var total = (TaxRateCommand)Copy(new TaxRateCommand { Kind = TaxChangeKind.Total, Rate = 12 });
            Assert.That((int)total.Kind, Is.EqualTo(5));
            Assert.That(total.Rate, Is.EqualTo(12));
            Assert.That(TaxRateHandler.TryGetTarget(total, out var area, out var resource), Is.True);
            Assert.That((area, resource), Is.EqualTo((0, -1)));

            var name = (CustomNameCommand)Copy(new CustomNameCommand { IsCityTarget = true, Name = "Новый город" });
            Assert.That(name.IsCityTarget, Is.True);
            Assert.That(name.TargetNetId, Is.Zero);
            Assert.That(name.Name, Is.EqualTo("Новый город"));
            var street = (CustomNameCommand)Copy(new CustomNameCommand
            {
                StreetEdges = new ulong[] { 8, 41, ulong.MaxValue }, Name = "Лесная улица"
            });
            Assert.That(street.StreetEdges, Is.EqualTo(new ulong[] { 8, 41, ulong.MaxValue }));
            Assert.That(street.Name, Is.EqualTo("Лесная улица"));
            Assert.That(CustomNameHandler.HasSingleTarget(street), Is.True);
            street.TargetNetId = 8;
            Assert.That(CustomNameHandler.HasSingleTarget(street), Is.False);
            street.TargetNetId = 0;
            street.IsCityTarget = true;
            Assert.That(CustomNameHandler.HasSingleTarget(street), Is.False);
            Assert.That(new CustomNameHandler().RelayOnServer, Is.False);
        }

        [Test]
        public void StreetRenameRequiresTheSameCompleteSetOfEdges()
        {
            var local = new ulong[] { 12, 3, 5 };
            Assert.That(StreetName.Normalize(local), Is.True);
            Assert.That(StreetName.Matches(new ulong[] { 3, 5, 12 }, local), Is.True);
            Assert.That(StreetName.Matches(new ulong[] { 3, 5 }, local), Is.False);
            Assert.That(StreetName.Matches(new ulong[] { 3, 5, 12, 42 }, local), Is.False);
            Assert.That(StreetName.Matches(new ulong[] { 3, 5, 10 }, local), Is.False);
            Assert.That(StreetName.Matches(new ulong[] { 3, 3, 12 }, local), Is.False);
            Assert.That(StreetName.Matches(local, null), Is.False);
            Assert.That(StreetName.Normalize(Array.Empty<ulong>()), Is.False);
            Assert.That(StreetName.Normalize(new ulong[] { 0, 5 }), Is.False);
            Assert.That(StreetName.Normalize(new ulong[] { 3, 5, 3 }), Is.False);
        }

        [Test]
        public void JunctionUpgradePreservesTrafficLightsStopAndExplicitRemoval()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var guard = new ToolReplayGuard();
            foreach (var flags in new[] { Junction.TrafficLights, Junction.RemoveTrafficLights, Junction.AllWayStop, (Junction)0 })
            {
                var change = new ToolActionCommand
                {
                    SenderId = 1, ActionSeq = 10, ToolName = "Net Tool", AwaitHost = true,
                    References = { new() { NetId = 12, CanonicalKey = "junction" } },
                    Definitions = { new()
                    {
                        OriginalNetId = 12, Flags = (uint)Game.Tools.CreationFlags.Upgrade,
                        Upgraded = new UpgradedDto { General = (uint)flags }
                    } }
                };
                var bytes = MessagePackSerializer.Serialize<CommandBase>(change, model);
                var received = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
                Assert.That(guard.GetRejection(received, validateDependencies: true), Is.Null);
                Assert.That(received.Definitions[0].Upgraded.General, Is.EqualTo((uint)flags));
                received.References.Clear();
                Assert.That(guard.GetRejection(received, validateDependencies: true), Is.Not.Null);
            }
        }

        [TestCase(TaxChangeKind.Area, 4, 0L, 4, -1)]
        [TestCase(TaxChangeKind.ResidentialJobLevel, 0, 0L, 1, 0)]
        [TestCase(TaxChangeKind.ResidentialJobLevel, 4, 0L, 1, 4)]
        [TestCase(TaxChangeKind.CommercialResource, 0, 8L, 2, 3)]
        [TestCase(TaxChangeKind.IndustrialResource, 0, 1L << 40, 3, 40)]
        [TestCase(TaxChangeKind.OfficeResource, 0, 1L << 35, 4, 35)]
        public void TaxPanelUsesIndicesForJobLevelsAndResourceMasks(TaxChangeKind kind, int key, long mask,
            int expectedArea, int expectedResource)
        {
            var cmd = new TaxRateCommand { Kind = kind, Key = key, ResourceKey = mask };
            Assert.That(TaxRateHandler.TryGetTarget(cmd, out var area, out var resource), Is.True);
            Assert.That((area, resource), Is.EqualTo((expectedArea, expectedResource)));
        }

        [TestCase(TaxChangeKind.Area, 0, 0L)]
        [TestCase(TaxChangeKind.Area, 257, 0L)]
        [TestCase(TaxChangeKind.ResidentialJobLevel, -1, 0L)]
        [TestCase(TaxChangeKind.ResidentialJobLevel, 5, 0L)]
        [TestCase(TaxChangeKind.CommercialResource, 0, 0L)]
        [TestCase(TaxChangeKind.IndustrialResource, 0, 3L)]
        [TestCase(TaxChangeKind.OfficeResource, 0, 1L << 41)]
        [TestCase((TaxChangeKind)255, 0, 0L)]
        public void InvalidTaxKeysCannotIndexTheNativeRates(TaxChangeKind kind, int key, long mask)
        {
            var cmd = new TaxRateCommand { Kind = kind, Key = key, ResourceKey = mask };
            Assert.That(TaxRateHandler.TryGetTarget(cmd, out _, out _), Is.False);
        }

        [Test]
        public void DistrictReplacementDistinguishesAbsentEmptyAndUnresolved()
        {
            Entity Resolve(ulong id) => id == 8 ? Entity.Null : Local((int)id);
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(null, Resolve, out var result), Is.True);
            Assert.That(result, Is.Null);
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(new(), Resolve, out result), Is.True);
            Assert.That(result, Is.Empty);
            var ids = new List<ulong> { 7, 3 };
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(ids, Resolve, out result), Is.True);
            Assert.That(result, Is.EqualTo(new[] { Local(7), Local(3) }));
            ids.Add(8);
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(ids, Resolve, out result), Is.False);
            Assert.That(result, Is.Null);
            ids[2] = 0;
            Assert.That(ServiceDistrictSyncHandler.TryResolveDistricts(ids, Resolve, out result), Is.False);
        }

        [Test]
        public void ModelReplacementPreservesEmptySlotsAndRejectsAnIncompleteSelection()
        {
            var bus = new NetPrefabKey("VehiclePrefab", "Bus");
            var unknown = new NetPrefabKey("VehiclePrefab", "Missing");
            Entity Resolve(NetPrefabKey key) => key == bus ? Local(9) : Entity.Null;
            var entries = new List<VehicleModelEntry> { new() { Primary = bus }, new() { Secondary = bus } };

            Assert.That(VehicleModelSyncHandler.TryResolveModels(entries, Resolve, out var result), Is.True);
            Assert.That(result, Is.EqualTo(new[] { (Local(9), Entity.Null), (Entity.Null, Local(9)) }));
            entries[1].Primary = unknown;
            Assert.That(VehicleModelSyncHandler.TryResolveModels(entries, Resolve, out result), Is.False);
            Assert.That(result, Is.Null);
            entries[1] = new();
            Assert.That(VehicleModelSyncHandler.TryResolveModels(entries, Resolve, out _), Is.False);
            entries[1] = null;
            Assert.That(VehicleModelSyncHandler.TryResolveModels(entries, Resolve, out _), Is.False);
            Assert.That(VehicleModelSyncHandler.TryResolveModels(null, Resolve, out _), Is.False);
            Assert.That(VehicleModelSyncHandler.TryResolveModels(new(), Resolve, out result), Is.True);
            Assert.That(result, Is.Empty);
        }
    }
}
