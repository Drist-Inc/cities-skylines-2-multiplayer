using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Entities;

namespace CS2M.Mods
{
    // The local adapter decides which records define city-owned prefabs.
    // These have to exist when the game resolves PrefabRef during deserialization.
    internal interface IModPrefabDocument : IModDocument
    {
        bool IsSharedPrefab(string key);
    }

    // Bounded data only. The receiver chooses the codec from the negotiated
    // local registry. No external files or CLR type names are deserialized.
    internal sealed class ModDocumentSnapshot
    {
        internal const int Limit = 8 * 1024 * 1024;
        // Negative raw length cannot be a game frame. Keep the extension
        // recognizable in persistent cache files without the wire manifest.
        internal const int Marker = unchecked((int)0xCD324D01);
        internal const int MaxRecords = 4096;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly List<(string Schema, DocumentChange Change)> _records = new();
        private readonly List<(string Schema, DocumentChange Change)> _prefabs = new();
        private readonly HashSet<(string, string)> _seen = new();

        private ModDocumentSnapshot() { }

        internal static byte[] Capture()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Utf8, true);
            writer.Write(Marker);
            writer.Write(0);
            int count = 0;
            foreach (var schema in ModDocuments.RequiredSchemas)
            {
                var adapter = ModDocuments.Adapter(schema);
                var keys = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var key in adapter.Keys())
                    if (++count > MaxRecords || key == null || key.Length > 256 || !keys.Add(key))
                        throw new InvalidDataException("Invalid shared document index");
                foreach (var key in keys)
                {
                    var value = adapter.Read(key);
                    if (!ModDocuments.Valid(adapter, key, value) || value.Length == 0 ||
                        adapter is IModPrefabDocument prefabs && !prefabs.IsSharedPrefab(key))
                        throw new InvalidDataException("Invalid shared record in " + schema);
                    writer.Write(schema);
                    writer.Write(key);
                    writer.Write(value.Length);
                    writer.Write(value);
                    if (stream.Length > Limit) throw new InvalidDataException("Document snapshot too large");
                }
            }
            if (count == 0) return Array.Empty<byte>();
            stream.Position = 4;
            writer.Write((int)stream.Length - 8);
            return stream.ToArray();
        }

        internal static ModDocumentSnapshot Prepare(byte[] snapshot)
        {
            if (snapshot == null || snapshot.Length > Limit) throw new InvalidDataException("Invalid document snapshot");
            using var stream = new MemoryStream(snapshot, false);
            using var reader = new BinaryReader(stream, Utf8);
            if (snapshot.Length != 0 && (snapshot.Length <= 8 || reader.ReadInt32() != Marker ||
                reader.ReadInt32() != snapshot.Length - 8))
                throw new InvalidDataException("Invalid document snapshot header");
            var batch = new ModDocumentSnapshot();
            while (stream.Position < stream.Length)
            {
                string schema = reader.ReadString();
                string key = reader.ReadString();
                int length = reader.ReadInt32();
                var adapter = ModDocuments.Adapter(schema);
                if (batch._seen.Count >= MaxRecords || adapter == null ||
                    key.Length > 256 || !batch._seen.Add((schema, key)) ||
                    length is < 1 or > ModDocuments.MaxBytes || length > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid document snapshot entry");
                var change = new DocumentChange { Key = key, After = reader.ReadBytes(length) };
                if (!ModDocuments.Valid(adapter, key, change.After) ||
                    adapter is IModPrefabDocument owner && !owner.IsSharedPrefab(key))
                    throw new InvalidDataException("Invalid shared record in " + schema);
                var list = adapter is IModPrefabDocument ? batch._prefabs : batch._records;
                list.Add((schema, change));
            }
            // Validate the entire payload before creating any prefab, including
            // records that can only be bound after the registry has loaded.
            if (batch._prefabs.Count > 0) Apply(batch._prefabs);
            return batch;
        }

        internal static void Restore(byte[] snapshot) => Prepare(snapshot).Restore();

        internal void Restore()
        {
            var live = new HashSet<(string, string)>();
            // Only transient records owned by this city are enumerated. Remove
            // leftovers from a previous snapshot, even for an empty host catalog.
            int removed = 0;
            foreach (var schema in ModDocuments.RequiredSchemas)
            {
                var adapter = ModDocuments.Adapter(schema);
                foreach (var key in adapter.Keys())
                {
                    if (++removed > MaxRecords) throw new InvalidDataException("Invalid local document index");
                    if (adapter is IModPrefabDocument) live.Add((schema, key));
                    else if (_seen.Add((schema, key)))
                        _records.Add((schema, new DocumentChange { Key = key, After = Array.Empty<byte>() }));
                }
            }
            // A prefab in the catalog alone does not prove that the loaded
            // network referenced it. Never purge unrelated personal presets.
            foreach (var (schema, change) in _prefabs)
                if (!live.Contains((schema, change.Key)) ||
                    ModDocuments.Adapter(schema).Read(change.Key) is not { } value || !value.SequenceEqual(change.After))
                    throw new InvalidDataException("Unbound or changed city prefab in " + schema);
            Apply(_records);
        }

        private static void Apply(List<(string Schema, DocumentChange Change)> records)
        {
            var error = ModDocuments.Commit(records, Array.Empty<Entity>(), true);
            if (error != null) throw new InvalidDataException(error);
        }
    }
}
