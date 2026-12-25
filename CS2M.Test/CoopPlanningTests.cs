extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class CoopPlanningTests
    {
        [Test]
        public void OpeningBeforeTheFirstSimulationTickCanReplyWithoutAccessingUnity()
        {
            SharedCityStats.Reset();
            try
            {
                SharedCityStats.SetWatching(true);
                var sample = SharedCityStats.ReplyFromCache(42);
                Assert.That(sample.RequestId, Is.EqualTo(42));
                Assert.That(sample.Reply, Is.True);
                Assert.That(sample.Residents, Is.EqualTo(-1));
                Assert.That(sample.Lines, Is.EqualTo(-1));
                Assert.That(sample.Produced, Is.EqualTo(-1));
                sample.Lines = 10;
                SharedCityStats.SetWatching(false);
                SharedCityStats.SetWatching(true);
                Assert.That(SharedCityStats.ReplyFromCache(43).Lines, Is.EqualTo(-1));
                SharedCityStats.Accept(sample, 500);
                Assert.That(SharedCityStats.TransportLines, Is.EqualTo(-1));
            }
            finally { SharedCityStats.Reset(); }
        }

        private static PreviewFootprint Lot(float x, float z, float yaw = 0, float y = 0)
        {
            var result = new PreviewFootprint();
            result.SetBuilding(new[] { x, y, z, yaw, 8f, 40f }, 0);
            return result;
        }

        private static PreviewFootprint Road(float height = 0f)
        {
            var result = new PreviewFootprint();
            result.SetRoads(new[] { -30f, height, 0f, -10f, height, 0f, 10f, height, 0f, 30f, height, 0f }, 0);
            return result;
        }

        [Test]
        public void BuildingsUseOrientationAndAcceptEdgeContact()
        {
            var first = Lot(0, 0);
            Assert.That(first.Overlaps(Lot(8, 0), 0.1), Is.False);
            Assert.That(first.Overlaps(Lot(15, 0, (float)Math.PI / 2), 0.1), Is.True);
            Assert.That(first.Overlaps(Lot(0, 0, 0, 10), 0.1), Is.False);
            var diagonal = Lot(0, 0, (float)Math.PI / 4);
            Assert.That(diagonal.Overlaps(Lot(9, -9, (float)Math.PI / 4), 0.1), Is.False);
        }

        [Test]
        public void RoadLotConflictExpiresAndClearsWithPreview()
        {
            var lot = Lot(0, 20);
            var road = Road();
            Assert.That(lot.Overlaps(road, 0.2), Is.True);
            Assert.That(road.Overlaps(lot, 0.2), Is.True);
            Assert.That(road.Overlaps(lot, RoadPreviewStream.ExpirySeconds), Is.False);
            Assert.That(road.Overlaps(Lot(0, 25), 0.2), Is.False);
            lot.SetBuilding(Array.Empty<float>(), 0.4);
            Assert.That(road.Overlaps(lot, 0.5), Is.False);
        }

        [Test]
        public void CrossingRoadsWarnAtGradeOnly()
        {
            var crossing = new PreviewFootprint();
            crossing.SetRoads(new[] { 0f, 0f, -30f, 0f, 0f, -10f, 0f, 0f, 10f, 0f, 0f, 30f }, 0);
            Assert.That(crossing.Overlaps(Road(), 0.3), Is.True);
            Assert.That(crossing.Overlaps(Road(12), 0.3), Is.False);
            crossing.SetRoads(Array.Empty<float>(), 0.4);
            Assert.That(crossing.Overlaps(Road(), 0.5), Is.False);
        }

        [Test]
        public void ReusedLocalBufferDoesNotKeepOldRoadSegments()
        {
            var curves = new[] {
                -30f, 0f, 80f, -10f, 0f, 80f, 10f, 0f, 80f, 30f, 0f, 80f,
                -30f, 0f, 0f, -10f, 0f, 0f, 10f, 0f, 0f, 30f, 0f, 0f
            };
            var road = new PreviewFootprint();
            road.SetRoads(curves, 0, 2);
            Assert.That(road.Overlaps(Lot(0, 0), 0.1), Is.True);
            road.SetRoads(curves, 0.2, 1);
            Assert.That(road.Overlaps(Lot(0, 0), 0.3), Is.False);
            road.SetRoads(curves, 0.4, 0);
            Assert.That(road.Overlaps(Lot(0, 80), 0.5), Is.False);
        }

        [Test]
        public void CurveDoesNotUseStraightChordBetweenEndpoints()
        {
            var curve = new PreviewFootprint();
            curve.SetRoads(new[] { -50f, 0f, 0f, -50f, 0f, 100f, 50f, 0f, 100f, 50f, 0f, 0f }, 0);
            Assert.That(curve.Overlaps(Lot(0, 75), 0.1), Is.True);
            Assert.That(curve.Overlaps(Lot(0, 0), 0.1), Is.False);
        }

        [Test]
        public void MarkerIsReliableAndCarriesOnlySenderAndPosition()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(PlayerMarkerCommand).Assembly)
                .Build();
            var marker = new PlayerMarkerCommand { SenderId = 4, X = -15, Y = 40, Z = 27.5f };
            var bytes = MessagePackSerializer.Serialize<CommandBase>(marker, model);
            var result = (PlayerMarkerCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
            Assert.That((result.SenderId, result.X, result.Y, result.Z), Is.EqualTo((4, -15f, 40f, 27.5f)));
            var handler = new PlayerMarkerHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.Gameplay));
            Assert.That(handler.RelayOnServer, Is.False);
            Assert.That(handler.TransactionCmd, Is.False);
        }

        [TestCase(float.NaN, 0f, 0f)]
        [TestCase(0f, float.PositiveInfinity, 0f)]
        [TestCase(0f, 0f, float.NegativeInfinity)]
        [TestCase(65537f, 0f, 0f)]
        [TestCase(0f, 16385f, 0f)]
        [TestCase(0f, 0f, -65537f)]
        public void CameraNeverReceivesUnboundedMarkerCoordinates(float x, float y, float z)
        {
            Assert.That(PlayerMarkerCommand.IsPositionValid(x, y, z), Is.False);
        }
    }
}
