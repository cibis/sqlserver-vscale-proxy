using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetProxy.Core;

namespace NetProxy.Console
{
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information));
            var log = loggerFactory.CreateLogger("NetProxy.Console");

            try
            {
                var path = args.Length > 0 ? args[0] : "config.json";
                var json = await File.ReadAllTextAsync(path);
                var configs = JsonSerializer.Deserialize<Dictionary<string, ProxyConfig>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (configs == null || configs.Count == 0)
                    throw new InvalidOperationException($"{path} does not contain any proxy definitions");

                // One manager per proxy definition: every manager owns its own pause gate and listener.
                var managers = new List<ProxyManager>();
                foreach (var (name, config) in configs)
                {
                    var manager = new ProxyManager(loggerFactory);
                    var result = await manager.StartAsync(config);
                    if (!result.Success)
                    {
                        log.LogError("Failed to start '{Name}': {Message}", name, result.Message);
                        foreach (var m in managers) m.Dispose();
                        return 1;
                    }
                    managers.Add(manager);
                }

                using var exit = new ManualResetEventSlim();
                System.Console.CancelKeyPress += (_, e) => { e.Cancel = true; exit.Set(); };
                log.LogInformation("{Count} proxy(ies) running. Press Ctrl+C to stop.", managers.Count);
                exit.Wait();

                foreach (var m in managers) m.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "NetProxy console failed");
                return 1;
            }
        }
    }
}
