using System.Net;
using System.Text.Json.Serialization;

namespace NetProxy.Core
{
    /// <summary>Describes one TCP forwarding rule.</summary>
    public class ProxyConfig
    {
        public const int MaxConnectionStringLength = 4096;

        /// <summary>"tcp" (default) or "any". Only TCP is implemented.</summary>
        public string? protocol { get; set; }
        public ushort? localPort { get; set; }
        /// <summary>Local address to listen on. Empty = all interfaces (IPv4 + IPv6).</summary>
        public string? localIp { get; set; }
        /// <summary>Host name or IP of the destination SQL Server.</summary>
        public string? forwardIp { get; set; }
        public ushort? forwardPort { get; set; }
        /// <summary>
        /// Optional connection string used to ask the destination server whether it is idle before a graceful stop.
        /// When omitted the NETPROXY_DB_CONNECTION_STRING setting is used, so credentials need not travel in requests.
        /// </summary>
        public string? directConnectionString { get; set; }

        /// <summary>Legacy name for <see cref="directConnectionString"/> (older Postman collections / config files).</summary>
        [JsonPropertyName("dbConnectionString")]
        public string? LegacyDbConnectionString
        {
            set { directConnectionString ??= value; }
        }

        /// <summary>Returns a list of human readable problems; empty when the config is valid.</summary>
        public IReadOnlyList<string> Validate()
        {
            var errors = new List<string>();

            if (!string.IsNullOrWhiteSpace(protocol) &&
                !protocol.Equals("tcp", StringComparison.OrdinalIgnoreCase) &&
                !protocol.Equals("any", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"protocol '{protocol}' is not supported (only 'tcp').");
            }

            if (string.IsNullOrWhiteSpace(forwardIp))
                errors.Add("forwardIp is required.");
            else if (forwardIp.Length > 255 || Uri.CheckHostName(forwardIp.Trim()) == UriHostNameType.Unknown)
                errors.Add("forwardIp is not a valid host name or IP address.");

            if (!forwardPort.HasValue || forwardPort.Value == 0)
                errors.Add("forwardPort is required and must be 1-65535.");

            if (!localPort.HasValue || localPort.Value == 0)
                errors.Add("localPort is required and must be 1-65535.");

            if (!string.IsNullOrWhiteSpace(localIp) && !IPAddress.TryParse(localIp, out _))
                errors.Add("localIp is not a valid IP address.");

            if (directConnectionString is { Length: > MaxConnectionStringLength })
                errors.Add($"directConnectionString is longer than {MaxConnectionStringLength} characters.");

            return errors;
        }

        public ProxyConfig Clone() => (ProxyConfig)MemberwiseClone();
    }
}
