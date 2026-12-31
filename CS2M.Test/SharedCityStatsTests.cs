extern alias MsgPack;
using CS2M.API.Commands;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class SharedCityStatsTests
    {
        [SetUp]
        public void SetUp() => SharedCityStats.Reset();

        [TearDown]
        public void TearDown() => SharedCityStats.Reset();

        private static uint Request(long now)
        {
            Assert.That(SharedCityStats.TryBeginRequest(now, out var id), Is.True);
            return id;
        }

        private static void AssertNoData()
        {
            Assert.That(SharedCityStats.HasMoney, Is.False);
            Assert.That(SharedCityStats.UnlimitedMoney, Is.False);
            Assert.That(SharedCityStats.HasMoneyDelta, Is.False);
            Assert.That(SharedCityStats.WaterCapacity, Is.EqualTo(-1));
            Assert.That(SharedCityStats.WaterDemand, Is.EqualTo(-1));
            Assert.That(SharedCityStats.SewageCapacity, Is.EqualTo(-1));
            Assert.That(SharedCityStats.SewageDemand, Is.EqualTo(-1));
            Assert.That(SharedCityStats.GarbageProduction, Is.EqualTo(-1));
        }

        [TestCase(-1, false)]
        [TestCase(-78234, false)]
        [TestCase(0, false)]
        [TestCase(2000000000, true)]
        public void HostAndClientReceiveIdenticalSignedMoneyAndUtilityCounters(int money, bool unlimited)
        {
            var sample = new CityStatsCommand
            {
                Money = money, HasMoney = true, UnlimitedMoney = unlimited,
                MoneyDelta = money, HasMoneyDelta = true,
                WaterCapacity = 5000, WaterDemand = 6800, SewageCapacity = 6500,
                SewageDemand = 1200, GarbageProduction = 3000000000L
            };
            SharedCityStats.SetWatching(true);
            var local = sample.AsReply(Request(0));
            SharedCityStats.Accept(local, 0);
            AssertValues();

            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(CityStatsCommand).Assembly)
                .Build();
            SharedCityStats.Reset();
            SharedCityStats.SetWatching(true);
            AssertNoData();
            var reply = sample.AsReply(Request(0));
            reply.SenderId = 7;
            Assert.That(sample.SenderId, Is.Zero);
            Assert.That(sample.Reply, Is.False);
            Assert.That(local.RequestId, Is.Not.EqualTo(reply.RequestId));
            var bytes = MessagePackSerializer.Serialize<CommandBase>(reply, model);
            var decoded = (CityStatsCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
            SharedCityStats.Accept(decoded, 60);
            AssertValues();

            void AssertValues()
            {
                Assert.That(SharedCityStats.HasMoney, Is.True);
                Assert.That(SharedCityStats.Money, Is.EqualTo(money));
                Assert.That(SharedCityStats.UnlimitedMoney, Is.EqualTo(unlimited));
                Assert.That(SharedCityStats.HasMoneyDelta, Is.True);
                Assert.That(SharedCityStats.MoneyDelta, Is.EqualTo(money));
                Assert.That(SharedCityStats.WaterCapacity, Is.EqualTo(5000));
                Assert.That(SharedCityStats.WaterDemand, Is.EqualTo(6800));
                Assert.That(SharedCityStats.SewageCapacity, Is.EqualTo(6500));
                Assert.That(SharedCityStats.SewageDemand, Is.EqualTo(1200));
                Assert.That(SharedCityStats.GarbageProduction, Is.EqualTo(3000000000L));
            }
        }

        [Test]
        public void ClosedPanelNeverPullsAndReopeningIgnoresEarlierRequests()
        {
            Assert.That(SharedCityStats.TryBeginRequest(0, out _), Is.False);
            SharedCityStats.SetWatching(true);
            var old = new CityStatsCommand { HasMoney = true }.AsReply(Request(100));
            SharedCityStats.SetWatching(false);
            SharedCityStats.Accept(old, 150);
            Assert.That(SharedCityStats.TryBeginRequest(200, out _), Is.False);
            SharedCityStats.SetWatching(true);
            var current = Request(250);
            SharedCityStats.Accept(old, 300);
            SharedCityStats.Accept(new CityStatsCommand { RequestId = current, HasMoney = true }, 350);
            AssertNoData();
            SharedCityStats.Accept(SharedCityStats.ReplyFromCache(current), 400);
            AssertNoData();
            Assert.That(SharedCityStats.TryBeginRequest(1249, out _), Is.False);
            Request(1250);
        }

        [Test]
        public void LongRttAndDuplicateRepliesCannotExtendLifetimeOrReplaceNewerData()
        {
            SharedCityStats.SetWatching(true);
            var id = Request(0);
            Assert.That(SharedCityStats.TryBeginRequest(1000, out _), Is.False);
            var late = new CityStatsCommand { WaterCapacity = 17 }.AsReply(id);
            SharedCityStats.Accept(late, 1800);
            Assert.That(SharedCityStats.WaterCapacity, Is.EqualTo(17));
            SharedCityStats.Accept(new CityStatsCommand { WaterCapacity = 99 }.AsReply(id), 1850);
            Assert.That(SharedCityStats.WaterCapacity, Is.EqualTo(17));

            var lost = Request(1900);
            Assert.That(SharedCityStats.TryBeginRequest(3999, out _), Is.False);
            Assert.That(SharedCityStats.WaterCapacity, Is.EqualTo(17));
            Assert.That(SharedCityStats.TryBeginRequest(4000, out _), Is.False);
            AssertNoData();
            SharedCityStats.Accept(late.AsReply(lost), 5900);
            AssertNoData();
            var fresh = Request(5900);
            SharedCityStats.Accept(new CityStatsCommand { WaterCapacity = 0 }.AsReply(fresh), 5950);
            SharedCityStats.Accept(late.AsReply(lost), 6000);
            Assert.That(SharedCityStats.WaterCapacity, Is.Zero);
            SharedCityStats.SetWatching(false);
            AssertNoData();
        }
    }
}
