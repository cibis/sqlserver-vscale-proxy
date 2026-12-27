using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetProxy.Tests.Support
{
    /// <summary>A fake "database": answers every chunk it receives with "&lt;id&gt;:&lt;text&gt;" after an optional delay.</summary>
    public sealed class EchoBackend : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = new();

        public string Id { get; }
        public int Port { get; }
        public int ReplyDelayMs { get; set; }
        public int ConnectionsAccepted;

        public EchoBackend(string id, int port = 0)
        {
            Id = id;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    Interlocked.Increment(ref ConnectionsAccepted);
                    lock (_clients) _clients.Add(client);
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch { }
        }

        private async Task Serve(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                while (!_cts.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buffer, _cts.Token);
                    if (n == 0) break;
                    var text = Encoding.UTF8.GetString(buffer, 0, n);
                    if (ReplyDelayMs > 0) await Task.Delay(ReplyDelayMs, _cts.Token);
                    var reply = Encoding.UTF8.GetBytes($"{Id}:{text}");
                    await stream.WriteAsync(reply, _cts.Token);
                }
            }
            catch { }
            finally { client.Dispose(); }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            lock (_clients) foreach (var c in _clients) c.Dispose();
        }
    }
}
