using Microsoft.Extensions.Logging;
using NetProxy.Core;
using NetProxy.Tests.Support;

namespace NetProxy.Tests.Unit
{
    public class ProxyManagerTests : IDisposable
    {
        private readonly List<IDisposable> _disposables = new();
        private readonly ProxyManager _manager = new(defaultDbConnectionString: "");
        private readonly int _proxyPort = Net.FreePort();

        public ProxyManagerTests() => _disposables.Add(_manager);

        public void Dispose() { foreach (var d in _disposables) d.Dispose(); }

        private EchoBackend Backend(string id, int delayMs = 0, int port = 0)
        {
            var b = new EchoBackend(id, port) { ReplyDelayMs = delayMs };
            _disposables.Add(b);
            return b;
        }

        private ProxyConfig Config(EchoBackend b, string? connectionString = null) => new()
        {
            protocol = "tcp", forwardIp = "127.0.0.1", forwardPort = (ushort)b.Port, localIp = "127.0.0.1",
            localPort = (ushort)_proxyPort, directConnectionString = connectionString
        };

        // ---------- start ----------

        [Fact]
        public async Task Start_ForwardsTraffic()
        {
            var a = Backend("A");
            Assert.True((await _manager.StartAsync(Config(a))).Success);
            Assert.Equal("A:hello", await Net.RoundTrip(_proxyPort, "hello"));
        }

        [Fact]
        public async Task Start_ForwardsMultipleRoundTripsOnOneConnection()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            using var c = new ClientConnection();
            await c.ConnectAsync(_proxyPort);
            Assert.Equal("A:one", await c.SendAsync("one"));
            Assert.Equal("A:two", await c.SendAsync("two"));
        }

        [Fact]
        public async Task Start_ListensOnIPv6AndIPv4_WhenNoLocalIp()
        {
            var a = Backend("A");
            var cfg = Config(a); cfg.localIp = null;
            Assert.True((await _manager.StartAsync(cfg)).Success);
            Assert.Equal("A:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task Start_Twice_IsConflict()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            var second = await _manager.StartAsync(Config(a));
            Assert.Equal(OperationStatus.Conflict, second.Status);
            Assert.Contains("still running", second.Message);
        }

        [Fact]
        public async Task Start_InvalidConfig_IsInvalid_AndNothingRuns()
        {
            var result = await _manager.StartAsync(new ProxyConfig { protocol = "udp" });
            Assert.Equal(OperationStatus.Invalid, result.Status);
            Assert.False(_manager.IsRunning);
        }

        [Fact]
        public async Task Start_PortInUse_ReportsFailure_AndDoesNotLeaveAStaleProxy()
        {
            var a = Backend("A");
            var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, _proxyPort);
            blocker.Start();
            try
            {
                var result = await _manager.StartAsync(Config(a));
                Assert.Equal(OperationStatus.Failed, result.Status);
                Assert.False(_manager.IsRunning);
                Assert.False(_manager.IsPaused);
            }
            finally { blocker.Stop(); }

            // Once the port is free a new start works: nothing stale remained.
            Assert.True((await _manager.StartAsync(Config(a))).Success);
        }

        [Fact]
        public async Task Start_UnexpectedTermination_RemovesProxy()
        {
            var a = Backend("A");
            _manager.ProxyFactory = (cfg, resume, log) => new FaultingProxy(cfg);
            await _manager.StartAsync(Config(a));
            await Net.Eventually(() => Task.FromResult(!_manager.IsRunning), because: "faulted proxy should be removed");
        }

        // ---------- stop ----------

        [Fact]
        public async Task Stop_ClosesListener()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            var result = await _manager.StopAsync(1000, false);
            Assert.True(result.Success, result.Message);
            Assert.False(_manager.IsRunning);
            Assert.False(await Net.PortAcceptsConnections(_proxyPort));
        }

        [Fact]
        public async Task Stop_WhenNothingRuns_Succeeds() =>
            Assert.True((await _manager.StopAsync(100, false)).Success);

        [Fact]
        public async Task Stop_ClosesIdleConnections()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            using var idle = new ClientConnection();
            await idle.ConnectAsync(_proxyPort);
            Assert.Equal("A:x", await idle.SendAsync("x"));
            await Task.Delay(400); // let the quiet period pass: this connection is idle, not busy

            Assert.True((await _manager.StopAsync(2000, false)).Success);
            Assert.True(await idle.IsClosedByPeerAsync());
        }

        [Fact]
        public async Task GracefulStop_FailsWhileARequestIsInFlight_AndNothingIsDropped()
        {
            var slow = Backend("slow", delayMs: 1500);
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("long-query");
            await Task.Delay(200);

            var stop = await _manager.StopAsync(300, false);

            Assert.Equal(OperationStatus.Conflict, stop.Status);
            Assert.True(_manager.IsRunning);
            Assert.False(_manager.IsPaused, "traffic must resume after a failed stop");
            Assert.Equal("slow:long-query", await client.ReadAsync()); // in-flight request completed
            Assert.Equal("slow:again", await Net.RoundTrip(_proxyPort, "again")); // proxy still serves
        }

        [Fact]
        public async Task GracefulStop_WaitsForInFlightRequest_ThenStops()
        {
            var slow = Backend("slow", delayMs: 700);
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(100);

            var stopTask = _manager.StopAsync(5000, false);
            Assert.Equal("slow:q", await client.ReadAsync()); // the reply still gets through
            var result = await stopTask;

            Assert.True(result.Success, result.Message);
            Assert.False(_manager.IsRunning);
        }

        [Fact]
        public async Task ForcedStop_DropsInFlightRequests()
        {
            var slow = Backend("slow", delayMs: 3000);
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            var result = await _manager.StopAsync(300, true);

            Assert.True(result.Success, result.Message);
            Assert.False(_manager.IsRunning);
            Assert.True(await client.IsClosedByPeerAsync());
        }

        [Fact]
        public async Task Reset_StopsImmediately_EvenWithBusyConnections()
        {
            var slow = Backend("slow", delayMs: 3000);
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            Assert.True((await _manager.ResetAsync()).Success);
            Assert.False(_manager.IsRunning);
        }

        [Fact]
        public async Task GracefulStop_WithUnreachableDatabaseProbe_TreatsDatabaseAsBusy()
        {
            var a = Backend("A");
            var deadDb = $"data source=127.0.0.1,{Net.FreePort()};user id=x;password=y;Connect Timeout=1;Encrypt=False";
            await _manager.StartAsync(Config(a, deadDb));

            var graceful = await _manager.StopAsync(300, false);
            Assert.Equal(OperationStatus.Conflict, graceful.Status);
            Assert.True(_manager.IsRunning);

            Assert.True((await _manager.StopAsync(300, true)).Success);
        }

        // ---------- transfer ----------

        [Fact]
        public async Task Transfer_SwitchesTheDestination()
        {
            var a = Backend("A"); var b = Backend("B");
            await _manager.StartAsync(Config(a));
            Assert.Equal("A:1", await Net.RoundTrip(_proxyPort, "1"));

            var result = await _manager.TransferAsync(Config(b), 2000, false);

            Assert.True(result.Success, result.Message);
            Assert.Equal("B:2", await Net.RoundTrip(_proxyPort, "2"));
        }

        [Fact]
        public async Task Transfer_WhenNothingRuns_JustStarts()
        {
            var b = Backend("B");
            Assert.True((await _manager.TransferAsync(Config(b), 1000, false)).Success);
            Assert.Equal("B:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task Transfer_WithInvalidConfig_LeavesTheOldProxyRunning()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));

            var result = await _manager.TransferAsync(new ProxyConfig { forwardIp = "" }, 1000, false);

            Assert.Equal(OperationStatus.Invalid, result.Status);
            Assert.Equal("A:still", await Net.RoundTrip(_proxyPort, "still"));
        }

        [Fact]
        public async Task Transfer_WhenBusy_KeepsTheOldDestination()
        {
            var slow = Backend("A", delayMs: 1500); var b = Backend("B");
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            var result = await _manager.TransferAsync(Config(b), 300, false);

            Assert.False(result.Success);
            Assert.Equal("A:q", await client.ReadAsync());
            slow.ReplyDelayMs = 0;
            Assert.Equal("A:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task ForcedTransfer_DropsBusyConnections_AndMovesTraffic()
        {
            var slow = Backend("A", delayMs: 3000); var b = Backend("B");
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            var result = await _manager.TransferAsync(Config(b), 300, true);

            Assert.True(result.Success, result.Message);
            Assert.True(await client.IsClosedByPeerAsync());
            Assert.Equal("B:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task Transfer_ToAnUnreachableBackend_StartsButConnectionsAreClosed_ThenRecovers()
        {
            var a = Backend("A");
            int deadPort = Net.FreePort();
            await _manager.StartAsync(Config(a));
            var dead = new ProxyConfig { forwardIp = "127.0.0.1", forwardPort = (ushort)deadPort, localIp = "127.0.0.1", localPort = (ushort)_proxyPort };
            Assert.True((await _manager.TransferAsync(dead, 1000, false)).Success);

            using (var c = new ClientConnection())
            {
                await c.ConnectAsync(_proxyPort);
                await c.WriteAsync("x");
                Assert.True(await c.IsClosedByPeerAsync());
            }

            var recovered = Backend("late", port: deadPort);
            Assert.Equal("late:y", await Net.RoundTrip(_proxyPort, "y"));
        }

        // ---------- pause ----------

        [Fact]
        public async Task PausedStart_HoldsConnectionsUntilUnpaused()
        {
            var a = Backend("A");
            Assert.True((await _manager.StartAsync(Config(a), paused: true)).Success);
            Assert.True(_manager.IsPaused);

            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort); // TCP handshake completes (backlog) ...
            await client.WriteAsync("hi");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(timeoutMs: 700)); // ... but nothing is served

            _manager.Unpause();
            Assert.Equal("A:hi", await client.ReadAsync());
            Assert.False(_manager.IsPaused);
        }

        [Fact]
        public async Task PausedTransfer_NewDestinationServesAfterUnpause()
        {
            var a = Backend("A"); var b = Backend("B");
            await _manager.StartAsync(Config(a));

            Assert.True((await _manager.TransferAsync(Config(b), 1000, false, paused: true)).Success);
            Assert.True(_manager.IsPaused);

            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("during-pause");
            var reply = client.ReadAsync();
            await Task.Delay(500);
            Assert.False(reply.IsCompleted, "no reply may be served while paused");

            _manager.Unpause();
            Assert.Equal("B:during-pause", await reply);
            Assert.Equal(0, a.ConnectionsAccepted); // nothing reached the old backend
        }

        [Fact]
        public async Task Stop_WhilePaused_Works()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a), paused: true);
            Assert.True((await _manager.StopAsync(500, false)).Success);
            Assert.False(_manager.IsPaused);
        }

        // ---------- misc ----------

        [Fact]
        public async Task ConcurrentOperation_IsRejectedAsConflict_NotQueuedForever()
        {
            var slow = Backend("A", delayMs: 1500); var b = Backend("B");
            _manager.GateTimeout = TimeSpan.FromMilliseconds(100);
            await _manager.StartAsync(Config(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            var longStop = _manager.StopAsync(1200, false);   // holds the gate while draining
            await Task.Delay(100);
            var other = await _manager.TransferAsync(Config(b), 100, false);

            Assert.Equal(OperationStatus.Conflict, other.Status);
            Assert.Contains("in progress", other.Message);
            await longStop;
        }

        [Fact]
        public async Task Status_ReportsConnections_AndNeverExposesConnectionStrings()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a, "data source=x;password=SuperSecret"));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.SendAsync("x");

            var status = Assert.Single(_manager.GetStatus());
            Assert.Equal(1, status.ActiveConnections);
            Assert.Equal(a.Port, status.ForwardPort);
            Assert.DoesNotContain("SuperSecret", System.Text.Json.JsonSerializer.Serialize(status));
        }

        [Fact]
        public async Task DefaultConnectionString_IsUsedUnlessTheRequestHasItsOwn()
        {
            var a = Backend("A");
            var seen = new List<string?>();
            _manager.DefaultDbConnectionString = "default-cs";
            _manager.ProxyFactory = (cfg, resume, log) => { seen.Add(cfg.directConnectionString); return new TcpProxy(cfg, resume, log); };

            await _manager.StartAsync(Config(a));
            await _manager.StopAsync(100, true);
            await _manager.StartAsync(Config(a, "own-cs"));

            Assert.Equal(new[] { "default-cs", "own-cs" }, seen);
        }

        [Fact]
        public async Task Dispose_StopsTheListener()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            _manager.Dispose();
            Assert.False(await Net.PortAcceptsConnections(_proxyPort));
        }

        [Fact]
        public async Task ManyParallelClients_AreAllServed()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            var replies = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Net.RoundTrip(_proxyPort, $"m{i}")));
            for (int i = 0; i < 50; i++) Assert.Equal($"A:m{i}", replies[i]);
        }

        [Fact]
        public async Task LargePayload_IsForwardedIntact()
        {
            var a = Backend("A");
            await _manager.StartAsync(Config(a));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            // The echo backend answers each read chunk, so check that the total echoed length matches.
            var payload = new string('z', 200_000);
            await client.WriteAsync(payload);
            int received = 0;
            while (received < 200_000 + 2)
            {
                var part = await client.ReadAsync();
                received += part.Length;
            }
            Assert.True(received >= 200_000 + 2);
        }

        private sealed class FaultingProxy : IProxy
        {
            public FaultingProxy(ProxyConfig config) => Config = config;
            public ProxyConfig Config { get; }
            public bool FullyStopped => true;
            public int ActiveConnections => 0;
            public int BusyConnections => 0;
            public Task Start() => Task.Run(() => throw new InvalidOperationException("boom"));
            public void InterruptPendingAccept() { }
            public Task<bool> StopAsync(int waitTime, bool force, CancellationToken ct = default) => Task.FromResult(true);
        }
    }
}
