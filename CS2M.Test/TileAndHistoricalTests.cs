extern alias MsgPack;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Commands.Handler.City;
using Game.Buildings;
using Game.City;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class TileAndHistoricalTests
    {
        [Test]
        public void NewPanelMessagesRoundTripAndDoNotRelayUnvalidatedInput()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(MapTilePurchaseCommand).Assembly)
                .Build();
            CommandBase Copy(CommandBase command) => MessagePackSerializer.Deserialize<CommandBase>(
                MessagePackSerializer.Serialize(command, model), model);

            var request = new MapTilePurchaseCommand { TileNetIds = new() { 1, 21, ulong.MaxValue }, QuotedCost = 75 };
            var group = (MapTilePurchaseCommand)Copy(request);
            Assert.That(group.TileNetIds, Is.EqualTo(request.TileNetIds));
            Assert.That(group.QuotedCost, Is.EqualTo(75));
            var building = (BuildingHistoricalCommand)Copy(new BuildingHistoricalCommand
            {
                BuildingNetId = ulong.MaxValue, Historical = true
            });
            Assert.That(building.BuildingNetId, Is.EqualTo(ulong.MaxValue));
            Assert.That(building.Historical, Is.True);
            Assert.That(new MapTilePurchaseHandler().RelayOnServer, Is.False);
            Assert.That(new MapTileUnlockHandler().RelayOnServer, Is.False);
            Assert.That(new BuildingHistoricalHandler().RelayOnServer, Is.False);
        }

        [Test]
        public void DescendingTilePricesUseIncreasingMultipliersAndOneRoundingStep()
        {
            var funds = new PlayerMoney(100);
            // 4 * 9 + 2.5 * 10 + 1.25 * 11 = 74.75
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { 1.25f, 4f, 2.5f }, 9, 75), Is.True);
            Assert.That(funds.money, Is.EqualTo(25));
            // 0.5 * 9 + 0.25 * 10 = 7. Rounding each term separately would yield 6.
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { .25f, .5f }, 9, 7), Is.True);
            Assert.That(funds.money, Is.EqualTo(18));
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { .5f }, 9, 4), Is.True);
            Assert.That(funds.money, Is.EqualTo(14));
        }

        [Test]
        public void UnlimitedModeDoesNotSpendTheStoredBalance()
        {
            var funds = new PlayerMoney(17) { m_Unlimited = true };
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { 10f, 20f }, 9, 280), Is.True);
            funds.m_Unlimited = false;
            Assert.That(funds.money, Is.EqualTo(17));
        }

        [TestCase(1000, 9, 0)]
        [TestCase(1000, 9, 279)]
        [TestCase(1000, 9, 281)]
        [TestCase(1000, 10, 280)]
        [TestCase(279, 9, 280)]
        [TestCase(1000, 9, -1)]
        public void StaleQuoteOrInsufficientFundsCannotDebitTheCity(int balance, int owned, int quote)
        {
            var funds = new PlayerMoney(balance);
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { 10f, 20f }, owned, quote), Is.False);
            Assert.That(funds.money, Is.EqualTo(balance));
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.MaxValue)]
        [TestCase(-1f)]
        public void InvalidTilePricesFailClosed(float price)
        {
            var funds = new PlayerMoney(75);
            Assert.That(MapTilePurchaseHandler.TryPay(ref funds, new[] { price }, 9, 0), Is.False);
            Assert.That(funds.money, Is.EqualTo(75));
        }

        [Test]
        public void OnlyTheFirstWholeGroupMaySpendMoney()
        {
            var funds = new PlayerMoney(1000);
            var locked = new HashSet<int> { 1, 2, 3 };
            Entity Resolve(ulong id) => locked.Contains((int)id) ? new Entity { Index = (int)id, Version = 1 } : Entity.Null;
            bool Buy(List<ulong> ids, int available = 2)
            {
                if (!MapTilePurchaseHandler.TryResolveTiles(ids, available, Resolve, out var tiles)) return false;
                if (!MapTilePurchaseHandler.TryPay(ref funds, new[] { 10f, 20f }, 9, 280)) return false;
                foreach (var tile in tiles) locked.Remove(tile.Index);
                return true;
            }

            Assert.That(Buy(null), Is.False);
            Assert.That(Buy(new()), Is.False);
            Assert.That(Buy(new() { 1, 0 }), Is.False);
            Assert.That(Buy(new() { 1, 1 }), Is.False);
            Assert.That(Buy(new() { 1, 4 }), Is.False);
            Assert.That(Buy(new() { 1, 2 }, 1), Is.False);
            Assert.That(funds.money, Is.EqualTo(1000));
            Assert.That(Buy(new() { 1, 2 }), Is.True);
            Assert.That(Buy(new() { 1, 2 }), Is.False);
            Assert.That(Buy(new() { 3, 2 }), Is.False);
            Assert.That(funds.money, Is.EqualTo(720));
            Assert.That(locked, Is.EquivalentTo(new[] { 3 }));
        }

        [Test]
        public void HistoricalStatusIsAbsoluteAndPreservesAllOtherFlags()
        {
            for (int i = 0; i <= byte.MaxValue; i++)
            {
                var original = (BuildingFlags)i;
                foreach (bool value in new[] { true, false })
                {
                    var changed = BuildingHistoricalHandler.WithHistorical(original, value);
                    Assert.That((changed & BuildingFlags.Historical) != 0, Is.EqualTo(value));
                    Assert.That((changed ^ original) & ~BuildingFlags.Historical, Is.EqualTo(BuildingFlags.None));
                    Assert.That(BuildingHistoricalHandler.WithHistorical(changed, value), Is.EqualTo(changed));
                }
            }
        }
    }
}
