using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using CS2M.Systems;
using Game;
using Game.SceneFlow;
using Game.Serialization;
using Game.Settings;
using HarmonyLib;
using Unity.Jobs;
using UnityEngine;
using Hash128 = Colossal.Hash128;
using Version = Game.Version;

namespace CS2M.Helpers
{
    /// <summary>
    ///     This class implements a byte stream of sliced data packets.
    /// </summary>
    public class SlicedPacketStream : Stream
    {
        private readonly int _sliceLength;
        private byte[] _sliceBuffer;

        private readonly List<byte[]> _slices = new();
        private int _sliceReadOffset;
        private int _sliceWriteOffset;

        private int _streamLength;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _streamLength;

        public SlicedPacketStream(int sliceLength)
        {
            _sliceLength = sliceLength;
            _sliceBuffer = new byte[_sliceLength];
        }

        public override long Position
        {
            get => throw new NotImplementedException();
            set => throw new NotImplementedException();
        }

        public override void Flush()
        {
            if (_sliceWriteOffset > 0)
            {
                byte[] slice = new byte[_sliceWriteOffset];
                Array.Copy(_sliceBuffer, 0, slice, 0, _sliceWriteOffset);
                _slices.Add(slice);
                _sliceWriteOffset = 0;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotImplementedException();
        }

        public override void SetLength(long value)
        {
            throw new NotImplementedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }

        public unsafe int Read(byte* pTarget, int bytes)
        {
            // Flush any remaining write bytes
            Flush();

            int readBytes = 0;
            while (readBytes < bytes)
            {
                int id = _sliceReadOffset / _sliceLength;
                int offset = _sliceReadOffset % _sliceLength;
                if (_slices.Count <= id)
                {
                    break;
                }

                byte[] slice = _slices[id];
                if (offset >= slice.Length)
                {
                    break;
                }

                int remain = slice.Length - offset;
                int toRead = Math.Min(remain, bytes - readBytes);

                fixed (byte* pSource = slice)
                {
                    Buffer.MemoryCopy(pSource + offset, pTarget + readBytes, bytes - readBytes, toRead);
                }

                _sliceReadOffset += toRead;
                readBytes += toRead;
            }

            return readBytes;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (offset + count > buffer.Length)
            {
                return;
            }

            _streamLength += count;
            while (count > 0)
            {
                int sliceRemain = _sliceBuffer.Length - _sliceWriteOffset;
                int addHere = Math.Min(sliceRemain, count);
                Array.Copy(buffer, offset, _sliceBuffer, _sliceWriteOffset, addHere);
                _sliceWriteOffset += addHere;
                offset += addHere;
                count -= addHere;

                if (_sliceWriteOffset == _sliceBuffer.Length)
                {
                    _slices.Add(_sliceBuffer);
                    _sliceBuffer = new byte[_sliceLength];
                    _sliceWriteOffset = 0;
                }
            }
        }

        public List<byte[]> GetSlices()
        {
            return _slices;
        }

        public bool AppendSlice(byte[] slice, bool takeOwnership = false)
        {
            if (slice == null || slice.Length > _sliceLength)
            {
                return false;
            }

            if (slice.Length == 0)
            {
                return true;
            }

            if (takeOwnership)
            {
                _slices.Add(slice);
            }
            else
            {
                byte[] copy = new byte[slice.Length];
                Buffer.BlockCopy(slice, 0, copy, 0, slice.Length);
                _slices.Add(copy);
            }

            _streamLength += slice.Length;
            return true;
        }

        public void Clear()
        {
            _slices.Clear();
            _sliceReadOffset = 0;
            _sliceWriteOffset = 0;
            _streamLength = 0;
        }
    }

    /// <summary>
    ///     Simple wrapper class around SaveGameData to simulate a save game.
    /// </summary>
    internal class SaveWrapper : SaveGameData
    {
        public SaveWrapper()
        {
            id = Identifier.None;
        }

        public override string ToString()
        {
            return "Multiplayer Save Game";
        }
    }

    public partial class SaveLoadHelper : GameSystemBase
    {
        private SaveGameSystem _saveGameSystem;
        private bool _savingWorld;

        protected override void OnCreate()
        {
            base.OnCreate();
            _saveGameSystem = World.GetOrCreateSystemManaged<SaveGameSystem>();
            Enabled = false;
        }

        public Task<SlicedPacketStream> SaveGame(int sliceLength, Action snapshotWritten = null) =>
            SaveGame(sliceLength, snapshotWritten, CancellationToken.None);

        internal async Task<SlicedPacketStream> SaveGame(int sliceLength, Action snapshotWritten, CancellationToken cancellation,
            Action beforeSave = null)
        {
            // Cancel a queued join while waiting for the current writer. Once
            // RunOnce has begun it must finish and restore the autosave setting.
            cancellation.ThrowIfCancellationRequested();
            while (_savingWorld || _saveGameSystem.Enabled)
            {
                await Task.Delay(10, cancellation);
                cancellation.ThrowIfCancellationRequested();
            }

            var watch = new Stopwatch();
            watch.Start();

            var registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            registry.EnsureAllPersistentEntitiesRegistered();
            beforeSave?.Invoke();
            // Disable auto-save so it doesn't collide with our save process
            bool autoSaveEnabled = SharedSettings.instance.general.autoSave;
            SharedSettings.instance.general.autoSave = false;
            _savingWorld = true;
            registry.SnapshotWritten += snapshotWritten;

            try
            {
                var stream = new SlicedPacketStream(sliceLength);
                _saveGameSystem.stream = stream;
                _saveGameSystem.context = new Context(Purpose.SaveGame, Version.current, Hash128.Empty);
                await _saveGameSystem.RunOnce();
                stream.Flush();
                Log.Info($"[SaveGame] Save ({stream.Length} bytes) took {watch.ElapsedMilliseconds}ms");
                return stream;
            }
            finally
            {
                registry.SnapshotWritten -= snapshotWritten;
                _savingWorld = false;
                SharedSettings.instance.general.autoSave = autoSaveEnabled;
            }
        }

        public async Task<bool> LoadGame(SlicedPacketStream data)
        {
            var saveGame = new SaveWrapper();
            ReadSystemPatch.Stream = data;
            AssetDataPatch.OverrideAssetData = true;
            try
            {
                return await GameManager.instance.Load(GameMode.Game, Purpose.LoadGame, saveGame);
            }
            finally
            {
                AssetDataPatch.OverrideAssetData = false;
                ReadSystemPatch.Stream = null;
            }
        }

        protected override void OnUpdate()
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>
    ///     This patch overrides the ReadBytes method that is called while deserializing a save game.
    ///     Instead of loading it from file, the bytes are extracted from our PacketStream.
    /// </summary>
    [HarmonyPatch]
    // ReSharper disable once ClassNeverInstantiated.Global
    internal class ReadSystemPatch
    {
        public static SlicedPacketStream Stream;

        public static unsafe bool Prefix(void* data, int bytes)
        {
            if (Stream == null)
            {
                return true;
            }

            int readBytes = Stream.Read((byte*)data, bytes);
            if (readBytes != bytes)
            {
                throw new IOException("Failed to read from multiplayer stream!");
            }

            return false;
        }

        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return typeof(StreamBinaryReader).GetMethod("ReadBytes",
                new[] { typeof(void).MakePointerType(), typeof(int) });
            yield return typeof(StreamBinaryReader).GetMethod("ReadBytes",
                new[] { typeof(void).MakePointerType(), typeof(int), typeof(JobHandle).MakeByRefType() });
        }
    }

    /// <summary>
    ///     This patch makes our custom SaveWrapper usable without throwing an exception.
    /// </summary>
    [HarmonyPatch(typeof(AssetData))]
    [HarmonyPatch(nameof(AssetData.GetAsyncReadDescriptor))]
    // ReSharper disable once ClassNeverInstantiated.Global
    internal class AssetDataPatch
    {
        public static bool OverrideAssetData;

        // ReSharper disable once InconsistentNaming
        public static bool Prefix(AssetData __instance, ref AsyncReadDescriptor __result)
        {
            if (!OverrideAssetData || !(__instance is SaveWrapper))
            {
                return true;
            }

            __result = new AsyncReadDescriptor("Multiplayer", "multiplayer");
            return false;
        }
    }
}
