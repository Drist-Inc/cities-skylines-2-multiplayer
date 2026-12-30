using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CS2M.API.Commands;

namespace CS2M.Commands
{
    internal sealed class CommandSchema
    {
        private readonly SortedDictionary<string, string> _layouts = new(StringComparer.Ordinal);

        private static string Name(Type type)
        {
            if (type.IsEnum)
            {
                var values = Enum.GetNames(type).OrderBy(n => n, StringComparer.Ordinal)
                    .Select(n => n + "=" + Convert.ToString(type.GetField(n).GetRawConstantValue(), CultureInfo.InvariantCulture));
                return type.FullName + ":" + Enum.GetUnderlyingType(type).Name + "{" + string.Join(",", values) + "}";
            }
            if (type.IsArray) return Name(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (type.IsGenericType)
                return type.GetGenericTypeDefinition().FullName + "<" +
                    string.Join(",", type.GetGenericArguments().Select(Name)) + ">";
            return type.FullName;
        }

        internal void Record(Type type, Type[] subtypes)
        {
            // Preserve the actual assigned wire order within each type. Ignore
            // assembly versions so a rebuild with the same layout can connect.
            var layout = type.IsAbstract ? subtypes.Select(Name) :
                type.GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0)
                    .OrderBy(p => p.Name, StringComparer.InvariantCulture)
                    .Select(p => p.Name + "=" + Name(p.PropertyType));
            _layouts.Add(Name(type), string.Join("|", layout));
        }

        internal string Fingerprint(IReadOnlyDictionary<Type, CommandHandler> handlers)
        {
            var text = new StringBuilder();
            foreach (var entry in _layouts)
                text.Append(entry.Key).Append(':').Append(entry.Value).Append('\n');
            foreach (var pair in handlers.OrderBy(p => Name(p.Key), StringComparer.Ordinal))
            {
                var h = pair.Value;
                text.Append(Name(pair.Key)).Append(':').Append(h.Channel).Append(':').Append(h.TransactionCmd)
                    .Append(':').Append(h.RelayOnServer).Append(':').Append(h.AllowBeforeJoined).Append('\n');
            }
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }
    }
}
