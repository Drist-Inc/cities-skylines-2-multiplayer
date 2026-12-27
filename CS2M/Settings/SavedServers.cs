using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CS2M.Networking;

namespace CS2M.Settings
{
    internal sealed class SavedServer
    {
        internal readonly ConnectionConfig Connection;
        internal readonly string Username;
        internal readonly string Endpoint;
        internal string Label => Endpoint + "\t" + Username;

        internal SavedServer(ConnectionConfig connection, string username)
        {
            username = username?.Trim();
            if (connection?.HostAddress == null || connection.HostAddress.Length > 85 ||
                connection.Password == null || connection.Password.Length > 85 ||
                string.IsNullOrEmpty(username) || username.Length > 85 || Array.Exists(username.ToCharArray(), char.IsControl) ||
                !connection.TryGetEndPoint(out IPEndPoint endpoint))
                throw new ArgumentException();
            Connection = new ConnectionConfig(endpoint.Address.ToString(), endpoint.Port, connection.Password);
            Username = username;
            Endpoint = endpoint.ToString();
        }
    }

    // Protect the complete record so the destination cannot be edited independently
    // of its password. Only public labels are retained by the menu.
    internal sealed class SavedServers
    {
        internal const int Limit = 32;
        private const int MaxBytes = 64 * 1024;
        private const string FileName = "servers.dat";
        private readonly string _profile;
        internal SavedServers(string profile) => _profile = profile;

        private string Location(bool create)
        {
            if (string.IsNullOrWhiteSpace(_profile)) throw new IOException();
            string path = _profile;
            foreach (string part in new[] { "ModsData", "CS2M", FileName })
            {
                path = Path.Combine(path, part);
                if (create && part != FileName) Directory.CreateDirectory(path);
                if ((Directory.Exists(path) || File.Exists(path)) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException();
            }
            return path;
        }

        private List<SavedServer> Read()
        {
            var servers = new List<SavedServer>();
            string path = Location(false);
            if (!File.Exists(path)) return servers;
            using var stream = File.OpenRead(path);
            if (stream.Length <= 0 || stream.Length > MaxBytes) throw new InvalidDataException();
            using var reader = new BinaryReader(stream);
            byte[] data = Transform(reader.ReadBytes((int)stream.Length), false);
            try
            {
                using var input = new BinaryReader(new MemoryStream(data), new UTF8Encoding(false, true));
                if (input.ReadString() != "CS2M-servers-v1") throw new InvalidDataException();
                int count = input.ReadByte();
                if (count > Limit) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    var config = new ConnectionConfig(input.ReadString(), input.ReadInt32(), input.ReadString());
                    var entry = new SavedServer(config, input.ReadString());
                    if (servers.Exists(s => s.Endpoint == entry.Endpoint)) throw new InvalidDataException();
                    servers.Add(entry);
                }
                if (input.BaseStream.Position != data.Length) throw new InvalidDataException();
                return servers;
            }
            finally { Array.Clear(data, 0, data.Length); }
        }

        internal List<string> Labels() => Read().ConvertAll(s => s.Label);
        internal SavedServer Find(string label) => Read().Find(s => s.Label == label);

        internal List<string> Save(SavedServer entry)
        {
            var servers = Read();
            servers.RemoveAll(s => s.Endpoint == entry.Endpoint);
            if (servers.Count >= Limit) throw new InvalidOperationException();
            servers.Insert(0, entry);
            return Write(servers);
        }

        internal List<string> Forget(string label)
        {
            var servers = Read();
            if (servers.RemoveAll(s => s.Label == label) == 0) return servers.ConvertAll(s => s.Label);
            return Write(servers);
        }

        private List<string> Write(List<SavedServer> servers)
        {
            byte[] encrypted;
            using var bytes = new MemoryStream(MaxBytes);
            try
            {
                using var writer = new BinaryWriter(bytes, new UTF8Encoding(false, true), true);
                writer.Write("CS2M-servers-v1");
                writer.Write((byte)servers.Count);
                foreach (var server in servers)
                {
                    writer.Write(server.Connection.HostAddress);
                    writer.Write(server.Connection.Port);
                    writer.Write(server.Connection.Password);
                    writer.Write(server.Username);
                }
                writer.Flush();
                encrypted = Transform(bytes.GetBuffer(), true, (int)bytes.Length);
            }
            finally { Array.Clear(bytes.GetBuffer(), 0, (int)bytes.Length); }

            string path = Location(true);
            string temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(encrypted, 0, encrypted.Length);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return servers.ConvertAll(s => s.Label);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob
        {
            internal int Size;
            internal IntPtr Data;
        }

        [DllImport("crypt32.dll", ExactSpelling = true)]
        private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

        [DllImport("crypt32.dll", ExactSpelling = true)]
        private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private static byte[] Transform(byte[] data, bool protect, int size = 0)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) throw new CryptographicException();
            const uint uiForbidden = 1; // Current Windows user only, no machine scope.
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            Blob output = default;
            try
            {
                var input = new Blob { Size = size == 0 ? data.Length : size, Data = pin.AddrOfPinnedObject() };
                var nil = IntPtr.Zero;
                bool ok = protect
                    ? CryptProtectData(ref input, nil, nil, nil, nil, uiForbidden, out output)
                    : CryptUnprotectData(ref input, nil, nil, nil, nil, uiForbidden, out output);
                if (!ok || output.Size <= 0 || output.Size > MaxBytes || output.Data == nil)
                    throw new CryptographicException();
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                pin.Free();
                if (output.Data != IntPtr.Zero)
                {
                    if (!protect && output.Size > 0 && output.Size <= MaxBytes)
                        Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                    LocalFree(output.Data);
                }
            }
        }
    }
}
