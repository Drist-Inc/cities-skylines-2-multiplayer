using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class WorldTcpBenchmarkTests
    {
        private const int Block = WorldDownload.BlockSize;
        private const int MiB = 1024 * 1024;

        private static int Option(string key, int fallback, int min, int max)
        {
            string value = Environment.GetEnvironmentVariable("CS2M_SPEED_" + key);
            if (string.IsNullOrEmpty(value)) return fallback;
            if (int.TryParse(value, out int n) && n >= min && n <= max) return n;
            throw new ArgumentOutOfRangeException(key);
        }

        internal static IPEndPoint FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return (IPEndPoint)listener.LocalEndpoint; }
            finally { listener.Stop(); }
        }

        [Test, Explicit("Uses a local snapshot and loopback sockets. Set CS2M_SPEED_OLD and CS2M_SPEED_MODE.")]
        public async Task CompareMapTcp()
        {
            string path = Environment.GetEnvironmentVariable("CS2M_SPEED_OLD");
            string mode = Environment.GetEnvironmentVariable("CS2M_SPEED_MODE") ?? "loopback";
            Assert.That(mode, Is.AnyOf("loopback", "wan", "drop"));
            int rtt = Option("RTT_MS", 364, 1, 1500);
            int window = Option("WINDOW_KIB", 96, 32, 8192) * 1024;
            int cap = Option("CAP_KIB", 3072, 64, 1024 * 1024) * 1024;
            int dropAt = mode == "drop" ? Option("DROP_BLOCK", 43, 1, 8191) * Block : 0;
            bool expectFallback = mode == "drop" && Option("EXPECT_FALLBACK", 0, 0, 1) != 0;
            int length;
            byte[][] blocks;
            using (var file = File.OpenRead(path))
            using (var reader = new BinaryReader(file))
            {
                Assert.That(file.Length, Is.InRange(1L, 256L * MiB));
                length = Option("BYTES", (int)file.Length, 1, (int)file.Length);
                blocks = new byte[(length - 1) / Block + 1][];
                for (int i = 0; i < blocks.Length; ++i)
                    blocks[i] = reader.ReadBytes(Math.Min(Block, length - i * Block));
            }

            var server = FreePort();
            var upload = new WorldUpload(1);
            TcpWorldReceiver receiver = null;
            Proxy proxy = null;
            try
            {
                var preparation = Stopwatch.StartNew();
                var manifest = upload.Prepare(blocks, length);
                Assert.That(upload.OfferTcp(manifest, server.Address, server.Port, blocks), Is.True);
                var download = new WorldDownload(length, manifest.Payload);
                preparation.Stop();
                if (mode != "loopback") proxy = new Proxy(server, rtt, window, cap, dropAt);
                double singleRate = Math.Min(cap, window * 1000.0 / rtt);
                double deadline = mode == "loopback" ? 30 : Math.Min(1800, 30 + 2 * length / singleRate);
                var clock = Stopwatch.StartNew();
                receiver = new TcpWorldReceiver(proxy?.Endpoint ?? server, manifest.TcpToken, download);
                // Include connect, requests, all retries and per-block validation. Exclude
                // disk reads, the test-only byte comparison, UDP fallback and Unity loading.
                while (!receiver.Done && clock.Elapsed.TotalSeconds < deadline)
                    await Task.Delay(1);
                clock.Stop();
                Assert.That(receiver.Done, Is.True, "Timed out waiting for the transfer worker.");
                var bitmap = download.GetHaveBitmap();
                upload.AcceptHave(new WorldTransferCommand
                {
                    TransferId = manifest.TransferId, Kind = WorldTransferKind.Have, Payload = bitmap
                });
                Assert.That(upload.Ready, Is.True);
                int verified = 0;
                for (int i = 0; i < blocks.Length; ++i)
                {
                    var data = download.GetBlock(i);
                    bool present = (bitmap[i >> 3] & (1 << (i & 7))) != 0;
                    if (present != (data != null)) Assert.Fail($"Bad bitmap at block {i}.");
                    if (!present) continue;
                    if (data.Length != blocks[i].Length) Assert.Fail($"Wrong length at block {i}.");
                    for (int j = 0; j < data.Length; ++j)
                        if (data[j] != blocks[i][j]) Assert.Fail($"Different byte at {i}:{j}.");
                    verified += data.Length;
                }

                double ms = clock.Elapsed.TotalMilliseconds;
                TestContext.Out.WriteLine(FormattableString.Invariant(
                    $"mode={mode} version={typeof(WorldUpload).Assembly.GetName().Version} bytes={length} rtt_ms={(proxy == null ? 0 : rtt)} window_KiB={(proxy == null ? 0 : window / 1024)} shared_KiB_s={(proxy == null ? 0 : cap / 1024)} connections={proxy?.Connections ?? 1} dropped={proxy?.Dropped ?? 0} forwarded={proxy?.Forwarded ?? verified} verified={verified} remaining_UDP={length - verified} prep_ms={preparation.Elapsed.TotalMilliseconds:F2} tcp_ms={ms:F2} verified_MiB_s={verified * 1000.0 / MiB / ms:F3}"));
                Assert.That(verified, Is.EqualTo(receiver.Transferred));
                if (dropAt > 0) Assert.That(proxy.Dropped, Is.EqualTo(1), "No connection reached DROP_BLOCK.");
                if (expectFallback)
                {
                    Assert.That(verified, Is.EqualTo(dropAt));
                    Assert.That(download.Complete, Is.False);
                }
                else
                {
                    Assert.That(verified, Is.EqualTo(length), receiver.Error);
                    Assert.That(download.Complete, Is.True);
                }
            }
            finally
            {
                receiver?.Stop();
                upload.Cancel();
                if (proxy != null) await proxy.StopAsync();
            }
        }

        // A transparent rate model, not a simulator of TCP congestion control. The first
        // request and response each incur half the RTT. Responses are paced at window/RTT
        // per flow and share one serialization timeline. No assumptions about lane count.
        internal sealed class Proxy
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly IPEndPoint _server;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly Task _loop;
            private readonly int _rtt, _window, _cap, _dropAt;
            private int _connections, _dropped;
            private long _forwarded;
            private double _linkFree;
            private readonly object _link = new();
            public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;
            public int Connections => Volatile.Read(ref _connections);
            public int Dropped => Volatile.Read(ref _dropped);
            public long Forwarded => Interlocked.Read(ref _forwarded);

            public Proxy(IPEndPoint server, int rtt, int window, int cap, int dropAt)
            {
                _server = server;
                _rtt = rtt;
                _window = window;
                _cap = cap;
                _dropAt = dropAt;
                _listener.Start(32);
                _loop = Listen();
            }

            private async Task Listen()
            {
                var clients = new List<Task>();
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                        Interlocked.Increment(ref _connections);
                        clients.Add(Serve(client));
                    }
                }
                catch (Exception ex) when (_stop.IsCancellationRequested &&
                    (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)) { }
                finally { await Task.WhenAll(clients).ConfigureAwait(false); }
            }

            private async Task Serve(TcpClient client)
            {
                using var downstream = client;
                using var upstream = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                using var close = _stop.Token.Register(() => { downstream.Close(); upstream.Close(); });
                try
                {
                    downstream.NoDelay = true;
                    await upstream.ConnectAsync(_server.Address, _server.Port).ConfigureAwait(false);
                    var request = Forward(downstream.GetStream(), upstream.GetStream(), false);
                    var response = Forward(upstream.GetStream(), downstream.GetStream(), true);
                    await Task.WhenAny(request, response).ConfigureAwait(false);
                    downstream.Close();
                    upstream.Close();
                    await Task.WhenAll(request, response).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException ||
                    ex is ObjectDisposedException || ex is OperationCanceledException ||
                    (_stop.IsCancellationRequested && ex is InvalidOperationException)) { }
            }

            private async Task Forward(NetworkStream source, NetworkStream target, bool response)
            {
                var bytes = new byte[Block];
                int sent = 0;
                double flowFree = 0;
                var stop = _stop.Token;
                while (!stop.IsCancellationRequested)
                {
                    int count = bytes.Length;
                    if (response && _dropAt > sent && Dropped == 0) count = Math.Min(count, _dropAt - sent);
                    int read = await source.ReadAsync(bytes, 0, count, stop).ConfigureAwait(false);
                    if (read == 0) break;
                    if (sent == 0) await Task.Delay(_rtt / 2, stop).ConfigureAwait(false);
                    if (response)
                    {
                        double now = _clock.Elapsed.TotalMilliseconds;
                        double duration = read * (double)_rtt / _window;
                        flowFree = Math.Max(flowFree + duration, now);
                        double due;
                        lock (_link)
                        {
                            due = _linkFree = Math.Max(flowFree, _linkFree) + read * 1000.0 / _cap;
                        }
                        int delay = (int)Math.Ceiling(due - _clock.Elapsed.TotalMilliseconds);
                        if (delay > 0) await Task.Delay(delay, stop).ConfigureAwait(false);
                    }
                    await target.WriteAsync(bytes, 0, read, stop).ConfigureAwait(false);
                    sent += read;
                    if (!response) continue;
                    Interlocked.Add(ref _forwarded, read);
                    if (sent == _dropAt && Interlocked.CompareExchange(ref _dropped, 1, 0) == 0) break;
                }
            }

            public async Task StopAsync()
            {
                _stop.Cancel();
                _listener.Stop();
                if (await Task.WhenAny(_loop, Task.Delay(5000)) != _loop)
                    Assert.Fail("Timed out stopping TCP test proxy.");
                await _loop;
                _stop.Dispose();
            }
        }
    }
}
