using System;
using System.Collections.Generic;
using System.IO;
using System.Security;

namespace CS2M.Networking
{
    // Per snapshot, on the game thread only. Keep the common case in memory.
    // Once we spill, every later packet follows the file tail, even while the
    // memory prefix is being drained and has room again.
    internal sealed class WorldEditQueue : IDisposable
    {
        private const int MemoryBytes = 16 * 1024 * 1024;
        private const int MemoryPackets = 8192;
        private const int FileBytes = 128 * 1024 * 1024;
        private readonly Queue<byte[]> _memory = new();
        private int _bytes;
        private Stream _file;
        private BinaryReader _reader;
        private BinaryWriter _writer;
        private int _written, _read;
        private readonly Func<Stream> _open;

        internal WorldEditQueue(Func<Stream> open = null) => _open = open ?? Open;
        internal bool HasPackets => _memory.Count != 0 || _read < _written;
        internal string Failure { get; private set; }

        internal static FileStream Open() => new FileStream(
            Path.Combine(Path.GetTempPath(), "cs2m-edits-" + Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);

        private static bool StorageError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException
                or ArgumentException or ObjectDisposedException;

        internal bool Enqueue(byte[] packet)
        {
            if (Failure != null) return false;
            if (_file == null && _memory.Count < MemoryPackets && packet.Length <= MemoryBytes - _bytes)
            {
                _memory.Enqueue(packet);
                _bytes += packet.Length;
                return true;
            }

            if (packet.Length > FileBytes - sizeof(int) - _written) return Fail("temporary file limit");
            try
            {
                if (_file == null)
                {
                    _file = _open();
                    _writer = new BinaryWriter(_file);
                    _reader = new BinaryReader(_file);
                }
                if (_file.Position != _written) _file.Position = _written;
                _writer.Write(packet.Length);
                _writer.Write(packet);
                _written += sizeof(int) + packet.Length;
                return true;
            }
            catch (Exception ex) when (StorageError(ex))
            {
                return Fail("writing pending edits, " + ex.GetType().Name);
            }
        }

        internal bool TryTake(out byte[] packet)
        {
            packet = null;
            if (_memory.Count > 0)
            {
                packet = _memory.Dequeue();
                _bytes -= packet.Length;
                return true;
            }
            if (_read == _written) return false;
            try
            {
                if (_file.Position != _read) _file.Position = _read;
                int length = _reader.ReadInt32();
                if (length < 0 || length > _written - _read - sizeof(int)) return Fail("invalid edit length");
                var data = _reader.ReadBytes(length);
                if (data.Length != length) return Fail("incomplete edit");
                _read += sizeof(int) + length;
                packet = data;
                return true;
            }
            catch (Exception ex) when (StorageError(ex))
            {
                return Fail("reading pending edits, " + ex.GetType().Name);
            }
        }

        internal bool Fail(string reason)
        {
            Failure = reason;
            Dispose();
            return false;
        }

        public void Dispose()
        {
            _memory.Clear();
            _bytes = _read = _written = 0;
            // Both binary wrappers share this one stream. They only read and
            // write primitives and bytes, and never hold buffered characters.
            try { _file?.Dispose(); }
            catch (Exception ex) when (StorageError(ex)) { }
            _reader = null;
            _writer = null;
            _file = null;
        }
    }
}
