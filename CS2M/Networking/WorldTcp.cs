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
    // Optional, single-use fast path for one authorized peer's snapshot. UDP owns
    // the manifest, digest checks, final Have bitmap, and any remaining blocks.
    // TCP request = token || bitmap. Response = missing raw blocks in ascending order.
    internal sealed class WorldTcp : IDisposable
    {
        internal const int TokenSize = 32;
        internal const int OfferTimeoutMs = 30000;
        private const int StartupMs = 1800;
        private const int IdleMs = 5000;
        private readonly byte[] _token = new byte[TokenSize];
        private readonly TcpListener _listener;
        private readonly object _gate = new();
        private TcpClient _active;
        private bool _closed;
        private long _lastProgress = Stopwatch.GetTimestamp();
        private long _written;

        internal byte[] Token => (byte[])_token.Clone();
        internal long Written => Interlocked.Read(ref _written);
        internal long IdleMilliseconds =>
            (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastProgress)) * 1000 / Stopwatch.Frequency;

        private WorldTcp(IPAddress address, int port)
        {
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(_token);
            _listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        }

        internal static WorldTcp TryOffer(IPAddress peer, int port, IReadOnlyList<byte[]> blocks)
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
                offer = new WorldTcp(address, port);
                offer._listener.Start(1);
                _ = Task.Run(() => offer.Serve(peer, blocks));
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

        private void Serve(IPAddress peer, IReadOnlyList<byte[]> blocks)
        {
            try
            {
                using var expiry = new Timer(_ => Dispose(), null, OfferTimeoutMs, Timeout.Infinite);
                using var socket = _listener.AcceptTcpClient();
                lock (_gate)
                {
                    if (_closed) return;
                    _active = socket;
                }
                if (!(socket.Client.RemoteEndPoint is IPEndPoint endpoint) || !endpoint.Address.Equals(peer)) return;
                socket.ReceiveTimeout = StartupMs;
                socket.SendTimeout = IdleMs;
                socket.NoDelay = true;
                using var stream = socket.GetStream();
                var request = new byte[TokenSize + (blocks.Count + 7) / 8];
                ReadFully(stream, request);
                int mismatch = 0;
                for (int i = 0; i < TokenSize; i++) mismatch |= request[i] ^ _token[i];
                if (mismatch != 0) return;

                expiry.Change(Timeout.Infinite, Timeout.Infinite);
                for (int i = 0; i < blocks.Count; i++)
                {
                    if ((request[TokenSize + (i >> 3)] & (1 << (i & 7))) != 0) continue;
                    byte[] data = blocks[i];
                    stream.Write(data, 0, data.Length);
                    Interlocked.Add(ref _written, data.Length);
                    Interlocked.Exchange(ref _lastProgress, Stopwatch.GetTimestamp());
                }
                // Let the client close first after verifying the last block. Keeping
                // TIME_WAIT on its ephemeral port lets Windows reoffer our fixed port
                // immediately for the next join. The UDP receipt also closes this read.
                socket.ReceiveTimeout = IdleMs;
                stream.ReadByte();
            }
            catch (Exception ex) when (IsTransportError(ex))
            {
                // No retry on this socket. The client will report verified blocks over UDP.
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _listener.Stop();
                _active?.Close();
                _active = null;
            }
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
            return Task.Run(() =>
            {
                using var socket = new TcpClient(server.AddressFamily)
                    { NoDelay = true, ReceiveTimeout = IdleMs, SendTimeout = StartupMs };
                using var stop = cancellation.Register(socket.Close);
                // The initial deadline covers the handshake AND the first complete block.
                // After that, each socket read has a separate inactivity deadline.
                using var startup = new Timer(_ => socket.Close(), null, StartupMs, Timeout.Infinite);
                try
                {
                    socket.Connect(server);
                    using var stream = socket.GetStream();
                    stream.Write(request, 0, request.Length);
                    bool first = true;
                    for (int i = 0; i < count; i++)
                    {
                        if ((request[TokenSize + (i >> 3)] & (1 << (i & 7))) != 0) continue;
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
            }, cancellation);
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
