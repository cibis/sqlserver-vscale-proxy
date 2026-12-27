using System.Text.Json;
using NetProxy.Core;

namespace NetProxy.Tests.Unit
{
    public class ProxyConfigTests
    {
        private static ProxyConfig Valid() => new() { protocol = "tcp", forwardIp = "127.0.0.1", forwardPort = 1433, localPort = 4433 };

        [Fact]
        public void ValidConfig_HasNoErrors() => Assert.Empty(Valid().Validate());

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("tcp")]
        [InlineData("TCP")]
        [InlineData("any")]
        public void SupportedProtocols_AreAccepted(string? protocol)
        {
            var c = Valid(); c.protocol = protocol;
            Assert.Empty(c.Validate());
        }

        [Theory]
        [InlineData("udp")]
        [InlineData("http")]
        public void UnsupportedProtocol_IsRejected(string protocol)
        {
            var c = Valid(); c.protocol = protocol;
            Assert.Contains(c.Validate(), e => e.Contains("protocol"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not a host!")]
        [InlineData("bad_host_with_$")]
        public void InvalidForwardHost_IsRejected(string? host)
        {
            var c = Valid(); c.forwardIp = host;
            Assert.Contains(c.Validate(), e => e.Contains("forwardIp"));
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("::1")]
        [InlineData("mssql-service")]
        [InlineData("db.example.com")]
        public void ValidForwardHosts_AreAccepted(string host)
        {
            var c = Valid(); c.forwardIp = host;
            Assert.Empty(c.Validate());
        }

        [Fact]
        public void MissingOrZeroPorts_AreRejected()
        {
            var c = Valid(); c.forwardPort = null; c.localPort = 0;
            var errors = c.Validate();
            Assert.Contains(errors, e => e.Contains("forwardPort"));
            Assert.Contains(errors, e => e.Contains("localPort"));
        }

        [Fact]
        public void InvalidLocalIp_IsRejected()
        {
            var c = Valid(); c.localIp = "999.1.1.1";
            Assert.Contains(c.Validate(), e => e.Contains("localIp"));
        }

        [Fact]
        public void OversizedConnectionString_IsRejected()
        {
            var c = Valid(); c.directConnectionString = new string('x', ProxyConfig.MaxConnectionStringLength + 1);
            Assert.Contains(c.Validate(), e => e.Contains("directConnectionString"));
        }

        [Fact]
        public void Json_UsesCamelCase_AndLegacyDbConnectionStringKey()
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var current = JsonSerializer.Deserialize<ProxyConfig>("{\"directConnectionString\":\"a\",\"forwardPort\":1}", options)!;
            var legacy = JsonSerializer.Deserialize<ProxyConfig>("{\"dbConnectionString\":\"b\"}", options)!;
            Assert.Equal("a", current.directConnectionString);
            Assert.Equal("b", legacy.directConnectionString);
        }

        [Fact]
        public void Json_PortOutOfRange_FailsToDeserialize() =>
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ProxyConfig>("{\"localPort\":70000}"));

        [Fact]
        public void Clone_IsIndependent()
        {
            var a = Valid(); var b = a.Clone();
            b.forwardPort = 1;
            Assert.Equal((ushort)1433, a.forwardPort);
        }
    }
}
