using NetProxy.Core;
using NetProxy.Tests.Support;

namespace NetProxy.Tests.Unit
{
    public class TcpProxyTests
    {
        private static ProxyConfig Config(int backendPort, int localPort) => new()
        {
            forwardIp = "127.0.0.1", forwardPort = (ushort)backendPort, localIp = "127.0.0.1", localPort = (ushort)localPort
        };

        [Fact]
        public void Start_WithInvalidConfig_ThrowsSynchronously()
        {
            var proxy = new TcpProxy(new ProxyConfig(), new ManualResetEventSlim(true));
            Assert.IsType<ArgumentException>(Record.Exception(() => { _ = proxy.Start(); }));
        }

        [Fact]
        public async Task IdleConnections_AreClosedAfterTheTimeout()
        {
            using var backend = new EchoBackend("A");
            var port = Net.FreePort();
            var proxy = new TcpProxy(Config(backend.Port, port), new ManualResetEventSlim(true))
            {
                ConnectionTimeout = 300, SweepInterval = 100
            };
            var loop = proxy.Start();
            try
            {
                using var idle = new ClientConnection();
                await idle.ConnectAsync(port);
                Assert.Equal("A:x", await idle.SendAsync("x"));
                Assert.True(await idle.IsClosedByPeerAsync(timeoutMs: 3000), "idle connection should be closed by the sweeper");
            }
            finally
            {
                await proxy.StopAsync(0, true);
                await loop;
            }
        }

        [Fact]
        public async Task ActiveConnections_DropsWhenClientDisconnects()
        {
            using var backend = new EchoBackend("A");
            var port = Net.FreePort();
            var proxy = new TcpProxy(Config(backend.Port, port), new ManualResetEventSlim(true));
            var loop = proxy.Start();
            try
            {
                var c = new ClientConnection();
                await c.ConnectAsync(port);
                await c.SendAsync("x");
                Assert.Equal(1, proxy.ActiveConnections);
                c.Dispose();
                await Net.Eventually(() => Task.FromResult(proxy.ActiveConnections == 0));
            }
            finally { await proxy.StopAsync(0, true); await loop; }
        }

        [Fact]
        public async Task BusyConnections_IsNonZeroOnlyWhileARequestIsInFlight()
        {
            using var backend = new EchoBackend("A", 0) { ReplyDelayMs = 800 };
            var port = Net.FreePort();
            var proxy = new TcpProxy(Config(backend.Port, port), new ManualResetEventSlim(true)) { QuietPeriod = 100 };
            var loop = proxy.Start();
            try
            {
                using var c = new ClientConnection();
                await c.ConnectAsync(port);
                Assert.Equal(0, proxy.BusyConnections);
                await c.WriteAsync("q");
                await Task.Delay(300);
                Assert.Equal(1, proxy.BusyConnections);
                await c.ReadAsync();
                await Net.Eventually(() => Task.FromResult(proxy.BusyConnections == 0), because: "idle again after the reply");
            }
            finally { await proxy.StopAsync(0, true); await loop; }
        }

        [Fact]
        public async Task StopAsync_CompletesTheStartTask_AndMarksFullyStopped()
        {
            using var backend = new EchoBackend("A");
            var proxy = new TcpProxy(Config(backend.Port, Net.FreePort()), new ManualResetEventSlim(true));
            var loop = proxy.Start();
            Assert.True(await proxy.StopAsync(100, false));
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(proxy.FullyStopped);
        }

        [Fact]
        public async Task HostName_IsResolved_ForTheBackend()
        {
            using var backend = new EchoBackend("A");
            var port = Net.FreePort();
            var cfg = Config(backend.Port, port); cfg.forwardIp = "localhost";
            var proxy = new TcpProxy(cfg, new ManualResetEventSlim(true));
            var loop = proxy.Start();
            try { Assert.Equal("A:x", await Net.RoundTrip(port, "x")); }
            finally { await proxy.StopAsync(0, true); await loop; }
        }
    }
}
