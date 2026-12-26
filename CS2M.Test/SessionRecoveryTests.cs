extern alias ModAssembly;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using NUnit.Framework;
using DisconnectReason = ModAssembly::LiteNetLib.DisconnectReason;

namespace CS2M.Test
{
    public class SessionRecoveryTests
    {
        [Test]
        public void RetryUsesSameRequestAndStopsOnReceiptOrReload()
        {
            var box = new ConstructionOutbox();
            var sent = new List<ToolActionCommand>();
            var expired = new List<uint>();
            var action = new ToolActionCommand { ActionSeq = 15 };
            box.Track(action, 0);
            box.Poll(1999, sent.Add, expired.Add);
            Assert.That(sent, Is.Empty);
            box.Poll(2000, sent.Add, expired.Add);
            Assert.That(sent, Is.EqualTo(new[] { action }));
            box.Acknowledge(15);
            box.Poll(10000, sent.Add, expired.Add);
            box.Track(action, 10000);
            box.Reset();
            box.Poll(12000, sent.Add, expired.Add);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(expired, Is.Empty);
        }

        [Test]
        public void UnconfirmedBuildExpiresOnlyAfterThreeRetries()
        {
            var box = new ConstructionOutbox();
            var sent = new List<ToolActionCommand>();
            var expired = new List<uint>();
            box.Track(new ToolActionCommand { ActionSeq = 3 }, 0);
            foreach (int time in new[] { 2000, 2001, 6000, 6100, 14000, 30000, 62000 })
                box.Poll(time, sent.Add, expired.Add);
            Assert.That(sent, Has.Count.EqualTo(3));
            Assert.That(expired, Is.EqualTo(new uint[] { 3 }));
        }

        [Test]
        public void OnlyEstablishedSessionsRetryTransientFailuresAndStopAfterFourAttempts()
        {
            var retry = new ReconnectSchedule();
            Assert.That(retry.Schedule(DisconnectReason.ConnectionFailed, 0, false), Is.False);
            Assert.That(retry.Schedule(DisconnectReason.Timeout, 0, true), Is.True);
            Assert.That(retry.TakeDue(1999), Is.False);
            Assert.That(retry.TakeDue(2000), Is.True);
            Assert.That(retry.TakeDue(2001), Is.False);
            foreach (int delay in new[] { 5000, 10000, 20000 })
            {
                Assert.That(retry.Schedule(DisconnectReason.ConnectionFailed, 100, false), Is.True);
                Assert.That(retry.TakeDue(99 + delay), Is.False);
                Assert.That(retry.TakeDue(100 + delay), Is.True);
            }
            Assert.That(retry.Schedule(DisconnectReason.Timeout, 0, true), Is.False);
            retry.Reset();
            Assert.That(retry.Schedule(DisconnectReason.PeerNotFound, 0, true), Is.True);
            retry.Reset();
            Assert.That(retry.TakeDue(60000), Is.False);
        }

        [TestCase(DisconnectReason.ConnectionRejected)]
        [TestCase(DisconnectReason.DisconnectPeerCalled)]
        [TestCase(DisconnectReason.RemoteConnectionClose)]
        [TestCase(DisconnectReason.InvalidProtocol)]
        public void NoAutomaticRetryForExplicitDisconnects(DisconnectReason reason)
        {
            var retry = new ReconnectSchedule();
            Assert.That(retry.Schedule(reason, 0, true), Is.False);
            Assert.That(retry.TakeDue(60000), Is.False);
        }

        [TestCase("127.0.0.1", 4230, true)]
        [TestCase("25.10.0.3", 4230, true)]
        [TestCase("26.10.0.3", 4230, true)]
        [TestCase("203.0.113.12", 4230, true)]
        [TestCase("203.0.113.12", 65536, false)]
        [TestCase("203.0.113.12", 0, false)]
        [TestCase("127.1", 4230, false)]
        public void DirectEndpointParsing(string address, int port, bool valid)
        {
            var config = new ConnectionConfig(address, port, "");
            Assert.That(config.TryGetEndPoint(out var endpoint), Is.EqualTo(valid));
            if (valid) Assert.That(endpoint.Address.ToString(), Is.EqualTo(address));
        }
    }
}
