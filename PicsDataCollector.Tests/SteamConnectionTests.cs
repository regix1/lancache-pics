using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using PicsDataCollector.Services;
using SteamKit2;
using SteamKit2.Discovery;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class SteamConnectionTests
{
    [Fact]
    public async Task FailedConnect_DoesNotAddTwoSecondsToPrintedWait()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var stopAccept = new CancellationTokenSource();
        int acceptCount = 0;

        Task acceptLoop = Task.Run(async () =>
        {
            while (!stopAccept.IsCancellationRequested)
            {
                TcpClient accepted;
                try
                {
                    accepted = await listener.AcceptTcpClientAsync(stopAccept.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                int number = Interlocked.Increment(ref acceptCount);
                if (number == 1)
                {
                    await Task.Delay(200);
                    accepted.Dispose();
                }
                else
                {
                    accepted.Dispose();
                    break;
                }
            }
        });

        var retryPrinted = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnectPrinted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = new Stopwatch();
        TextWriter originalOut = Console.Out;
        var writer = new LineWatchWriter(line =>
        {
            if (line.StartsWith("Retrying in ", StringComparison.Ordinal))
            {
                string secondsText = line["Retrying in ".Length..].Split(' ')[0];
                double seconds = double.Parse(secondsText, CultureInfo.InvariantCulture);
                watch.Restart();
                retryPrinted.TrySetResult(seconds);
            }
            else if (retryPrinted.Task.IsCompleted && line.StartsWith("Connecting to Steam...", StringComparison.Ordinal))
            {
                watch.Stop();
                secondConnectPrinted.TrySetResult();
            }
        });

        SteamConfiguration configuration = SteamConfiguration.Create(config =>
            config
                .WithDirectoryFetch(false)
                .WithProtocolTypes(ProtocolTypes.Tcp)
                .WithServerListProvider(new SingleServerList(endpoint)));
        var client = new SteamClient(configuration);
        var service = new SteamConnectionService(client);

        Console.SetOut(writer);
        try
        {
            // Run off xUnit's SynchronizationContext so a synchronous continuation runs on the callback thread.
            Task connectTask = Task.Run(service.ConnectAndLoginAsync);
            double printedSeconds = await retryPrinted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await secondConnectPrinted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            double elapsedSeconds = watch.Elapsed.TotalSeconds;
            double overhead = elapsedSeconds - printedSeconds;

            Assert.True(
                overhead < 1.0,
                $"Retry waited {elapsedSeconds:F2} s after printing {printedSeconds:F1} s (overhead {overhead:F2} s).");
        }
        finally
        {
            stopAccept.Cancel();
            listener.Stop();
            service.Disconnect();
            writer.Stop();
            Console.SetOut(originalOut);
            await Task.WhenAny(acceptLoop, Task.Delay(TimeSpan.FromSeconds(2)));
        }
    }

    [Fact]
    public async Task RenewSession_WithTwoHundredQueuedCallbacks_DoesNotFailFirstAttemptWithDisconnectedDuringConnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var stopAccept = new CancellationTokenSource();
        var heldClients = new List<TcpClient>();
        var firstAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acceptCount = 0;

        Task acceptLoop = Task.Run(async () =>
        {
            while (!stopAccept.IsCancellationRequested)
            {
                TcpClient accepted;
                try
                {
                    accepted = await listener.AcceptTcpClientAsync(stopAccept.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                lock (heldClients)
                {
                    heldClients.Add(accepted);
                }
                if (Interlocked.Increment(ref acceptCount) == 1)
                {
                    firstAccepted.TrySetResult();
                }
            }
        });

        var connectingSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptFailed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        TextWriter originalOut = Console.Out;
        var writer = new LineWatchWriter(line =>
        {
            if (line.StartsWith("Connecting to Steam...", StringComparison.Ordinal))
            {
                connectingSeen.TrySetResult();
            }
            else if (line.StartsWith("Connection attempt 1 failed:", StringComparison.Ordinal))
            {
                attemptFailed.TrySetResult(line);
            }
        });

        SteamConfiguration configuration = SteamConfiguration.Create(config =>
            config
                .WithDirectoryFetch(false)
                .WithProtocolTypes(ProtocolTypes.Tcp)
                .WithServerListProvider(new SingleServerList(endpoint)));
        var client = new SteamClient(configuration);
        var service = new SteamConnectionService(client);

        Console.SetOut(writer);
        try
        {
            client.Connect();
            await firstAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 200; i++)
            {
                client.PostCallback(new DummyCallback());
            }

            Task renewTask = service.RenewSessionAsync();
            await connectingSeen.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Task finished = await Task.WhenAny(attemptFailed.Task, Task.Delay(TimeSpan.FromSeconds(4)));
            if (finished == attemptFailed.Task)
            {
                string line = await attemptFailed.Task;
                Assert.DoesNotContain("Disconnected during connect", line);
            }
        }
        finally
        {
            stopAccept.Cancel();
            listener.Stop();
            service.Disconnect();
            writer.Stop();
            Console.SetOut(originalOut);
            lock (heldClients)
            {
                foreach (TcpClient held in heldClients)
                {
                    held.Dispose();
                }
            }
            await Task.WhenAny(acceptLoop, Task.Delay(TimeSpan.FromSeconds(2)));
        }
    }

    // Nothing ends the first job here, as when the connection drops between the send and the creation of the job.
    [Fact]
    public async Task JobThatNeverEnds_StopsWaitingAtTheLimitAndTheNextTrySucceeds()
    {
        var steam = new EnumerationTests.AnsweringSteam(null, 42_000_500);

        uint value = await steam.Service().GetCurrentChangeNumberAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(42_000_500u, value);
        Assert.Equal(2, steam.Requests);
        Assert.Equal(1, steam.Renewals);
    }

    [Fact]
    public void WaitForAnAnswer_IsLongerThanTheLimitOnTheJob()
    {
        Assert.True(new PicsEnumerationService(new SteamConnectionService()).AnswerLimit > DepotMappingService.PicsJobLimit);
    }

    private sealed class DummyCallback : CallbackMsg
    {
    }

    private sealed class SingleServerList(IPEndPoint endpoint) : IServerListProvider
    {
        public DateTime LastServerListRefresh => DateTime.UtcNow;

        public Task<IEnumerable<ServerRecord>> FetchServerListAsync()
        {
            return Task.FromResult<IEnumerable<ServerRecord>>([ServerRecord.CreateSocketServer(endpoint)]);
        }

        public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class LineWatchWriter(Action<string> onLine) : TextWriter
    {
        private volatile bool _stopped;

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public void Stop()
        {
            _stopped = true;
        }

        public override void WriteLine(string? value)
        {
            if (!_stopped && value != null)
            {
                onLine(value);
            }
        }
    }
}
