using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace NetProxy.Core
{
    public enum OperationStatus { Ok, Invalid, Conflict, Failed }

    public sealed record OperationResult(OperationStatus Status, string Message)
    {
        public bool Success => Status == OperationStatus.Ok;
        public static OperationResult Ok(string message) => new(OperationStatus.Ok, message);
        public static OperationResult Invalid(string message) => new(OperationStatus.Invalid, message);
        public static OperationResult Conflict(string message) => new(OperationStatus.Conflict, message);
        public static OperationResult Failed(string message) => new(OperationStatus.Failed, message);
    }

    /// <summary>Connection details are intentionally not part of the status.</summary>
    public sealed record ProxyStatus(string ForwardHost, int ForwardPort, string? LocalIp, int LocalPort,
                                     int ActiveConnections, int BusyConnections, bool Stopped);

    /// <summary>
    /// Owns the running proxies and the pause gate, and serialises start/stop/transfer operations.
    /// </summary>
    public class ProxyManager : IDisposable
    {
        public const string ConnectionStringSetting = "NETPROXY_DB_CONNECTION_STRING";

        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger _log;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _lock = new();
        private readonly List<IProxy> _proxies = new();
        private readonly ManualResetEventSlim _resume = new(true);

        /// <summary>Used when a request does not carry its own directConnectionString.</summary>
        public string? DefaultDbConnectionString { get; set; }
        /// <summary>How long a mutating call waits for another one to finish before answering "busy".</summary>
        public TimeSpan GateTimeout { get; set; } = TimeSpan.FromSeconds(1);
        /// <summary>Test hook to build proxies with custom timings.</summary>
        public Func<ProxyConfig, ManualResetEventSlim, ILogger, IProxy>? ProxyFactory { get; set; }

        public ProxyManager(ILoggerFactory? loggerFactory = null, string? defaultDbConnectionString = null)
        {
            _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
            _log = _loggerFactory.CreateLogger<ProxyManager>();
            DefaultDbConnectionString = defaultDbConnectionString ?? Environment.GetEnvironmentVariable(ConnectionStringSetting);
        }

        public bool IsPaused => !_resume.IsSet;
        public bool IsRunning { get { lock (_lock) return _proxies.Count > 0; } }

        public virtual IReadOnlyList<ProxyStatus> GetStatus()
        {
            lock (_lock)
            {
                return _proxies.Select(p => new ProxyStatus(p.Config.forwardIp!, p.Config.forwardPort!.Value, p.Config.localIp,
                    p.Config.localPort!.Value, p.ActiveConnections, p.BusyConnections, p.FullyStopped)).ToList();
            }
        }

        public Task<OperationResult> StartAsync(ProxyConfig config, bool paused = false) =>
            WithGate(() => Task.FromResult(StartCore(config, paused)));

        public Task<OperationResult> StopAsync(int waitTime, bool forceStopAfterWaitTime) =>
            WithGate(() => StopCore(waitTime, forceStopAfterWaitTime));

        public Task<OperationResult> ResetAsync() =>
            WithGate(() => StopCore(0, true));

        public Task<OperationResult> TransferAsync(ProxyConfig config, int waitTime, bool forceStopAfterWaitTime, bool paused = false) =>
            WithGate(async () =>
            {
                // Validate first so a bad request can never leave the proxy stopped.
                var errors = config.Validate();
                if (errors.Count > 0) return OperationResult.Invalid(string.Join(" ", errors));

                var stopped = await StopCore(waitTime, forceStopAfterWaitTime).ConfigureAwait(false);
                if (!stopped.Success) return stopped;

                var started = StartCore(config, paused);
                if (!started.Success) return OperationResult.Failed($"Old proxy was stopped but the new one failed to start: {started.Message}");
                return OperationResult.Ok($"SQL proxy TRANSFERRED {DateTime.Now:s}, waitTime {waitTime}, forceStopAfterWaitTime {forceStopAfterWaitTime}");
            });

        /// <summary>Lets paused connections through. Never waits for other operations.</summary>
        public void Unpause()
        {
            _resume.Set();
            _log.LogInformation("SQL proxy UNPAUSED");
        }

        private async Task<OperationResult> WithGate(Func<Task<OperationResult>> action)
        {
            if (!await _gate.WaitAsync(GateTimeout).ConfigureAwait(false))
                return OperationResult.Conflict("Another operation is in progress");
            try { return await action().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }

        private OperationResult StartCore(ProxyConfig config, bool paused)
        {
            var errors = config.Validate();
            if (errors.Count > 0) return OperationResult.Invalid(string.Join(" ", errors));

            lock (_lock)
            {
                if (_proxies.Count > 0) return OperationResult.Conflict("Service is still running");
            }

            var effective = config.Clone();
            if (string.IsNullOrWhiteSpace(effective.directConnectionString))
                effective.directConnectionString = DefaultDbConnectionString;

            if (paused) _resume.Reset(); else _resume.Set();

            try
            {
                var logger = _loggerFactory.CreateLogger<TcpProxy>();
                IProxy proxy = ProxyFactory?.Invoke(effective, _resume, logger) ?? new TcpProxy(effective, _resume, logger);
                var task = proxy.Start();
                lock (_lock) _proxies.Add(proxy);
                _ = task.ContinueWith(t =>
                {
                    if (t.IsFaulted) _log.LogError(t.Exception, "Proxy terminated unexpectedly");
                    lock (_lock) _proxies.Remove(proxy);
                }, TaskScheduler.Default);
                _log.LogInformation("SQL proxy STARTED{Paused}", paused ? " (paused)" : "");
                return OperationResult.Ok(paused ? "SQL proxy STARTED (paused)" : "SQL proxy STARTED");
            }
            catch (Exception ex)
            {
                _resume.Set();
                _log.LogError(ex, "SQL proxy failed to start");
                return OperationResult.Failed($"SQL proxy failed to start: {ex.Message}");
            }
        }

        private async Task<OperationResult> StopCore(int waitTime, bool force)
        {
            _resume.Reset(); // hold back new connections while draining
            List<IProxy> snapshot;
            lock (_lock) snapshot = _proxies.ToList();
            foreach (var p in snapshot) p.InterruptPendingAccept();

            foreach (var p in snapshot)
            {
                bool stopped;
                try { stopped = await p.StopAsync(waitTime, force).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Error while stopping proxy");
                    _resume.Set();
                    return OperationResult.Failed("SQL proxy FAILED to stop: " + ex.Message);
                }

                if (!stopped)
                {
                    _resume.Set(); // resume traffic: nothing was dropped
                    return OperationResult.Conflict($"SQL proxy FAILED to stop: connections still busy after {waitTime}ms");
                }
                lock (_lock) _proxies.Remove(p);
            }

            _resume.Set();
            _log.LogInformation("SQL proxy STOPPED");
            return OperationResult.Ok("SQL proxy STOPPED");
        }

        public void Dispose()
        {
            try { StopCore(0, true).GetAwaiter().GetResult(); } catch { }
            _gate.Dispose();
            _resume.Dispose();
        }
    }
}
