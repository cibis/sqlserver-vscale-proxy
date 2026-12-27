namespace NetProxy.Core
{
    public interface IProxy
    {
        ProxyConfig Config { get; }
        bool FullyStopped { get; }
        int ActiveConnections { get; }
        /// <summary>Connections that currently have a request in flight (or just finished one).</summary>
        int BusyConnections { get; }

        /// <summary>
        /// Binds the listener synchronously (so bind errors are thrown to the caller) and then runs the accept loop.
        /// The returned task completes when the proxy has stopped.
        /// </summary>
        Task Start();

        /// <summary>Cancels a pending accept so that no new connection is taken while paused.</summary>
        void InterruptPendingAccept();

        /// <summary>
        /// Waits up to <paramref name="waitTime"/> ms for in-flight work to drain, then stops. If it did not drain
        /// and <paramref name="force"/> is false, nothing is stopped and false is returned.
        /// </summary>
        Task<bool> StopAsync(int waitTime, bool force, CancellationToken cancellationToken = default);
    }
}
