extern alias ModAssembly;
extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ConstructionLatencyTests
    {
        private const int Samples = 80;
        private const byte Channel = (byte)DeliveryChannel.Gameplay;
        private const Net.DeliveryMethod Delivery = Net.DeliveryMethod.ReliableOrdered;

        private sealed class Flow
        {
            public readonly int Sender;
            public Net.NetPeer Peer;
            public readonly List<long> Sent = new();
            public readonly List<(long Time, ToolActionCommand Edit)> Received = new();
            public readonly List<(long Time, EntityNetIdBindCommand Bind)> Replies = new();

            public Flow(int sender) => Sender = sender;
        }

        private static ToolActionCommand Edit(int sender, uint seq) => new()
        {
            SenderId = sender,
            ActionSeq = seq,
            ToolName = "Object Tool",
            Definitions =
            {
                new SerializedToolDefinition
                {
                    Prefab = new NetPrefabKey("BuildingPrefab", "TransformerStation02"),
                    ObjectDef = new ObjectDefinitionDto { PosX = seq * 32, PosZ = sender * 64, RotW = 1 }
                }
            }
        };

        // Both peers return a synthetic binding immediately to measure transport and
        // polling in isolation. Only the server assigns real entity IDs in the game.
        private static EntityNetIdBindCommand Reply(int sender, ToolActionCommand edit) => new()
        {
            SenderId = sender,
            ActionSeq = edit.ActionSeq,
            Bindings =
            {
                new EntityNetIdBinding
                {
                    NetId = 1000 + edit.ActionSeq,
                    CanonicalKey = $"{edit.Definitions[0].Prefab}|{edit.SenderId}|{edit.ActionSeq}"
                }
            }
        };

        [Test, Explicit("Loopback latency comparison at 60 frames per second")]
        public void CompareOneAndTwoPollsPerFrame()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            Measure(model, 1);
            Measure(model, 2);
        }

        private static void Measure(MessagePackSerializerOptions model, int pollsPerFrame)
        {
            var fromHost = new Flow(-1);
            var fromGuest = new Flow(1);
            byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, model);

            Net.NetManager Node(Flow outbound, Flow inbound)
            {
                var events = new Net.EventBasedNetListener();
                if (outbound == fromHost) events.ConnectionRequestEvent += r => r.AcceptIfKey("latency");
                events.PeerConnectedEvent += peer => outbound.Peer = peer;
                events.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
                {
                    if (channel != Channel || delivery != Delivery) Assert.Fail("Unexpected construction channel.");
                    var command = MessagePackSerializer.Deserialize<CommandBase>(reader.GetRemainingBytes(), model);
                    long now = Stopwatch.GetTimestamp();
                    if (command is ToolActionCommand edit)
                    {
                        inbound.Received.Add((now, edit));
                        peer.Send(Encode(Reply(outbound.Sender, edit)), Channel, Delivery);
                    }
                    else
                    {
                        outbound.Replies.Add((now, (EntityNetIdBindCommand)command));
                    }
                };
                return new Net.NetManager(events) { IPv6Enabled = false, AutoRecycle = true, UpdateTime = 1 };
            }

            var host = Node(fromHost, fromGuest);
            var guest = Node(fromGuest, fromHost);
            void Poll()
            {
                host.PollEvents();
                guest.PollEvents();
            }

            void Send(Flow flow)
            {
                var edit = Edit(flow.Sender, (uint)flow.Sent.Count);
                flow.Sent.Add(Stopwatch.GetTimestamp());
                flow.Peer.Send(Encode(edit), Channel, Delivery);
            }

            try
            {
                Assert.That(host.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                Assert.That(guest.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                guest.Connect(new IPEndPoint(IPAddress.Loopback, host.LocalPort), "latency");
                var watch = Stopwatch.StartNew();
                while (fromHost.Replies.Count == 0 || fromGuest.Replies.Count == 0)
                {
                    Poll();
                    if (fromHost.Peer != null && fromGuest.Peer != null && fromHost.Sent.Count == 0)
                    {
                        Send(fromHost); // Sequence zero warms up both serializers and the network threads.
                        Send(fromGuest);
                    }
                    if (watch.ElapsedMilliseconds > 10000) Assert.Fail("Loopback setup failed.");
                    Thread.Sleep(1);
                }

                double frameTicks = Stopwatch.Frequency / 60.0;
                long start = Stopwatch.GetTimestamp();
                void WaitUntil(double frame)
                {
                    long target = start + (long)(frame * frameTicks);
                    // Sleep(1) can consume a whole frame on Windows. Use absolute deadlines.
                    while (Stopwatch.GetTimestamp() < target) Thread.Yield();
                }

                for (int frame = 0; frame < Samples; frame++)
                {
                    // Sweep the same 16 input phases in both runs to avoid locking sends to a poll.
                    double phase = (frame * 5 % 16 + 0.5) / 16;
                    for (int slot = 0; slot < pollsPerFrame; slot++)
                    {
                        WaitUntil(frame + (double)slot / pollsPerFrame);
                        Poll();
                        if ((int)(phase * pollsPerFrame) != slot) continue;
                        WaitUntil(frame + phase);
                        Send(fromHost);
                        Send(fromGuest);
                    }
                }

                // Drain at the same cadence. Only bound the overall run, never an individual edit.
                for (int slot = 0; watch.ElapsedMilliseconds < 20000; slot++)
                {
                    WaitUntil(Samples + (double)slot / pollsPerFrame);
                    Poll();
                    if (fromHost.Replies.Count > Samples && fromGuest.Replies.Count > Samples) break;
                }
            }
            finally
            {
                guest.Stop();
                host.Stop();
            }

            void Report(string direction, Flow flow, Flow receiver)
            {
                Assert.That(flow.Received, Has.Count.EqualTo(Samples + 1));
                Assert.That(flow.Replies, Has.Count.EqualTo(Samples + 1));
                for (int i = 0; i <= Samples; i++)
                {
                    var expected = Edit(flow.Sender, (uint)i);
                    Assert.That(Encode(flow.Received[i].Edit), Is.EqualTo(Encode(expected)), $"{direction} edit {i}");
                    Assert.That(Encode(flow.Replies[i].Bind), Is.EqualTo(Encode(Reply(receiver.Sender, expected))),
                        $"{direction} binding {i}");
                }

                var indices = Enumerable.Range(1, Samples);
                string oneWay = Percentiles(indices.Select(i => flow.Received[i].Time - flow.Sent[i]));
                string roundTrip = Percentiles(indices.Select(i => flow.Replies[i].Time - flow.Sent[i]));
                TestContext.Out.WriteLine($"60 Hz, {pollsPerFrame} polls/frame, {direction}, n={Samples}, " +
                    $"p50/p95 ms: edit {oneWay}, edit + binding RTT {roundTrip}");
            }

            Report("host -> guest", fromHost, fromGuest);
            Report("guest -> host", fromGuest, fromHost);
        }

        private static string Percentiles(IEnumerable<long> ticks)
        {
            double[] ms = ticks.OrderBy(t => t).Select(t => 1000.0 * t / Stopwatch.Frequency).ToArray();
            double At(double p) => ms[(int)Math.Ceiling(p * ms.Length) - 1];
            return $"{At(0.50):F2}/{At(0.95):F2}";
        }
    }
}
