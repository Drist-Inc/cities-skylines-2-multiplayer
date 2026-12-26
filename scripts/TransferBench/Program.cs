using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using CS2M.Networking;
using LiteNetLib;

// Only loopback sockets on ephemeral ports. Measure the same uncompressed file on a
// connected transport, excluding disk reads, handshakes, game loading and cache hits.
// TCP and LiteNetLib carry identical, indexed 32 KiB records. Time through verification,
// never just through admission to OS or LiteNetLib send queues.
internal static class Program
{
    private const int Block = 32768;
    private const int MiB = 1024 * 1024;
    private static byte[][] _records;
    private static byte[] _digest;
    private static int _length;
    private static int _limit;
    private static int _timeoutMs;

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length is < 1 or > 3 || !int.TryParse(args.ElementAtOrDefault(1) ?? "16", out _limit) ||
            _limit is < 1 or > 256 || !int.TryParse(args.ElementAtOrDefault(2) ?? "3", out int runs) ||
            runs is < 1 or > 10)
        {
            Console.Error.WriteLine("Usage: dotnet run --project scripts/TransferBench -c Release -- FILE [MiB/s 1..256] [pairs 1..10]");
            return 2;
        }

        try
        {
            using (var file = File.OpenRead(args[0]))
            {
                if (file.Length is <= 0 or > 256 * MiB) throw new InvalidDataException("Expected 1 byte to 256 MiB.");
                _length = (int)file.Length;
                _digest = SHA256.HashData(file);
                file.Position = 0;
                _records = new byte[(_length - 1) / Block + 1][];
                for (int i = 0; i < _records.Length; i++)
                {
                    var packet = _records[i] = new byte[4 + Math.Min(Block, _length - i * Block)];
                    BinaryPrimitives.WriteInt32LittleEndian(packet, i);
                    file.ReadExactly(packet.AsSpan(4));
                }
            }
            _timeoutMs = 30000 + (int)(2000L * _length / (_limit * MiB));
            Console.WriteLine($"loopback, bytes={_length}, payload cap={_limit} MiB/s, pairs={runs}, SHA-256={Convert.ToHexString(_digest)}");
            for (int round = 0; round < runs; round++)
            {
                if (round % 2 == 0) { Tcp(); Udp(); }
                else { Udp(); Tcp(); }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    // Both senders allow the same initial one-block burst. The rate applies to useful
    // bytes, not packet headers, acknowledgments or retransmissions.
    private static bool Due(Stopwatch clock, int index) =>
        index * (long)Block <= clock.Elapsed.TotalSeconds * _limit * MiB;

    private sealed class Transfer
    {
        private readonly byte[] _received = new byte[_length];
        private readonly bool[] _seen = new bool[_records.Length];
        private int _count;
        public readonly Stopwatch Clock = new();
        public bool Done => _count == _records.Length;

        public void Add(ReadOnlySpan<byte> packet)
        {
            int index = BinaryPrimitives.ReadInt32LittleEndian(packet);
            if ((uint)index >= _seen.Length || _seen[index] || packet.Length != _records[index].Length)
                throw new InvalidDataException("Unexpected, duplicate or invalid block.");
            packet[4..].CopyTo(_received.AsSpan(index * Block));
            _seen[index] = true;
            _count++;
        }

        public void Report(string protocol)
        {
            if (!Done || !SHA256.HashData(_received).AsSpan().SequenceEqual(_digest))
                throw new InvalidDataException($"{protocol}: failed payload verification.");
            Clock.Stop();
            Console.WriteLine($"{protocol}: {Clock.Elapsed.TotalSeconds:F3} s, {_length / (double)MiB / Clock.Elapsed.TotalSeconds:F2} MiB/s, {_count} blocks verified");
        }
    }

    private static void Tcp()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var client = new TcpClient { NoDelay = true, ReceiveTimeout = _timeoutMs };
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        using var host = listener.AcceptTcpClient();
        host.NoDelay = true;
        host.SendTimeout = _timeoutMs;
        var transfer = new Transfer();
        var tx = host.GetStream();
        var rx = client.GetStream();
        var buffer = new byte[Block + 4];
        transfer.Clock.Start();
        var sender = Task.Run(() =>
        {
            for (int i = 0; i < _records.Length; i++)
            {
                while (!Due(transfer.Clock, i)) Thread.Sleep(1);
                if (transfer.Clock.ElapsedMilliseconds > _timeoutMs) throw new TimeoutException("TCP send timeout.");
                tx.Write(_records[i]);
            }
        });
        foreach (var record in _records)
        {
            rx.ReadExactly(buffer, 0, record.Length);
            transfer.Add(buffer.AsSpan(0, record.Length));
            if (transfer.Clock.ElapsedMilliseconds > _timeoutMs) throw new TimeoutException("TCP receive timeout.");
        }
        sender.GetAwaiter().GetResult();
        transfer.Report("TCP");
    }

    private static NetManager Manager(EventBasedNetListener listener) => new(listener)
    {
        IPv6Enabled = false, MtuDiscovery = true, AutoRecycle = true, EnableStatistics = true,
        PingInterval = 400, ChannelsCount = 2 + WorldTransferPacer.MaxLanes, UpdateTime = 1
    };

    private static void Udp()
    {
        var sl = new EventBasedNetListener();
        var cl = new EventBasedNetListener();
        var host = Manager(sl);
        var client = Manager(cl);
        var transfer = new Transfer();
        var pacer = new WorldTransferPacer();
        string key = Guid.NewGuid().ToString();
        NetPeer peer = null;
        bool ready = false;
        sl.ConnectionRequestEvent += request => request.AcceptIfKey(key);
        sl.PeerConnectedEvent += connection => peer = connection;
        cl.PeerConnectedEvent += _ => ready = true;
        cl.NetworkReceiveEvent += (_, reader, _, delivery) =>
        {
            if (delivery != DeliveryMethod.ReliableOrdered) throw new InvalidDataException("Bad UDP delivery mode.");
            transfer.Add(reader.GetRemainingBytesSpan());
        };
        try
        {
            if (!host.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) ||
                !client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0))
                throw new IOException("Cannot bind loopback UDP.");
            client.Connect(new IPEndPoint(IPAddress.Loopback, host.LocalPort), key);
            var wait = Stopwatch.StartNew();
            while (!ready || peer == null)
            {
                if (wait.ElapsedMilliseconds > 5000) throw new TimeoutException("UDP connect timeout.");
                host.PollEvents();
                client.PollEvents();
                Thread.Sleep(1);
            }
            int sent = 0, peak = 1;
            int Queued(int lane) => peer.GetPacketsCountInReliableQueue(WorldTransferPacer.Channel(lane), true);
            transfer.Clock.Start();
            while (!transfer.Done)
            {
                host.PollEvents();
                client.PollEvents();
                if (transfer.Clock.ElapsedMilliseconds > _timeoutMs || peer.ConnectionState != ConnectionState.Connected)
                    throw new TimeoutException("UDP disconnected or timed out.");
                while (sent < _records.Length && Due(transfer.Clock, sent))
                {
                    int lane = pacer.SelectLane(transfer.Clock.ElapsedMilliseconds, peer.RoundTripTime,
                        peer.Statistics.PacketLoss, Queued);
                    if (lane < 0) break;
                    peak = Math.Max(peak, pacer.LaneCount);
                    peer.Send(_records[sent++], WorldTransferPacer.Channel(lane), DeliveryMethod.ReliableOrdered);
                }
                if (!transfer.Done) Thread.Sleep(1);
            }
            transfer.Report($"UDP LiteNetLib ReliableOrdered ({peak} lanes peak)");
        }
        finally
        {
            client.Stop();
            host.Stop();
        }
    }
}
