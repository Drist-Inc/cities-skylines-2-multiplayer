using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Colossal.IO.AssetDatabase;

namespace CS2M.Mods
{
    internal static class PlaysetInventory
    {
        private static readonly ConditionalWeakTable<object, PackageCache> Cache = new();

        // The game indexes the package itself and its individual assets. Read
        // only the registered containers, never the download cache or the SDK.
        internal static IEnumerable<string> RequiredPackages() =>
            ActivePackages().Select(p => p.Key + " |" + p.Digest);

        internal static IEnumerable<(string Name, string Key, string Digest)> ActivePackages()
        {
            foreach (var package in AssetDatabase.global.GetAssets(default(SearchFilter<PackageAsset>)))
            {
                if (package.database is not (AssetDatabase<ParadoxMods> or AssetDatabase<User>)) continue;
                var meta = package.GetMeta();
                if (package.database is AssetDatabase<ParadoxMods> pdx)
                {
                    if (pdx.dataSource is not ParadoxModsDataSource source)
                        throw new InvalidDataException("Active package list unavailable");
                    if (string.IsNullOrEmpty(meta.platformID) || !source.ContainsActiveMod(meta.platformID)) continue;
                }
                else if (!IsLocalModFolder(meta.subPath)) continue;

                string key = PackageKey(meta.fileName, meta.extension, meta.size);
                if (key == null) continue;
                if (!package.isValid || !meta.persistent)
                    throw new InvalidDataException("Active package file unavailable");
                var cache = Cache.GetValue(package, _ => new PackageCache());
                var name = meta.fileName.Normalize(NormalizationForm.FormC).ToLowerInvariant() + ".cok";
                yield return (name, key, cache.GetDigest(meta.path, meta.size, meta.lastWriteTime, package.GetReadStream));
            }
        }

        // The user database also includes private city saves and maps in .cok
        // containers. Only accept content installed under the mod roots.
        internal static bool IsLocalModFolder(string subPath)
        {
            if (string.IsNullOrEmpty(subPath)) return false;
            var parts = subPath.Replace('\\', '/').TrimStart('/').Split('/');
            return (string.Equals(parts[0], "Mods", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(parts[0], "CustomAssets", StringComparison.OrdinalIgnoreCase)) &&
                !parts.Contains("..");
        }

        // SourceMeta.fileName excludes the extension. Workshop metadata, paths
        // and generated .cid files can vary between identical installations.
        internal static string PackageKey(string name, string extension, long bytes)
        {
            if (!string.Equals(extension, ".cok", StringComparison.OrdinalIgnoreCase)) return null;
            if (bytes <= 0 || string.IsNullOrWhiteSpace(name) || name.Length > 255 ||
                name.Any(c => char.IsControl(c) || c == '/' || c == '\\' || c == ':'))
                throw new InvalidDataException("Invalid package metadata");
            string key = name.Normalize(NormalizationForm.FormC).ToLowerInvariant();
            return FormattableString.Invariant($"{key}.cok [{bytes} B]");
        }

        // One result per registered asset, released with the asset. Neither
        // the local path nor the source stream is part of the network key.
        internal sealed class PackageCache
        {
            private string _path;
            private DateTime _modified;
            private long _length;
            private string _digest;

            internal string GetDigest(string path, long length, DateTime modified, Func<Stream> open)
            {
                lock (this)
                {
                    if (_digest != null && !string.IsNullOrEmpty(path) && modified != default &&
                        _path == path && _length == length && _modified == modified) return _digest;
                    _digest = null;
                    using var stream = open();
                    var digest = DirectoryDigest(stream, length);
                    _path = path;
                    _length = length;
                    _modified = modified;
                    return _digest = digest;
                }
            }
        }

        // ZIP directories contain the stored names, CRCs, lengths and local
        // offsets. This compares the index, not the integrity of payload bytes.
        // Keep the footer in the digest to match scripts/Check-Playset.ps1.
        private const int MaxIndexBytes = 16 * 1024 * 1024;
        private static InvalidDataException BadZip() => new("Invalid or oversized COK directory");

        private static int U16(byte[] b, int i) => b[i] | b[i + 1] << 8;
        private static long U32(byte[] b, int i) => U16(b, i) + ((long)U16(b, i + 2) << 16);
        private static long U64(byte[] b, int i)
        {
            var value = U32(b, i) | U32(b, i + 4) << 32;
            return value >= 0 ? value : throw BadZip();
        }

        private static byte[] ReadAt(Stream stream, long offset, int count)
        {
            if (offset < 0 || count < 0 || offset > stream.Length - count) throw BadZip();
            stream.Position = offset;
            var bytes = new byte[count];
            for (int i = 0; i < count;)
            {
                int n = stream.Read(bytes, i, count - i);
                if (n <= 0) throw BadZip();
                i += n;
            }
            return bytes;
        }

        internal static string DirectoryDigest(Stream stream, long length)
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek ||
                length < 22 || length != stream.Length) throw BadZip();

            // Normal packages have no comment. Only search the bounded ZIP
            // comment area when the fixed end record is not at EOF.
            byte[] end = ReadAt(stream, length - 22, 22);
            int p = 0;
            if (U32(end, 0) != 0x06054b50 || U16(end, 20) != 0)
            {
                int tail = (int)Math.Min(length, 22 + ushort.MaxValue);
                end = ReadAt(stream, length - tail, tail);
                p = tail - 22;
                while (p >= 0 && (U32(end, p) != 0x06054b50 || U16(end, p + 20) != tail - p - 22)) p--;
            }
            if (p < 0 || U32(end, p + 4) != 0 || U16(end, p + 8) != U16(end, p + 10)) throw BadZip();
            long footer = length - end.Length + p;
            long entries = U16(end, p + 10);
            long size = U32(end, p + 12);
            long offset = U32(end, p + 16);
            if (entries == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue ||
                offset + size != footer)
            {
                byte[] locator = ReadAt(stream, footer - 20, 20);
                if (U32(locator, 0) != 0x07064b50 || U32(locator, 4) != 0 || U32(locator, 16) != 1) throw BadZip();
                long record = U64(locator, 8);
                if (record > footer - 76 || length - record > MaxIndexBytes) throw BadZip();
                byte[] zip64 = ReadAt(stream, record, 56);
                if (U32(zip64, 0) != 0x06064b50 || U64(zip64, 4) != footer - 32 - record ||
                    U64(zip64, 16) != 0 || U64(zip64, 24) != U64(zip64, 32)) throw BadZip();
                long ZipValue(long previous, long placeholder, int field)
                {
                    long value = U64(zip64, field);
                    return previous == placeholder || previous == value ? value : throw BadZip();
                }
                entries = ZipValue(entries, ushort.MaxValue, 32);
                size = ZipValue(size, uint.MaxValue, 40);
                offset = ZipValue(offset, uint.MaxValue, 48);
                footer = record;
            }

            if (offset != footer - size || entries == 0 || entries > size / 46 ||
                length - offset > MaxIndexBytes) throw BadZip();
            var directory = ReadAt(stream, offset, (int)(length - offset));
            int position = 0;
            for (long i = 0; i < entries; i++)
            {
                if (position > size - 46 || U32(directory, position) != 0x02014b50 ||
                    U16(directory, position + 28) == 0 || U16(directory, position + 34) != 0)
                    throw BadZip();
                position += 46 + U16(directory, position + 28) + U16(directory, position + 30) +
                    U16(directory, position + 32);
            }
            if (position != size || stream.Length != length) throw BadZip();
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(directory)).Replace("-", "").ToLowerInvariant();
        }
    }
}
