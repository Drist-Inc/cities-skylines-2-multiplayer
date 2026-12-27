using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class WorldTcpResumeTests
    {
        private const int Size = WorldDownload.BlockSize;
        private const int Tail = 73;

        private static byte[][] Blocks(int count)
        {
            var random = new Random(2244);
            var blocks = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                blocks[i] = new byte[i == count - 1 ? Tail : Size];
                random.NextBytes(blocks[i]);
            }
            return blocks;
        }

        private static IPEndPoint FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return (IPEndPoint)listener.LocalEndpoint; }
            finally { listener.Stop(); }
        }

        private static async Task WaitFor(Func<bool> ready, string description)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (timer.ElapsedMilliseconds > 6000) Assert.Fail($"Timed out waiting for {description}.");
                await Task.Delay(5);
            }
        }

        [TestCase(0, 0)]
        [TestCase(32, 1)]
        [TestCase(33, 2)]
        [TestCase(257, WorldTcp.MaxStreams)]
        public async Task StreamsOnlyTransferHolesInSparseCache(int missing, int streams)
        {
            const int cached = 16;
            var blocks = Blocks(missing + cached);
            int total = (blocks.Length - 1) * Size + Tail;
            var manifest = WorldDownload.BuildManifest(blocks, total);
            var previous = new WorldDownload(total, manifest);
            for (int i = 0; i < cached; i++)
            {
                int index = i * blocks.Length / cached;
                previous.Add(index, blocks[index]);
            }
            var download = new WorldDownload(total, manifest, previous);
            Assert.That(download.MemoryHits, Is.EqualTo(cached));
            int expected = total - previous.ReceivedBytes;
            var endpoint = FreePort();
            using var offer = WorldTcp.TryOffer(endpoint.Address, endpoint.Port, blocks);
            Assert.That(offer, Is.Not.Null);
            var receiver = new TcpWorldReceiver(endpoint, offer.Token, download);
            try
            {
                await WaitFor(() => receiver.Done, "parallel receive");
                Assert.That(receiver.Error, Is.Null);
                Assert.That(receiver.Retries, Is.Zero);
                Assert.That(receiver.Connections, Is.EqualTo(streams));
                Assert.That(receiver.Transferred, Is.EqualTo(expected));
                Assert.That(receiver.Received, Is.EqualTo(total));
                Assert.That(offer.Opened, Is.EqualTo(streams));
                await WaitFor(() => offer.Written >= expected, "sender counters");
                Assert.That(offer.Written, Is.EqualTo(expected));
                for (int i = 0; i < blocks.Length; i++)
                {
                    if (previous.GetBlock(i) != null)
                        Assert.That(download.GetBlock(i), Is.SameAs(previous.GetBlock(i)));
                    else if (!blocks[i].SequenceEqual(download.GetBlock(i)))
                        Assert.Fail($"Incorrect contents of block {i}.");
                }
            }
            finally { receiver.Stop(); }
        }

        [Test]
        public async Task FinalHaveReleasesPortBeforePriorUploadIsCancelled()
        {
            var endpoint = FreePort();
            var blocks = Blocks(70);
            int total = (blocks.Length - 1) * Size + Tail;
            var uploads = new[] { new WorldUpload(11), new WorldUpload(12) };
            try
            {
                foreach (var upload in uploads)
                {
                    var manifest = upload.Prepare(blocks, total);
                    Assert.That(upload.OfferTcp(manifest, endpoint.Address, endpoint.Port, blocks), Is.True);
                    var download = new WorldDownload(total, manifest.Payload);
                    var receiver = new TcpWorldReceiver(endpoint, manifest.TcpToken, download);
                    try
                    {
                        await WaitFor(() => receiver.Done, "parallel join");
                        Assert.That(receiver.Error, Is.Null);
                        Assert.That(receiver.Connections, Is.GreaterThan(1));
                        Assert.That(download.Complete, Is.True);
                        Assert.That(upload.Ready, Is.False);
                        var receipt = new WorldTransferCommand
                        {
                            Kind = WorldTransferKind.Have,
                            TransferId = upload.Id - 1,
                            Payload = download.GetHaveBitmap()
                        };
                        upload.AcceptHave(receipt);
                        Assert.That(upload.Ready, Is.False);
                        receipt.TransferId = upload.Id;
                        upload.AcceptHave(receipt);
                        Assert.That(upload.Ready, Is.True);
                    }
                    finally { receiver.Stop(); }
                }
            }
            finally { foreach (var upload in uploads) upload.Cancel(); }
        }

        // A loopback host with six blocks. Read the actual token and Have bits
        // before writing a chosen response or closing partway through a block.
        private sealed class LocalHost : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly byte[] _token = new byte[WorldTcp.TokenSize];
            internal readonly byte[][] Data = Blocks(6);
            internal readonly WorldDownload Download;
            internal readonly TcpWorldReceiver Receiver;

            internal LocalHost(bool cached = false)
            {
                const int total = 5 * Size + Tail;
                Download = new WorldDownload(total, WorldDownload.BuildManifest(Data, total));
                if (cached) Download.Add(1, Data[1]);
                new Random(135).NextBytes(_token);
                _listener.Start();
                Receiver = new TcpWorldReceiver((IPEndPoint)_listener.LocalEndpoint, _token, Download);
            }

            internal async Task Respond(int expectedHave, Func<NetworkStream, Task> send)
            {
                await WaitFor(() => _listener.Pending() || Receiver.Done, "TCP request");
                Assert.That(_listener.Pending(), Is.True, Receiver.Error);
                using var socket = _listener.AcceptTcpClient();
                socket.ReceiveTimeout = 3000;
                socket.SendTimeout = 3000;
                using var stream = socket.GetStream();
                using var reader = new BinaryReader(stream);
                Assert.That(reader.ReadBytes(_token.Length), Is.EqualTo(_token));
                Assert.That(reader.ReadByte() & 0x3f, Is.EqualTo(expectedHave));
                await send(stream);
            }

            internal void Write(NetworkStream stream, int index, int? length = null) =>
                stream.Write(Data[index], 0, length ?? Data[index].Length);

            internal async Task Check(int rounds, byte have, int bytes)
            {
                await WaitFor(() => Receiver.Done, "receiver shutdown");
                Assert.That(Receiver.Connections, Is.EqualTo(rounds));
                Assert.That(Receiver.Retries, Is.EqualTo(rounds - 1));
                Assert.That(Receiver.Transferred, Is.EqualTo(bytes));
                Assert.That(Download.GetHaveBitmap(), Is.EqualTo(new[] { have }));
                Assert.That(_listener.Pending(), Is.False);
            }

            public void Dispose()
            {
                Receiver.Stop();
                _listener.Stop();
            }
        }

        [Test]
        public async Task PartialBlockIsRequestedAgainWithoutResendingVerifiedOrCachedBlocks()
        {
            using var host = new LocalHost(cached: true);
            await host.Respond(0b000010, stream =>
            {
                host.Write(stream, 0);
                host.Write(stream, 2, Size / 2);
                return Task.CompletedTask;
            });
            await host.Respond(0b000011, stream =>
            {
                for (int i = 2; i < host.Data.Length; i++) host.Write(stream, i);
                return Task.CompletedTask;
            });
            await host.Check(2, 0b111111, 4 * Size + Tail);
            Assert.That(host.Receiver.Error, Is.Null);
            Assert.That(host.Download.Complete, Is.True);
        }

        [Test]
        public async Task ForwardProgressCannotExtendRetriesPastLimit()
        {
            using var host = new LocalHost();
            for (int i = 0; i < WorldTcp.MaxRounds; i++)
            {
                await host.Respond((1 << i) - 1, stream =>
                {
                    host.Write(stream, i);
                    host.Write(stream, i + 1, 37);
                    return Task.CompletedTask;
                });
            }
            await host.Check(WorldTcp.MaxRounds, (1 << WorldTcp.MaxRounds) - 1, WorldTcp.MaxRounds * Size);
            Assert.That(host.Receiver.Error, Is.Not.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NoRetryAfterZeroProgressOrChecksumFailure(bool corrupt)
        {
            using var host = new LocalHost();
            await host.Respond(0, stream =>
            {
                if (corrupt)
                {
                    host.Write(stream, 0);
                    host.Data[1][Size - 1] ^= 1;
                    host.Write(stream, 1);
                }
                else host.Write(stream, 0, Size - 1);
                return Task.CompletedTask;
            });
            await host.Check(1, (byte)(corrupt ? 1 : 0), corrupt ? Size : 0);
            Assert.That(host.Receiver.Error, Is.Not.Null);
            if (corrupt) Assert.That(host.Receiver.Error, Does.Contain("Checksum"));
        }

        [Test]
        public async Task StopDuringIncompleteBlockKeepsOnlyCommittedData()
        {
            using var host = new LocalHost();
            await host.Respond(0, async stream =>
            {
                host.Write(stream, 0);
                host.Write(stream, 1, 41);
                await WaitFor(() => host.Receiver.Received == Size, "first verified block");
                host.Receiver.Stop();
                await host.Check(1, 1, Size);
                Assert.That(host.Receiver.Error, Is.Null);
            });
        }
    }
}
