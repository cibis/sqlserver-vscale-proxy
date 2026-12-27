using Microsoft.Extensions.Configuration;

namespace NetProxy.Tests.Support
{
    /// <summary>Settings for the integration suites that need a real SQL Server / a Kubernetes cluster.</summary>
    public static class TestSettings
    {
        /// <summary>
        /// testconfig.json (plus environment overrides). "${NAME}" placeholders in values are replaced by the
        /// environment variable NAME, so that no credential is ever stored in the repository.
        /// </summary>
        public static readonly IConfigurationRoot Configuration = Build();

        private static IConfigurationRoot Build()
        {
            var raw = new ConfigurationBuilder().AddJsonFile("testconfig.json").AddEnvironmentVariables().Build();
            var expanded = raw.AsEnumerable()
                .Where(kv => kv.Value != null && kv.Value.Contains("${"))
                .ToDictionary(kv => kv.Key, kv => System.Text.RegularExpressions.Regex.Replace(kv.Value!, @"\$\{(\w+)\}",
                    m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? ""));
            return new ConfigurationBuilder().AddConfiguration(raw).AddInMemoryCollection(expanded!).Build();
        }

        public static string DirectConnectionString => Configuration["DirectConnectionString"]!;
        public static string ProxyConnectionString => Configuration["ProxyConnectionString"]!;

        public static int DirectSqlPort => PortOf(DirectConnectionString);
        public static int ProxyPort => PortOf(ProxyConnectionString);

        /// <summary>The port in "data source=host,port;..."</summary>
        private static int PortOf(string connectionString)
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
            var parts = builder.DataSource.Split(',');
            return parts.Length > 1 ? int.Parse(parts[1]) : 1433;
        }
    }

    /// <summary>Runs only when NETPROXY_SQL_TESTS=1 (needs the SQL Server described in testconfig.json / env vars).</summary>
    public sealed class SqlFactAttribute : FactAttribute
    {
        public SqlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("NETPROXY_SQL_TESTS") != "1")
                Skip = "Set NETPROXY_SQL_TESTS=1 and point DirectConnectionString/ProxyConnectionString at a test SQL Server.";
        }
    }

    /// <summary>Runs only when NETPROXY_K8S_TESTS=1 (needs the minikube deployment from NetProxy.API/Kubernetes).</summary>
    public sealed class K8sFactAttribute : FactAttribute
    {
        public K8sFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("NETPROXY_K8S_TESTS") != "1")
                Skip = "Set NETPROXY_K8S_TESTS=1 with ClusterAPIport / ClusterSQLServerPort pointing at the minikube services.";
        }
    }
}
