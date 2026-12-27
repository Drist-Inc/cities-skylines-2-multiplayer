using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    // Optional, bounded fast path for one authorized peer's snapshot. UDP owns
    // the manifest, digest checks, final Have bitmap, and any remaining blocks.
    // TCP request = token || bitmap. The normal token returns missing blocks
    // in ascending order. The optional one-use ticket requests frame patches.
    internal sealed class WorldTcp : IDisposable
    {
        internal const int TokenSize = 32;
        internal const int OfferTimeoutMs = 30000;
        private const int StartupMs = 1800;
        private const int IdleMs = 8000;
        internal const int MaxStreams = 8;
        internal const int MaxRounds = 3;
        private const int BatchBytes = 8 * WorldDownload.BlockSize;
        private readonly byte[] _token = new byte[TokenSize];
        private readonly TcpListener _listener;
        private readonly object _gate = new();
        private readonly HashSet<TcpClient> _active = new();
        private readonly byte[] _requests;
        private Timer _expiry;
        private int _opened;
        internal int Opened => Volatile.Read(ref _opened);
        private volatile bool _closed;
        private WorldDelta _delta;
        private long _lastProgress = Stopwatch.GetTimestamp();
        private long _written;

        internal byte[] Token => (byte[])_token.Clone();
        internal long Written => Interlocked.Read(ref _written);
        internal long IdleMilliseconds =>
            (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastProgress)) * 1000 / Stopwatch.Frequency;

        private WorldTcp(IPAddress address, int port, int count)
        {
            _requests = new byte[count];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(_token);
            _listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        }

        internal static WorldTcp TryOffer(IPAddress peer, int port, IReadOnlyList<byte[]> blocks, WorldDelta delta = null)
        {
            if (peer == null || port <= 0 || port > IPEndPoint.MaxPort) return null;
            WorldTcp offer = null;
            try
            {
                if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
                bool ipv4 = peer.AddressFamily == AddressFamily.InterNetwork;
                IPAddress address = IPAddress.IsLoopback(peer)
                    ? (ipv4 ? IPAddress.Loopback : IPAddress.IPv6Loopback)
                    : (ipv4 ? IPAddress.Any : IPAddress.IPv6Any);
                offer = new WorldTcp(address, port, blocks.Count) { _delta = delta };
                offer._listener.Start(2 * MaxStreams);
                offer._expiry = new Timer(_ => offer.Dispose(), null, OfferTimeoutMs, Timeout.Infinite);
                _ = offer.Listen(peer, blocks);
                return offer;
            }
            catch (Exception ex) when (IsTransportError(ex) || ex is CryptographicException)
            {
                offer?.Dispose();
                return null;
            }
        }

        private static bool IsTransportError(Exception ex) =>
            ex is SocketException or IOException or InvalidOperationException or NotSupportedException
                or UnauthorizedAccessException or System.Security.SecurityException;

        private async Task Listen(IPAddress peer, IReadOnlyList<byte[]> blocks)
        {
            try
            {
                while (true)
                {
                    var socket = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    // A reset during accept must not cancel the other authenticated streams.
                    IPEndPoint endpoint;
                    try { endpoint = socket.Client.RemoteEndPoint as IPEndPoint; }
                    catch (Exception ex) when (IsTransportError(ex))
                    {
                        socket.Close();
                        continue;
                    }
                    lock (_gate)
                    {
                        if (_closed || _active.Count >= 2 * MaxStreams || endpoint == null ||
                            !endpoint.Address.Equals(peer))
                        {
                            socket.Close();
                            if (_closed) return;
                            continue;
                        }
                        _active.Add(socket);
                    }
                    // Synchronous socket timeouts also work on the game's Mono runtime.
                    // Keep the game thread and the pool used by network timers free.
                    _ = Task.Factory.StartNew(() => Serve(socket, blocks), CancellationToken.None,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            }
            catch (Exception ex) when (IsTransportError(ex)) { Dispose(); }
        }

        private WorldDelta TakeDelta(byte[] request)
        {
            lock (_gate)
            {
                if (_closed || _delta == null || !_delta.Authenticate(request)) return null;
                var delta = _delta;
                _delta = null;
                _expiry.Change(Timeout.Infinite, Timeout.Infinite);
                return delta;
            }
        }

        private bool Authorize(byte[] request)
        {
            int mismatch = 0;
            for (int i = 0; i < TokenSize; i++) mismatch |= request[i] ^ _token[i];
            if (mismatch != 0) return false;

            lock (_gate)
            {
                if (_closed || _opened >= MaxStreams * MaxRounds) return false;
                for (int i = 0; i < _requests.Length; i++)
                    if (Requested(request, i) && _requests[i] >= MaxRounds) return false;
                for (int i = 0; i < _requests.Length; i++)
                    if (Requested(request, i)) _requests[i]++;
                _opened++;
                _expiry.Change(Timeout.Infinite, Timeout.Infinite);
                return true;
            }
        }

        private static bool Requested(byte[] request, int i) =>
            (request[TokenSize + (i >> 3)] & (1 << (i & 7))) == 0;

        private void Serve(TcpClient socket, IReadOnlyList<byte[]> blocks)
        {
            try
            {
                socket.ReceiveTimeout = StartupMs;
                socket.SendTimeout = IdleMs;
                socket.NoDelay = true;
                using var stream = socket.GetStream();
                var request = new byte[TokenSize + (blocks.Count + 7) / 8];
                ReadFully(stream, request);
                var delta = TakeDelta(request);
                if (delta != null)
                {
                    delta.Send(request, data => WriteBatch(stream, data, data.Length), () => _closed);
                    socket.ReceiveTimeout = IdleMs;
                    stream.ReadByte();
                    return;
                }
                if (!Authorize(request)) return;

                var buffer = new byte[BatchBytes];
                int used = 0;
                for (int i = 0; i < blocks.Count; i++)
                {
                    if (!Requested(request, i)) continue;
                    byte[] data = blocks[i];
                    Buffer.BlockCopy(data, 0, buffer, used, data.Length);
                    used += data.Length;
                    if (used != buffer.Length) continue;
                    WriteBatch(stream, buffer, used);
                    used = 0;
                }
                if (used > 0) WriteBatch(stream, buffer, used);
                // Let the client close first so the next join can bind the same port.
                socket.ReceiveTimeout = IdleMs;
                stream.ReadByte();
            }
            catch (Exception ex) when (IsTransportError(ex) || ex is TypeLoadException)
            {
                // Other streams continue. The client can retry with a smaller bitmap.
            }
            finally
            {
                lock (_gate) _active.Remove(socket);
                socket.Close();
            }
        }

        private void WriteBatch(NetworkStream stream, byte[] buffer, int length)
        {
            stream.Write(buffer, 0, length);
            Interlocked.Add(ref _written, length);
            Interlocked.Exchange(ref _lastProgress, Stopwatch.GetTimestamp());
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _expiry?.Dispose();
                _delta = null;
                _listener.Stop();
                foreach (var socket in _active) socket.Close();
                _active.Clear();
            }
        }

        internal static Task DownloadDeltaAsync(IPEndPoint server, WorldDelta delta, byte[] have,
            int totalBytes, Action<int, byte[]> accept, Action<int> received, CancellationToken cancellation)
        {
            if (server.Address.IsIPv4MappedToIPv6)
                server = new IPEndPoint(server.Address.MapToIPv4(), server.Port);
            return Task.Factory.StartNew(() =>
            {
                using var socket = new TcpClient(server.AddressFamily)
                    { NoDelay = true, ReceiveTimeout = IdleMs, SendTimeout = StartupMs };
                using var stop = cancellation.Register(socket.Close);
                using var startup = new Timer(_ => socket.Close(), null, 4500, Timeout.Infinite);
                try
                {
                    socket.Connect(server);
                    using var stream = socket.GetStream();
                    var request = delta.Request(have);
                    stream.Write(request, 0, request.Length);
                    delta.Receive(stream, request, totalBytes, accept, size =>
                    {
                        startup.Change(Timeout.Infinite, Timeout.Infinite);
                        received(size);
                    });
                    cancellation.ThrowIfCancellationRequested();
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellation);
                }
            }, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        internal static Task DownloadAsync(IPEndPoint server, byte[] tcpToken, int totalBytes, byte[] have,
            Action<int, byte[]> accept, CancellationToken cancellation)
        {
            if (server == null || tcpToken?.Length != TokenSize || totalBytes <= 0 || accept == null)
                throw new InvalidDataException("Invalid TCP map offer.");
            if (server.Address.IsIPv4MappedToIPv6)
                server = new IPEndPoint(server.Address.MapToIPv4(), server.Port);
            int count = 1 + (totalBytes - 1) / WorldDownload.BlockSize;
            if (have?.Length != (count + 7) / 8) throw new InvalidDataException("Invalid world block bitmap.");
            var request = new byte[TokenSize + have.Length];
            Buffer.BlockCopy(tcpToken, 0, request, 0, TokenSize);
            Buffer.BlockCopy(have, 0, request, TokenSize, have.Length);
            return Task.Factory.StartNew(() =>
            {
                using var socket = new TcpClient(server.AddressFamily)
                    { NoDelay = true, ReceiveTimeout = IdleMs, SendTimeout = StartupMs };
                using var stop = cancellation.Register(socket.Close);
                // The initial deadline covers the handshake AND the first complete block.
                // After that, each socket read has a separate inactivity deadline.
                using var startup = new Timer(_ => socket.Close(), null, count > 32 ? 4500 : StartupMs, Timeout.Infinite);
                try
                {
                    socket.Connect(server);
                    using var stream = socket.GetStream();
                    stream.Write(request, 0, request.Length);
                    bool first = true;
                    for (int i = 0; i < count; i++)
                    {
                        if (!Requested(request, i)) continue;
                        var block = new byte[Math.Min(WorldDownload.BlockSize, totalBytes - i * WorldDownload.BlockSize)];
                        ReadFully(stream, block);
                        if (first)
                        {
                            startup.Change(Timeout.Infinite, Timeout.Infinite);
                            first = false;
                        }
                        cancellation.ThrowIfCancellationRequested();
                        accept(i, block);
                    }
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellation);
                }
            }, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private static void ReadFully(NetworkStream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read == 0) throw new EndOfStreamException("TCP map connection ended early.");
                offset += read;
            }
        }
    }
}
