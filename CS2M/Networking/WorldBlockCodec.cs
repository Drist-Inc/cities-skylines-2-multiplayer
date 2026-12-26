using System;
using System.IO;
using MessagePack;

namespace CS2M.Networking
{
    internal static class WorldBlockCodec
    {
        // A MessagePack byte array of up to 32 KiB has a bin8 or bin16 header.
        private const int MaxEncodedLength = WorldDownload.BlockSize + 3;
        private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(MaxEncodedLength));

        public static byte[] Encode(byte[] block, out bool compressed)
        {
            ValidateSize(block);
            compressed = false;
            if (block.Length < Options.CompressionMinLength)
            {
                return block;
            }

            byte[] candidate = MessagePackSerializer.Serialize(block, Options);
            compressed = candidate.Length < block.Length;
            return compressed ? candidate : block;
        }

        public static byte[] Decode(byte[] payload, bool compressed)
        {
            ValidateSize(payload);
            if (!compressed)
            {
                return payload;
            }

            try
            {
                // MessagePack accepts uncompressed values even with LZ4 enabled. Require
                // exactly one Lz4Block extension before asking it to decompress.
                var reader = new MessagePackReader(payload);
                ExtensionHeader header = reader.ReadExtensionFormatHeader();
                if (header.TypeCode != ReservedExtensionTypeCodes.Lz4Block ||
                    header.Length != payload.Length - reader.Consumed)
                {
                    throw new InvalidDataException("Invalid compressed world block header.");
                }

                int encodedLength = reader.ReadInt32();
                if (reader.End || encodedLength <= payload.Length || encodedLength > MaxEncodedLength)
                {
                    throw new InvalidDataException("Invalid compressed world block size.");
                }

                byte[] block = MessagePackSerializer.Deserialize<byte[]>(payload, Options);
                ValidateSize(block);
                if (payload.Length >= block.Length ||
                    encodedLength != block.Length + (block.Length <= byte.MaxValue ? 2 : 3))
                {
                    throw new InvalidDataException("Invalid decompressed world block length.");
                }

                return block;
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or EndOfStreamException
                                       or OverflowException or ArgumentException)
            {
                throw new InvalidDataException("Invalid compressed world block.", ex);
            }
        }

        private static void ValidateSize(byte[] block)
        {
            if (block == null || block.Length == 0 || block.Length > WorldDownload.BlockSize)
            {
                throw new InvalidDataException("Invalid world block size.");
            }
        }
    }
}
