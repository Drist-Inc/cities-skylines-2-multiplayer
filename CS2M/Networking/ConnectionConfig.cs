using System.Net;
using System.Net.Sockets;

namespace CS2M.Networking
{
    public class ConnectionConfig
    {
        public readonly string HostAddress;

        public readonly int Port;

        public readonly string Password;

        public bool HasValidPort => Port > 0 && Port <= IPEndPoint.MaxPort;

        public ConnectionConfig(string hostAddress, int port, string password)
        {
            HostAddress = hostAddress;
            Port = port;
            Password = password;
        }

        public ConnectionConfig(int port, string password)
        {
            Port = port;
            Password = password;
        }

        public ConnectionConfig(int port)
        {
            Port = port;
        }

        public ConnectionConfig()
        {
            Port = 4230;
        }

        public bool TryGetEndPoint(out IPEndPoint endpoint)
        {
            endpoint = null;
            string host = HostAddress?.Trim();
            if (!HasValidPort || string.IsNullOrEmpty(host) || !IPAddress.TryParse(host, out var address))
                return false;

            // TryParse also accepts single numbers, shortened and octal IPv4 addresses.
            if (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != host)
                return false;

            endpoint = new IPEndPoint(address, Port);
            return true;
        }
    }
}
