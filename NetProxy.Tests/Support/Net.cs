using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetProxy.Tests.Support
{
    public static class Net
    {
        public static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        /// <summary>Connects, sends <paramref name="message"/>, returns the reply.</summary>
        public static async Task<string> RoundTrip(int port, string message = "ping", int timeoutMs = 5000)
        {
            using var c = new ClientConnection();
            await c.ConnectAsync(port, timeoutMs);
            return await c.SendAsync(message, timeoutMs);
        }

        public static async Task<bool> PortAcceptsConnections(int port)
        {
            try
            {
                using var c = new TcpClient();
                using var cts = new CancellationTokenSource(1000);
                await c.ConnectAsync(IPAddress.Loopback, port, cts.Token);
                return true;
            }
            catch { return false; }
        }

        public static async Task Eventually(Func<Task<bool>> condition, int timeoutMs = 5000, string? because = null)
        {
            var end = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < end)
            {
                if (await condition()) return;
                await Task.Delay(50);
            }
            Assert.Fail("Condition not met in time. " + because);
        }
    }

    public sealed class ClientConnection : IDisposable
    {
        private readonly TcpClient _client = new() { NoDelay = true };
        private NetworkStream? _stream;

        public async Task ConnectAsync(int port, int timeoutMs = 5000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await _client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            _stream = _client.GetStream();
        }

        public Task WriteAsync(string message) => _stream!.WriteAsync(Encoding.UTF8.GetBytes(message)).AsTask();

        public async Task<string> ReadAsync(int timeoutMs = 5000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var buffer = new byte[4096];
            var n = await _stream!.ReadAsync(buffer, cts.Token);
            if (n == 0) throw new IOException("connection closed by the peer");
            return Encoding.UTF8.GetString(buffer, 0, n);
        }

        public async Task<string> SendAsync(string message, int timeoutMs = 5000)
        {
            await WriteAsync(message);
            return await ReadAsync(timeoutMs);
        }

        /// <summary>True when the peer closed the connection (a read returns 0 / throws).</summary>
        public async Task<bool> IsClosedByPeerAsync(int timeoutMs = 3000)
        {
            try { await ReadAsync(timeoutMs); return false; }
            catch (IOException) { return true; }
            catch (SocketException) { return true; }
            catch (OperationCanceledException) { return false; }
        }

        public void Dispose() => _client.Dispose();
    }
}
