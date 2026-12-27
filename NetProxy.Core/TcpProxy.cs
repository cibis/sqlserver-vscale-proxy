using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace NetProxy.Core
{
    public sealed class TcpProxy : IProxy
    {
        private readonly ProxyConfig _config;
        private readonly ManualResetEventSlim _resume;
        private readonly ILogger _log;
        private readonly ConcurrentDictionary<long, TcpConnection> _connections = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly object _acceptLock = new();

        private CancellationTokenSource? _acceptCts;
        private TcpListener? _listener;
        private Task _loop = Task.CompletedTask;
        private long _nextId;
        private volatile bool _fullyStopped;

        /// <summary>Connections without traffic for this long are closed. Milliseconds.</summary>
        public int ConnectionTimeout { get; set; } = 4 * 60 * 1000;
        /// <summary>How often idle connections are looked for. Milliseconds.</summary>
        public int SweepInterval { get; set; } = 10 * 1000;
        /// <summary>How long after the last server response a connection still counts as busy. Milliseconds.</summary>
        public int QuietPeriod { get; set; } = 250;

        public TcpProxy(ProxyConfig config, ManualResetEventSlim resume, ILogger? logger = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _resume = resume ?? throw new ArgumentNullException(nameof(resume));
            _log = logger ?? NullLogger.Instance;
        }

        public ProxyConfig Config => _config;
        public bool FullyStopped => _fullyStopped;
        public int ActiveConnections => _connections.Count;
        public int BusyConnections => _connections.Values.Count(c => c.IsBusy(QuietPeriod));

        public Task Start()
        {
            var errors = _config.Validate();
            if (errors.Count > 0)
                throw new ArgumentException(string.Join(" ", errors));

            var localIp = string.IsNullOrWhiteSpace(_config.localIp) ? IPAddress.IPv6Any : IPAddress.Parse(_config.localIp);
            var listener = new TcpListener(new IPEndPoint(localIp, _config.localPort!.Value));
            if (localIp.AddressFamily == AddressFamily.InterNetworkV6)
                listener.Server.DualMode = true;
            listener.Start(); // throws here (to the caller) when the port is taken
            _listener = listener;

            _log.LogInformation("TCP proxy listening on [{LocalIp}]:{LocalPort} -> [{Host}]:{Port}",
                localIp, _config.localPort, _config.forwardIp, _config.forwardPort);

            _loop = Task.Run(RunAsync);
            return _loop;
        }

        public void InterruptPendingAccept()
        {
            lock (_acceptLock)
            {
                try { _acceptCts?.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        private bool WaitForResume()
        {
            try { _resume.Wait(_shutdown.Token); }
            catch (OperationCanceledException) { return false; }
            return !_shutdown.IsCancellationRequested;
        }

        private async Task RunAsync()
        {
            var sweeper = Task.Run(SweepAsync);
            try
            {
                while (!_shutdown.IsCancellationRequested)
                {
                    if (!WaitForResume()) break;

                    TcpClient client;
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
                    {
                        lock (_acceptLock) { _acceptCts = cts; }
                        try
                        {
                            client = await _listener!.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { continue; }   // paused or stopping
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException ex)
                        {
                            if (_shutdown.IsCancellationRequested) break;
                            _log.LogWarning(ex, "Accept failed");
                            await Task.Delay(100).ConfigureAwait(false);
                            continue;
                        }
                        finally
                        {
                            lock (_acceptLock) { if (ReferenceEquals(_acceptCts, cts)) _acceptCts = null; }
                        }
                    }

                    // A pause may have started right after the accept: hold the client until resumed.
                    if (!WaitForResume())
                    {
                        client.Dispose();
                        break;
                    }

                    var id = Interlocked.Increment(ref _nextId);
                    var connection = new TcpConnection(id, client, _config.forwardIp!.Trim(), _config.forwardPort!.Value, _log);
                    _connections[id] = connection;
                    _ = connection.RunAsync().ContinueWith(_ => _connections.TryRemove(id, out TcpConnection? _), TaskScheduler.Default);
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "TCP proxy accept loop failed");
                throw;
            }
            finally
            {
                try { await sweeper.ConfigureAwait(false); } catch { }
                _fullyStopped = true;
            }
        }

        private async Task SweepAsync()
        {
            try
            {
                while (!_shutdown.IsCancellationRequested)
                {
                    await Task.Delay(SweepInterval, _shutdown.Token).ConfigureAwait(false);
                    var now = Environment.TickCount64;
                    foreach (var c in _connections.Values)
                    {
                        if (now - c.LastActivity > ConnectionTimeout)
                        {
                            _log.LogInformation("Closing idle connection {Id}", c.Id);
                            c.Stop();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        public async Task<bool> StopAsync(int waitTime, bool force, CancellationToken cancellationToken = default)
        {
            InterruptPendingAccept();

            var sw = Stopwatch.StartNew();
            bool drained;
            while (true)
            {
                drained = BusyConnections == 0 && await DatabaseIsIdleAsync(cancellationToken).ConfigureAwait(false);
                if (drained || sw.ElapsedMilliseconds >= waitTime) break;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            if (!drained && !force)
            {
                _log.LogWarning("Failed to stop: connections still busy after {WaitTime}ms", waitTime);
                return false;
            }

            _log.LogInformation(drained ? "Draining finished, stopping" : "Forced stop after {WaitTime}ms", waitTime);

            _shutdown.Cancel();
            try { _listener?.Stop(); } catch { }
            foreach (var c in _connections.Values) c.Stop();

            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogDebug(ex, "Accept loop ended with an error while stopping"); }
            _fullyStopped = true;
            return true;
        }

        /// <summary>
        /// Optional second drain check: asks the destination whether any user session (other than this probe) is running a request.
        /// Returns true when no connection string is configured. A failing probe is treated as "not idle".
        /// </summary>
        private async Task<bool> DatabaseIsIdleAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_config.directConnectionString)) return true;
            try
            {
                await using var con = new SqlConnection(_config.directConnectionString);
                await con.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = con.CreateCommand();
                cmd.CommandText = @"
                    select count(*)
                    from sys.dm_exec_requests r
                    join sys.dm_exec_sessions s on s.session_id = r.session_id
                    where s.is_user_process = 1 and r.session_id <> @@SPID";
                var active = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
                if (active > 0) _log.LogDebug("{Active} active request(s) on the database", active);
                return active == 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Database idle check failed; treating the database as busy");
                return false;
            }
        }
    }

    internal sealed class TcpConnection
    {
        private readonly TcpClient _client;
        private readonly string _host;
        private readonly int _port;
        private readonly ILogger _log;
        private readonly TcpClient _forward = new() { NoDelay = true };
        private readonly CancellationTokenSource _cts = new();
        private long _lastActivity = Environment.TickCount64;
        private long _lastForward;
        private long _lastResponse;
        private volatile bool _established;
        private long _bytesForwarded;
        private long _bytesResponded;

        public long Id { get; }
        public long LastActivity => Volatile.Read(ref _lastActivity);

        public TcpConnection(long id, TcpClient client, string host, int port, ILogger log)
        {
            Id = id;
            _client = client;
            _client.NoDelay = true;
            _host = host;
            _port = port;
            _log = log;
        }

        /// <summary>
        /// Heuristic for "a request is in flight": the client sent something the server has not answered yet,
        /// or the server answered very recently (a result set may still be streaming).
        /// </summary>
        public bool IsBusy(int quietPeriodMs)
        {
            if (!_established) return false;
            var f = Volatile.Read(ref _lastForward);
            var r = Volatile.Read(ref _lastResponse);
            if (f > r) return true;
            return r != 0 && Environment.TickCount64 - r < quietPeriodMs;
        }

        public void Stop()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _forward.Close(); } catch { }
            try { _client.Close(); } catch { }
        }

        public async Task RunAsync()
        {
            var ct = _cts.Token;
            try
            {
                using (_client)
                using (_forward)
                {
                    var addresses = await Dns.GetHostAddressesAsync(_host, ct).ConfigureAwait(false);
                    await _forward.ConnectAsync(addresses, _port, ct).ConfigureAwait(false);
                    _established = true;
                    _log.LogDebug("Connection {Id}: {Source} => {Remote}", Id, _client.Client.RemoteEndPoint, _forward.Client.RemoteEndPoint);

                    using var serverStream = _forward.GetStream();
                    using var clientStream = _client.GetStream();
                    using var reg = ct.Register(() => { try { serverStream.Close(); clientStream.Close(); } catch { } });

                    var up = CopyAsync(clientStream, serverStream, true, ct);
                    var down = CopyAsync(serverStream, clientStream, false, ct);
                    await Task.WhenAny(up, down).ConfigureAwait(false);
                    _established = false;
                    try { _cts.Cancel(); } catch { }
                    await Task.WhenAll(up, down).ConfigureAwait(false); // both swallow their own errors
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
            {
                _log.LogDebug("Connection {Id} ended: {Reason}", Id, ex.Message);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Connection {Id} failed", Id);
            }
            finally
            {
                _established = false;
                _log.LogDebug("Connection {Id} closed. {Up} bytes forwarded, {Down} bytes responded", Id, _bytesForwarded, _bytesResponded);
            }
        }

        private async Task CopyAsync(Stream source, Stream destination, bool forward, CancellationToken ct)
        {
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    var now = Environment.TickCount64;
                    Volatile.Write(ref _lastActivity, now);
                    if (forward) Volatile.Write(ref _lastForward, now);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (!forward) Volatile.Write(ref _lastResponse, Environment.TickCount64);
                    if (forward) Interlocked.Add(ref _bytesForwarded, read); else Interlocked.Add(ref _bytesResponded, read);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException) { }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
