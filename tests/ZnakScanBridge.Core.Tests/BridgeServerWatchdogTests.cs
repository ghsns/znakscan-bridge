using System.Net;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class BridgeServerWatchdogTests
{
    [Fact]
    public async Task ListenerFailure_IsRestartedByWatchdog()
    {
        using var temp = new TempDir();
        var port = TestFiles.FreeTcpPort();
        var baseUrl = $"http://127.0.0.1:{port}/";

        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        using var log = new BridgeLog(temp.Combine("logs"));
        var ops = new OperationLog();
        var tasks = new TaskStore(
            config.Current.InDir,
            config.Current.OutDir,
            config.Current.ProcessedDir,
            config.StatePath,
            new TaskStoreOptions { StableAge = TimeSpan.Zero },
            log: log);
        using var server = new BridgeServer(config, tasks, log, ops, new BridgeServerOptions
        {
            ListenerPrefixes = new[] { baseUrl },
            RestartDelay = TimeSpan.FromMilliseconds(50),
            RestartDelayMax = TimeSpan.FromMilliseconds(200),
            Version = "test",
        });

        Assert.True(server.Start(), server.LastError);
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("health")).StatusCode);

        // A network change / sleep kills the listener while _running used to stay true.
        server.AbortListenerForTests();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        var healthy = false;
        while (DateTime.UtcNow < deadline)
        {
            if (server.IsRunning)
            {
                try
                {
                    var response = await client.GetAsync("health");
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        healthy = true;
                        break;
                    }
                }
                catch (HttpRequestException)
                {
                    // still rebinding
                }
            }

            await Task.Delay(50);
        }

        Assert.True(healthy, "listener was not restarted");
        Assert.True(server.RestartCount >= 1);
        Assert.Contains(log.Tail(200), l => l.Contains("HTTP-сервер остановился", StringComparison.Ordinal));
    }
}
