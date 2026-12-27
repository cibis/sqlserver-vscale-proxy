using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NetProxy.Core;
using NetProxy.Tests.Support;

namespace NetProxy.Tests.Unit
{
    public class ApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpClient _client;
        private readonly List<IDisposable> _disposables = new();
        private readonly int _proxyPort = Net.FreePort();

        public ApiTests(WebApplicationFactory<Program> factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            await _client.PostAsync("/netproxy/reset", null);
            foreach (var d in _disposables) d.Dispose();
        }

        private EchoBackend Backend(string id, int delayMs = 0)
        {
            var b = new EchoBackend(id) { ReplyDelayMs = delayMs };
            _disposables.Add(b);
            return b;
        }

        private object Body(EchoBackend b, string? legacyKey = null) => new
        {
            protocol = "tcp", forwardIp = "127.0.0.1", forwardPort = b.Port, localIp = "127.0.0.1", localPort = _proxyPort
        };

        private Task<HttpResponseMessage> Post(string url, object? body = null) =>
            _client.PostAsync(url, body == null ? null : JsonContent.Create(body));

        // ---------- basics ----------

        [Fact]
        public async Task Health_IsOk()
        {
            var r = await _client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        [Fact]
        public async Task Status_WhenIdle_ReportsNothingRunning()
        {
            var json = await _client.GetFromJsonAsync<JsonElement>("/netproxy/status");
            Assert.False(json.GetProperty("running").GetBoolean());
            Assert.False(json.GetProperty("paused").GetBoolean());
            Assert.Equal(0, json.GetProperty("proxies").GetArrayLength());
        }

        // ---------- start / stop ----------

        [Fact]
        public async Task StartStop_RoundTrip()
        {
            var a = Backend("A");
            var start = await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            Assert.Equal("A:hi", await Net.RoundTrip(_proxyPort, "hi"));

            var status = await _client.GetFromJsonAsync<JsonElement>("/netproxy/status");
            Assert.True(status.GetProperty("running").GetBoolean());

            var stop = await Post("/netproxy/stop");
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
            Assert.False(await Net.PortAcceptsConnections(_proxyPort));
        }

        [Fact]
        public async Task StartTwice_Returns409()
        {
            var a = Backend("A");
            await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.Conflict, (await Post("/netproxy/start", Body(a))).StatusCode);
        }

        [Fact]
        public async Task Start_AcceptsTheLegacyDbConnectionStringKey()
        {
            var a = Backend("A");
            var body = $"{{\"forwardIp\":\"127.0.0.1\",\"forwardPort\":{a.Port},\"localIp\":\"127.0.0.1\",\"localPort\":{_proxyPort},\"dbConnectionString\":\"data source=x\"}}";
            var r = await _client.PostAsync("/netproxy/start", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        [Fact]
        public async Task StopWhenNothingRuns_IsOk() =>
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/stop")).StatusCode);

        // ---------- verbs ----------

        [Theory]
        [InlineData("/netproxy/stop")]
        [InlineData("/netproxy/unpause")]
        [InlineData("/netproxy/reset")]
        [InlineData("/netproxy/start")]
        [InlineData("/netproxy/transfer")]
        public async Task StateChangingEndpoints_RejectGet(string url) =>
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.GetAsync(url)).StatusCode);

        // ---------- validation ----------

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"forwardIp\":\"\",\"forwardPort\":1,\"localPort\":2}")]
        [InlineData("{\"forwardIp\":\"127.0.0.1\",\"forwardPort\":0,\"localPort\":2}")]
        [InlineData("{\"forwardIp\":\"127.0.0.1\",\"forwardPort\":1,\"localPort\":70000}")]
        [InlineData("{\"forwardIp\":\"127.0.0.1\",\"forwardPort\":1,\"localPort\":2,\"protocol\":\"udp\"}")]
        [InlineData("{\"forwardIp\":\"127.0.0.1\",\"forwardPort\":1,\"localPort\":2,\"localIp\":\"nope\"}")]
        [InlineData("not json")]
        [InlineData("")]
        public async Task Start_WithBadBodies_Returns400(string body)
        {
            var r = await _client.PostAsync("/netproxy/start", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            var text = await r.Content.ReadAsStringAsync();
            Assert.DoesNotContain("   at ", text);
        }

        [Theory]
        [InlineData("waitTime=-1")]
        [InlineData("waitTime=99999999")]
        [InlineData("waitTime=abc")]
        public async Task Stop_WithBadWaitTime_Returns400(string query) =>
            Assert.Equal(HttpStatusCode.BadRequest, (await Post("/netproxy/stop?" + query)).StatusCode);

        // ---------- stop semantics ----------

        [Fact]
        public async Task GracefulStopWhileBusy_Returns409_ForcedReturns200()
        {
            var slow = Backend("slow", delayMs: 2500);
            await Post("/netproxy/start", Body(slow));
            using var client = new ClientConnection();
            await client.ConnectAsync(_proxyPort);
            await client.WriteAsync("q");
            await Task.Delay(200);

            Assert.Equal(HttpStatusCode.Conflict, (await Post("/netproxy/stop?waitTime=300")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/stop?waitTime=300&forceStopAfterWaitTime=true")).StatusCode);
            Assert.True(await client.IsClosedByPeerAsync());
        }

        // ---------- transfer / pause ----------

        [Fact]
        public async Task Transfer_MovesTrafficToTheNewBackend()
        {
            var a = Backend("A"); var b = Backend("B");
            await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/transfer?waitTime=1000", Body(b))).StatusCode);
            Assert.Equal("B:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task Transfer_WithBadBody_Returns400_AndKeepsServing()
        {
            var a = Backend("A");
            await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.BadRequest, (await Post("/netproxy/transfer", new { forwardIp = "" })).StatusCode);
            Assert.Equal("A:x", await Net.RoundTrip(_proxyPort, "x"));
        }

        [Fact]
        public async Task PausedTransfer_ThenUnpause()
        {
            var a = Backend("A"); var b = Backend("B");
            await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/pausedtransfer?waitTime=1000", Body(b))).StatusCode);

            var status = await _client.GetFromJsonAsync<JsonElement>("/netproxy/status");
            Assert.True(status.GetProperty("paused").GetBoolean());

            using var c = new ClientConnection();
            await c.ConnectAsync(_proxyPort);
            await c.WriteAsync("p");
            var pending = c.ReadAsync();
            await Task.Delay(400);
            Assert.False(pending.IsCompleted);

            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/unpause")).StatusCode);
            Assert.Equal("B:p", await pending);
        }

        [Fact]
        public async Task PausedStart_ThenUnpause()
        {
            var a = Backend("A");
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/pausedstart", Body(a))).StatusCode);
            using var c = new ClientConnection();
            await c.ConnectAsync(_proxyPort);
            await c.WriteAsync("p");
            var pending = c.ReadAsync();
            await Task.Delay(300);
            Assert.False(pending.IsCompleted);
            await Post("/netproxy/unpause");
            Assert.Equal("A:p", await pending);
        }

        [Fact]
        public async Task Reset_StopsEverything()
        {
            var a = Backend("A");
            await Post("/netproxy/start", Body(a));
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/reset")).StatusCode);
            Assert.False(await Net.PortAcceptsConnections(_proxyPort));
        }

        [Fact]
        public async Task StartOnABusyPort_Returns500WithoutDetails_AndAllowsALaterStart()
        {
            var a = Backend("A");
            var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, _proxyPort);
            blocker.Start();
            try
            {
                var r = await Post("/netproxy/start", Body(a));
                Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
                Assert.DoesNotContain("   at ", await r.Content.ReadAsStringAsync());
            }
            finally { blocker.Stop(); }
            Assert.Equal(HttpStatusCode.OK, (await Post("/netproxy/start", Body(a))).StatusCode);
        }

        // ---------- error handling ----------

        [Fact]
        public async Task UnhandledException_Returns500ProblemDetails_WithoutStackTrace()
        {
            await using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Development"); // the developer exception page must still not leak
                b.ConfigureServices(s =>
                {
                    s.RemoveAll<ProxyManager>();
                    s.AddSingleton<ProxyManager>(new ThrowingManager());
                });
            });
            var r = await factory.CreateClient().GetAsync("/netproxy/status");

            Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
            var text = await r.Content.ReadAsStringAsync();
            Assert.Contains("An unexpected error occurred.", text);
            Assert.DoesNotContain("secret-internal-detail", text);
            Assert.DoesNotContain("   at ", text);
            Assert.DoesNotContain("Host:", text);
        }

        [Fact]
        public async Task ConnectionStringFromConfiguration_BecomesTheDefault()
        {
            await using var factory = _factory.WithWebHostBuilder(b =>
                b.UseSetting(ProxyManager.ConnectionStringSetting, "data source=from-config"));
            var manager = factory.Services.GetRequiredService<ProxyManager>();
            Assert.Equal("data source=from-config", manager.DefaultDbConnectionString);
        }

        private sealed class ThrowingManager : ProxyManager
        {
            public override IReadOnlyList<ProxyStatus> GetStatus() => throw new InvalidOperationException("secret-internal-detail");
        }
    }
}
