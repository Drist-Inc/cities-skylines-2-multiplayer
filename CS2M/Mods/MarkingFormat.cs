using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace CS2M.Mods
{
    // Closed tree of local records. The schema fixes the types and order of
    // fields. Packets have no object tags, type names, file paths or JSON.
    internal static class MarkingFormat
    {
        private const int MaxBytes = 256 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly Dictionary<Type, FieldInfo[]> Fields =
            typeof(MarkingDocument).GetNestedTypes(BindingFlags.NonPublic)
                .Where(t => !t.Name.StartsWith("<", StringComparison.Ordinal))
                .Concat(new[] { typeof(MarkingDocument) }).ToDictionary(t => t,
                    t => t.GetFields(BindingFlags.Instance | BindingFlags.Public)
                        .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray());

        private static void Require(bool condition)
        {
            if (!condition) throw new InvalidDataException("Invalid marking document");
        }

        internal static byte[] Encode(MarkingDocument doc)
        {
            if (doc.Layout.Empty) return Array.Empty<byte>();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Utf8, true);
            int budget = 8192;
            Transfer(typeof(MarkingDocument), doc, null, writer, ref budget);
            writer.Flush();
            Require(stream.Length <= MaxBytes && doc.Valid(doc.Key));
            return stream.ToArray();
        }

        internal static MarkingDocument Decode(string key, byte[] bytes)
        {
            Require(bytes?.Length is > 0 and <= MaxBytes);
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream, Utf8);
            int budget = 8192;
            var doc = (MarkingDocument)Transfer(typeof(MarkingDocument), null, reader, null, ref budget);
            Require(stream.Position == stream.Length && doc.Valid(key));
            return doc;
        }

        private static object Transfer(Type type, object source, BinaryReader reader, BinaryWriter writer, ref int budget)
        {
            bool read = reader != null;
            if (type == typeof(int))
            {
                if (read) return reader.ReadInt32();
                writer.Write((int)source);
            }
            else if (type == typeof(ulong))
            {
                if (read) return reader.ReadUInt64();
                writer.Write((ulong)source);
            }
            else if (type == typeof(float))
            {
                float n = read ? reader.ReadSingle() : (float)source;
                Require(Math.Abs(n) <= 50000);
                if (read) return n;
                writer.Write(n);
            }
            else if (type == typeof(bool))
            {
                if (read)
                {
                    byte flag = reader.ReadByte();
                    Require(flag <= 1);
                    return flag == 1;
                }
                writer.Write((bool)source);
            }
            else if (type == typeof(string))
            {
                int length = read ? reader.ReadByte() : 0;
                var text = read ? Utf8.GetString(reader.ReadBytes(length), 0, length) : (string)source ?? "";
                Require(text.Length <= 96 && !text.Any(char.IsControl) && text.IndexOf('<') < 0 && text.IndexOf('>') < 0);
                if (read) return text;
                var bytes = Utf8.GetBytes(text);
                Require(bytes.Length <= 255);
                writer.Write((byte)bytes.Length);
                writer.Write(bytes);
            }
            else if (type == typeof(byte[]))
            {
                if (read) return reader.ReadBytes(32);
                Require(((byte[])source).Length == 32);
                writer.Write((byte[])source);
            }
            else if (type.IsArray || type.IsGenericType)
            {
                int count = read ? reader.ReadUInt16() : ((IList)source).Count;
                Require(count <= 256 && (budget -= count) >= 0);
                var item = type.IsArray ? type.GetElementType() : type.GenericTypeArguments[0];
                if (!read) writer.Write((ushort)count);
                var list = read ? (IList)(type.IsArray ? Array.CreateInstance(item, count) : Activator.CreateInstance(type))
                    : (IList)source;
                for (int i = 0; i < count; i++)
                {
                    var value = Transfer(item, read ? null : list[i], reader, writer, ref budget);
                    if (!read) continue;
                    if (type.IsArray) list[i] = value;
                    else list.Add(value);
                }
                return list;
            }
            else
            {
                var fields = Fields[type];
                var record = read ? Activator.CreateInstance(type) : source;
                foreach (var field in fields)
                {
                    var value = Transfer(field.FieldType, read ? null : field.GetValue(record), reader, writer, ref budget);
                    if (read) field.SetValue(record, value);
                }
                return record;
            }
            return source;
        }

        // Build bindings from the already loaded JunctionStoreCodec.Export
        // return type. Native constructors run only after decoding and checks.
        internal sealed class Binding
        {
            private readonly Dictionary<Type, (Type Native, FieldInfo[] Fields)> _types = new();

            internal Binding(Type native) => Bind(typeof(MarkingDocument.Design), native);

            private void Bind(Type local, Type native)
            {
                if (local == native || local == typeof(int) && native.IsEnum && Enum.GetUnderlyingType(native) == typeof(int)) return;
                if (local.IsGenericType && native.IsGenericType &&
                    native.GetGenericTypeDefinition() == typeof(List<>))
                {
                    Bind(local.GenericTypeArguments[0], native.GenericTypeArguments[0]);
                    return;
                }
                if (!Fields.TryGetValue(local, out var fields) || native.Namespace != "JunctionMarkings.Geo")
                    throw new NotSupportedException($"Unsupported marking field {local.Name}");
                if (_types.TryGetValue(local, out var found))
                {
                    Require(found.Native == native);
                    return;
                }
                var counterparts = fields.Select(f => native.GetField(f.Name, BindingFlags.Public | BindingFlags.Instance)
                    ?? throw new MissingFieldException(native.FullName, f.Name)).ToArray();
                _types.Add(local, (native, counterparts));
                for (int i = 0; i < fields.Length; i++) Bind(fields[i].FieldType, counterparts[i].FieldType);
            }

            internal MarkingDocument.Design Capture(object native)
            {
                var result = (MarkingDocument.Design)Copy(typeof(MarkingDocument.Design), native, false);
                result.AnchorOffsets.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                return result;
            }

            internal object Materialize(MarkingDocument.Design design) =>
                Copy(typeof(MarkingDocument.Design), design, true);

            private object Copy(Type local, object source, bool toNative)
            {
                var binding = _types[local];
                var result = Activator.CreateInstance(toNative ? binding.Native : local);
                var ours = Fields[local];
                for (int i = 0; i < ours.Length; i++)
                {
                    var here = ours[i];
                    var there = binding.Fields[i];
                    var output = toNative ? there : here;
                    var value = (toNative ? here : there).GetValue(source);
                    var type = here.FieldType;
                    if (type == typeof(string)) value ??= "";
                    else if (type == typeof(float[])) value ??= Array.Empty<float>();
                    else if (there.FieldType.IsEnum)
                        value = toNative ? Enum.ToObject(there.FieldType, value) : Convert.ToInt32(value);
                    else if (type.IsGenericType)
                    {
                        var list = (IList)Activator.CreateInstance(output.FieldType);
                        var element = type.GenericTypeArguments[0];
                        if (value is IList items)
                        {
                            Require(items.Count <= 256);
                            foreach (var item in items)
                                list.Add(element == typeof(float) ? item : Copy(element, item, toNative));
                        }
                        value = list;
                    }
                    else if (Fields.ContainsKey(type)) value = Copy(type, value, toNative);
                    output.SetValue(result, value);
                }
                return result;
            }
        }
    }
}
