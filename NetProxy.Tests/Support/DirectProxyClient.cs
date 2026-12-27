using NetProxy.Core;

namespace NetProxy.Tests.Support
{
    public sealed record DirectResult(OperationResult Result)
    {
        public bool IsOk() => Result.Success;
    }

    /// <summary>Synchronous in-process facade over <see cref="ProxyManager"/> used by the SQL Server load tests.</summary>
    public sealed class DirectProxyClient : IDisposable
    {
        private readonly ProxyManager _manager = new();

        public DirectResult Start(ProxyConfig config) => new(_manager.StartAsync(config).GetAwaiter().GetResult());
        public DirectResult PausedStart(ProxyConfig config) => new(_manager.StartAsync(config, paused: true).GetAwaiter().GetResult());
        public DirectResult Stop(int waitTime = 5000, bool forceStopAfterWaitTime = false) => new(_manager.StopAsync(waitTime, forceStopAfterWaitTime).GetAwaiter().GetResult());
        public DirectResult Transfer(ProxyConfig config, int waitTime = 5000, bool forceStopAfterWaitTime = false) => new(_manager.TransferAsync(config, waitTime, forceStopAfterWaitTime).GetAwaiter().GetResult());
        public DirectResult PausedTransfer(ProxyConfig config, int waitTime = 5000, bool forceStopAfterWaitTime = false) => new(_manager.TransferAsync(config, waitTime, forceStopAfterWaitTime, paused: true).GetAwaiter().GetResult());
        public void UnPause() => _manager.Unpause();
        public void Dispose() => _manager.Dispose();
    }
}
