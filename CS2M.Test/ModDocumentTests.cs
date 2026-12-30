extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ModDocumentTests
    {
        private const string Schema = "test.city.v1";
        private const string PrefabSchema = "test.prefab.v1";
        private const int Block = WorldDownload.BlockSize;
        private MessagePackSerializerOptions _model;
        private Collection _adapter;

        private class Collection : IModDocument
        {
            public readonly Dictionary<string, byte[]> City = new();
            public int Writes;
            public byte ThrowOn;
            public bool Accept = true;
            public bool CorruptOnce;
            public virtual IEnumerable<string> Keys() => City.Keys;
            public byte[] Read(string key) => City.TryGetValue(key, out var value) ? value : Array.Empty<byte>();
            public bool IsValid(string key, byte[] value) => value.Length == 0 || value[0] != 255;
            public bool CanApply(string key, byte[] before, byte[] after, Entity[] targets, bool snapshot) =>
                Accept && (snapshot ? targets.Length == 0 : targets.Length == 2);

            public void Write(string key, byte[] value, Entity[] targets, bool snapshot)
            {
                Assert.That(ModDocuments.Applying, Is.True);
                Writes++;
                if (value.Length == 0) City.Remove(key);
                else City[key] = value;
                if (CorruptOnce)
                {
                    CorruptOnce = false;
                    City[key] = new byte[] { 77 };
                }
                if (value.Length > 0 && value[0] == ThrowOn) throw new InvalidOperationException();
            }
        }

        private sealed class Prefabs : Collection, IModPrefabDocument
        {
            // The catalog can contain unrelated local presets. Only the native
            // loader can establish which templates are in use in this city.
            public readonly HashSet<string> InUse = new();
            public override IEnumerable<string> Keys() => InUse;
            public bool IsSharedPrefab(string key) => key.StartsWith("shared-", StringComparison.Ordinal);
        }

        private static Prefabs RegisterPrefabs()
        {
            var prefabs = new Prefabs();
            Assert.That(ModDocuments.Register(PrefabSchema, prefabs), Is.True);
            return prefabs;
        }

        [OneTimeSetUp]
        public void SetUpModel() => _model = MessagePackSerializerOptions.Standard.Configure()
            .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
            .Build();

        [SetUp]
        public void SetUp()
        {
            _adapter = new Collection();
            Assert.That(ModDocuments.Register(Schema, _adapter), Is.True);
        }

        [TearDown]
        public void TearDown() => ModDocuments.Clear();

        private byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, _model);
        private T RoundTrip<T>(T command) where T : CommandBase =>
            (T)MessagePackSerializer.Deserialize<CommandBase>(Encode(command), _model);

        private static EntityNetIdBinding Link(ulong id) => new()
        {
            NetId = id, CanonicalKey = "road-" + id,
            Witness = new RoadWitness { Context = new byte[32], Points = new float[] { 1, 2, 3 } }
        };

        private static ToolActionCommand Request(byte[] before, byte[] after) => new()
        {
            SenderId = 4, ToolName = Schema, ActionSeq = 44, EditKind = DirectEditKind.Document,
            AwaitHost = true, References = { Link(8), Link(3) },
            Definitions = { new() { Document = new DocumentChange
                { Key = "junction", BeforeHash = ModDocuments.Hash(before), After = after } } }
        };

        private static string Commit(ToolActionCommand action) => ModDocuments.Commit(
            new[] { (action.ToolName, action.Definitions.Single().Document) }, new Entity[2], false);

        [Test]
        public void OrderedJournalReplaysTheSameDocumentOnHostAndAuthor()
        {
            var guard = new ToolReplayGuard();
            var journal = new ConstructionJournal();
            var request = RoundTrip(Request(Array.Empty<byte>(), new byte[] { 2 }));
            Assert.That(ModSupport.Instance.RequiredModsForSync, Does.Contain("document/" + Schema));
            Assert.That(ModDocuments.Register(Schema, _adapter), Is.False);
            Assert.That(ModDocuments.Register("not a schema", _adapter), Is.False);
            Assert.That(guard.GetRejection(request, true), Is.Null);
            Assert.That(Commit(request), Is.Null);
            var entry = journal.Append(request, Encode);
            _adapter.City.Clear();
            var replay = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(entry.Receipt, _model);
            Assert.That(replay.Revision, Is.EqualTo(1));
            Assert.That(replay.References.Select(r => r.NetId), Is.EqualTo(new ulong[] { 8, 3 }));
            Assert.That(guard.GetRejection(replay), Is.Null);
            Assert.That(Commit(replay), Is.Null);
            Assert.That(Commit(replay), Is.Not.Null);
            var simultaneous = Request(Array.Empty<byte>(), new byte[] { 3 });
            Assert.That(Commit(simultaneous), Is.Not.Null);
            Assert.That(_adapter.City["junction"], Is.EqualTo(new byte[] { 2 }));
            Assert.That(_adapter.Writes, Is.EqualTo(2));
            _adapter.Accept = false;
            var delete = Request(new byte[] { 2 }, Array.Empty<byte>());
            Assert.That(Commit(delete), Is.Not.Null);
            _adapter.Accept = true;
            Assert.That(Commit(delete), Is.Null);
            Assert.That(_adapter.City, Is.Empty);
        }

        [Test]
        public void RejectsUnknownSchemasMalformedContentAndMixedPayloads()
        {
            var guard = new ToolReplayGuard();
            void Invalid(Action<ToolActionCommand> change)
            {
                var cmd = Request(new byte[] { 1 }, new byte[] { 2 });
                change(cmd);
                Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
            }
            Invalid(cmd => cmd.ToolName = "unregistered");
            Invalid(cmd => cmd.EditKind = DirectEditKind.None);
            Invalid(cmd => cmd.Definitions[0].Property = new PropertyChange());
            Invalid(cmd => cmd.Definitions[0].OriginalNetId = 8);
            Invalid(cmd => cmd.Definitions[0].Document = null);
            Invalid(cmd => cmd.Definitions[0].Document.Key = "x\r\ny");
            Invalid(cmd => cmd.Definitions[0].Document.Key = new string('a', 257));
            Invalid(cmd => cmd.Definitions[0].Document.BeforeHash = new byte[31]);
            foreach (var value in new[] { null, new byte[] { 1 }, new byte[] { 255 },
                new byte[ModDocuments.MaxBytes + 1] })
                Invalid(cmd => cmd.Definitions[0].Document.After = value);
            Invalid(cmd => cmd.References[0].Witness = null);
            Invalid(cmd => cmd.References.Add(Link(8)));
            Invalid(cmd => cmd.References.AddRange(Enumerable.Range(10, 128).Select(i => Link((ulong)i))));
            Invalid(cmd => cmd.AwaitHost = false);
            Assert.That(_adapter.Writes, Is.Zero);
        }

        [Test]
        public void SnapshotPreflightsThenRollsBackIncludingTheThrowingRecord()
        {
            _adapter.City["b"] = new byte[] { 3 };
            _adapter.City["a"] = new byte[] { 2 };
            var snapshot = ModDocumentSnapshot.Capture();
            _adapter.City.Clear();
            _adapter.City["a"] = new byte[] { 1 };
            _adapter.City["old"] = new byte[] { 4 };
            var original = ModDocumentSnapshot.Capture();
            Assert.Throws<InvalidDataException>(() => ModDocumentSnapshot.Restore(snapshot.Take(snapshot.Length - 1).ToArray()));
            Assert.Catch<InvalidDataException>(() => ModDocumentSnapshot.Restore(snapshot.Concat(snapshot).ToArray()));
            var invalid = snapshot.ToArray();
            invalid[invalid.Length - 1] = 255;
            Assert.Catch<InvalidDataException>(() => ModDocumentSnapshot.Restore(invalid));
            Assert.That(_adapter.Writes, Is.Zero);
            _adapter.ThrowOn = 3;
            Assert.Throws<InvalidOperationException>(() => ModDocumentSnapshot.Restore(snapshot));
            Assert.That(ModDocumentSnapshot.Capture(), Is.EqualTo(original));
            Assert.That(ModDocuments.Applying, Is.False);
            _adapter.ThrowOn = 0;
            _adapter.CorruptOnce = true;
            Assert.Throws<InvalidOperationException>(() => ModDocumentSnapshot.Restore(snapshot));
            Assert.That(ModDocumentSnapshot.Capture(), Is.EqualTo(original));
            ModDocumentSnapshot.Restore(snapshot);
            Assert.That(ModDocumentSnapshot.Capture(), Is.EqualTo(snapshot));
            int writes = _adapter.Writes;
            ModDocumentSnapshot.Restore(snapshot);
            Assert.That(_adapter.Writes, Is.EqualTo(writes));
            ModDocumentSnapshot.Restore(Array.Empty<byte>());
            Assert.That(_adapter.City, Is.Empty);
        }

        [Test]
        public void PrepareInstallsOnlyUsedPrefabsAndRestoreBindsTheLoadedCity()
        {
            var prefabs = RegisterPrefabs();
            prefabs.City["shared-road"] = new byte[] { 1 };
            prefabs.InUse.Add("shared-road");
            prefabs.City["shared-unused"] = new byte[] { 2 };
            prefabs.City["private"] = new byte[] { 3 };
            _adapter.City["paint"] = new byte[] { 4 };
            var snapshot = ModDocumentSnapshot.Capture();

            prefabs.InUse.Clear();
            prefabs.City.Clear();
            prefabs.City["private"] = new byte[] { 8 };
            _adapter.City.Clear();
            _adapter.City["old"] = new byte[] { 5 };
            _adapter.Accept = false;
            var prepared = ModDocumentSnapshot.Prepare(snapshot);
            Assert.That(prefabs.City.Keys, Is.EquivalentTo(new[] { "shared-road", "private" }));
            Assert.That(prefabs.City["shared-road"], Is.EqualTo(new byte[] { 1 }));
            Assert.That(prefabs.City["private"], Is.EqualTo(new byte[] { 8 }));
            Assert.That(prefabs.Writes, Is.EqualTo(1));
            Assert.That(_adapter.Writes, Is.Zero);
            Assert.That(_adapter.City.Keys, Is.EquivalentTo(new[] { "old" }));

            // Native load replaces both the active keys and the city records.
            prefabs.InUse.Add("shared-road");
            prefabs.City["shared-road"] = new byte[] { 1 };
            _adapter.City.Clear();
            _adapter.City["leftover"] = new byte[] { 6 };
            _adapter.Accept = true;
            prepared.Restore();
            Assert.That(_adapter.City.Keys, Is.EquivalentTo(new[] { "paint" }));
            Assert.That(_adapter.City["paint"], Is.EqualTo(new byte[] { 4 }));
            Assert.That(prefabs.Writes, Is.EqualTo(1));
            Assert.That(prefabs.City["private"], Is.EqualTo(new byte[] { 8 }));
        }

        // Build an untrusted snapshot in wire order, independent of the host's
        // enumeration order and validation of outgoing documents.
        private static byte[] Snapshot(params (string Schema, string Key, byte Value)[] records)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(ModDocumentSnapshot.Marker);
            writer.Write(0);
            foreach (var record in records)
            {
                writer.Write(record.Schema);
                writer.Write(record.Key);
                writer.Write(1);
                writer.Write(record.Value);
            }
            stream.Position = 4;
            writer.Write((int)stream.Length - 8);
            return stream.ToArray();
        }

        [TestCase(Schema, "paint", 255)]
        [TestCase(PrefabSchema, "private", 2)]
        [TestCase(PrefabSchema, "shared-road", 2)]
        [TestCase(PrefabSchema, "shared-other", 255)]
        public void PrepareChecksTheEntireSnapshotBeforeRegisteringAnyPrefab(string schema, string key, int value)
        {
            var prefabs = RegisterPrefabs();
            prefabs.City["private"] = new byte[] { 7 };
            var snapshot = Snapshot((PrefabSchema, "shared-road", 1), (schema, key, (byte)value));
            Assert.Throws<InvalidDataException>(() => ModDocumentSnapshot.Prepare(snapshot));
            Assert.That(prefabs.Writes, Is.Zero);
            Assert.That(prefabs.City.Keys, Is.EquivalentTo(new[] { "private" }));
            Assert.That(prefabs.City["private"], Is.EqualTo(new byte[] { 7 }));
            Assert.That(_adapter.Writes, Is.Zero);
        }

        [TestCase("inactive")]
        [TestCase("missing")]
        [TestCase("changed")]
        public void RestoreRefusesUnboundPrefabsBeforeChangingAnyOrdinaryRecord(string failure)
        {
            var prefabs = RegisterPrefabs();
            var prepared = ModDocumentSnapshot.Prepare(Snapshot(
                (Schema, "paint", 4), (PrefabSchema, "shared-road", 1), (PrefabSchema, "shared-bridge", 2)));
            prefabs.InUse.Add("shared-road");
            if (failure != "inactive") prefabs.InUse.Add("shared-bridge");
            if (failure == "missing") prefabs.City.Remove("shared-bridge");
            if (failure == "changed") prefabs.City["shared-bridge"] = new byte[] { 9 };
            _adapter.City["unrelated"] = new byte[] { 3 };
            Assert.Throws<InvalidDataException>(() => prepared.Restore());
            Assert.That(prefabs.Writes, Is.EqualTo(2));
            Assert.That(_adapter.Writes, Is.Zero);
            Assert.That(_adapter.City.Keys, Is.EquivalentTo(new[] { "unrelated" }));
            Assert.That(ModDocuments.Applying, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PrepareRollsBackAllPrefabWritesOnExceptionOrFailedReadback(bool corrupt)
        {
            var prefabs = RegisterPrefabs();
            prefabs.City["private"] = new byte[] { 7 };
            prefabs.CorruptOnce = corrupt;
            if (!corrupt) prefabs.ThrowOn = 3;
            var snapshot = Snapshot((PrefabSchema, "shared-a", 2), (PrefabSchema, "shared-b", 3), (Schema, "paint", 4));
            Assert.Throws<InvalidOperationException>(() => ModDocumentSnapshot.Prepare(snapshot));
            Assert.That(prefabs.Writes, Is.EqualTo(4));
            Assert.That(prefabs.City.Keys, Is.EquivalentTo(new[] { "private" }));
            Assert.That(prefabs.City["private"], Is.EqualTo(new byte[] { 7 }));
            Assert.That(_adapter.Writes, Is.Zero);
            Assert.That(ModDocuments.Applying, Is.False);
        }

        [Test]
        public void WarmJoinReusesUnchangedPrefabWithoutRegisteringItAgain()
        {
            var prefabs = RegisterPrefabs();
            prefabs.City["shared-road"] = new byte[] { 1 };
            prefabs.Accept = false;
            var prepared = ModDocumentSnapshot.Prepare(Snapshot((PrefabSchema, "shared-road", 1), (Schema, "paint", 4)));
            prefabs.InUse.Add("shared-road");
            prepared.Restore();
            Assert.That(prefabs.Writes, Is.Zero);
            Assert.That(_adapter.City["paint"], Is.EqualTo(new byte[] { 4 }));
        }

        [Test]
        public void EmptySnapshotRemovesCityRecordsWithoutDeletingCatalogEntries()
        {
            var prefabs = RegisterPrefabs();
            prefabs.City["private"] = new byte[] { 7 };
            prefabs.City["shared-old"] = new byte[] { 8 };
            var prepared = ModDocumentSnapshot.Prepare(Array.Empty<byte>());
            _adapter.City["old"] = new byte[] { 3 };
            prepared.Restore();
            Assert.That(_adapter.City, Is.Empty);
            Assert.That(prefabs.Writes, Is.Zero);
            Assert.That(prefabs.City.Keys, Is.EquivalentTo(new[] { "private", "shared-old" }));
        }

        [Test]
        public void DocumentTailMustLeaveASaveAndFitTheBoundBeforeOpeningCache()
        {
            const int limit = ModDocumentSnapshot.Limit;
            Assert.That(WorldDownload.ValidateDocumentLength(1, 0), Is.Zero);
            Assert.That(WorldDownload.ValidateDocumentLength(limit + 1, limit), Is.EqualTo(limit));
            Assert.Throws<InvalidDataException>(() => WorldDownload.ValidateDocumentLength(limit + 2, limit + 1));
            Assert.Throws<InvalidDataException>(() => WorldDownload.ValidateDocumentLength(5, 5));
            Assert.Throws<InvalidDataException>(() => WorldDownload.ValidateDocumentLength(5, -1));
        }

        [TestCase(1, 0)]
        [TestCase(1, 1)]
        [TestCase(Block - 1, 1)]
        [TestCase(Block, Block)]
        [TestCase(Block + 1, 2 * Block + 1)]
        [TestCase(2 * Block - 1, 4)]
        public void CacheKeepsSaveBlocksAndSeparatesModDataExactly(int saveSize, int documentSize)
        {
            var random = new Random(12);
            var data = new byte[saveSize];
            var docs = new byte[documentSize];
            random.NextBytes(data);
            random.NextBytes(docs);
            var source = new Helpers.SlicedPacketStream(Block);
            source.Write(data, 0, data.Length);
            source.Flush();
            WorldDownload Transfer(WorldDownload previous)
            {
                var blocks = WorldDownload.WithDocuments(source.GetSlices(), docs);
                var upload = new WorldUpload(6);
                upload.MarkSnapshotWritten(42);
                var message = upload.Prepare(blocks, saveSize + documentSize, enablePatches: false, documentBytes: documentSize);
                var wire = RoundTrip(message);
                Assert.That(wire.BlockIndex, Is.EqualTo(documentSize));
                Assert.That(wire.Manifest.SnapshotRevision, Is.EqualTo(42));
                var download = new WorldDownload(wire.Manifest.TotalBytes, wire.Payload, previous);
                for (int i = blocks.Count - 1; i >= 0; i--)
                    if (download.GetBlock(i) == null) Assert.That(download.Add(i, blocks[i]), Is.True);
                var stream = download.ToStream(wire.BlockIndex, out var restored);
                Assert.That(stream.Length, Is.EqualTo(saveSize));
                Assert.That(stream.GetSlices().SelectMany(b => b).SequenceEqual(data), Is.True);
                Assert.That(restored.SequenceEqual(docs), Is.True);
                Assert.That(source.GetSlices().SelectMany(b => b).SequenceEqual(data), Is.True);
                return download;
            }
            var first = Transfer(null);
            Assert.Throws<InvalidDataException>(() => first.ToStream(first.TotalBytes, out _));
            Assert.Throws<InvalidDataException>(() => first.ToStream(-1, out _));
            var repeat = Transfer(first);
            Assert.That(repeat.MemoryHits, Is.EqualTo(repeat.Count));
            if (documentSize == 0) return;
            docs[docs.Length - 1] ^= 1;
            var changed = Transfer(repeat);
            Assert.That(changed.MemoryHits, Is.EqualTo(changed.Count - 1));
        }
    }
}
