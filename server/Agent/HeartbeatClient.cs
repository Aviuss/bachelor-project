using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agent.Runner;
using Shared.Contracts;

namespace Agent;

class HeartbeatClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FinalHeartbeatTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;
    private readonly RunnerFactory _runners;

    public HeartbeatClient(string masterUrl, string token, RunnerFactory runners)
    {
        _client = new HttpClient { BaseAddress = new Uri(masterUrl), Timeout = RequestTimeout };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _runners = runners;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine($"[Heartbeat] Sending heartbeats to {_client.BaseAddress}");
        try
        {
            while (true)
            {
                var delay = await SendHeartbeatAsync(cancellationToken);
                await Task.Delay(delay, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("[Heartbeat] Stopped.");
        }
    }

    public async Task SendFinalAsync()
    {
        var reports = _runners.GetReports();
        if (reports.Count == 0)
            return;

        using var timeout = new CancellationTokenSource(FinalHeartbeatTimeout);
        try
        {
            var request = new HeartbeatRequest(reports, ShuttingDown: true);
            using var response = await _client.PostAsJsonAsync("/agent/v1/heartbeat", request, timeout.Token);
            response.EnsureSuccessStatusCode();
            Console.WriteLine($"[Heartbeat] Final heartbeat sent with {reports.Count} reports.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"[Heartbeat] Final heartbeat failed: {e.Message}");
        }
    }

    private async Task<TimeSpan> SendHeartbeatAsync(CancellationToken cancellationToken)
    {
        HeartbeatResponse heartbeat;
        var runsChanged = _runners.ChangeToken;
        using var requestToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runsChanged);
        try
        {
            var request = new HeartbeatRequest(_runners.GetReports(), _runners.JobTypeIds,
                MaxMemoryMegaBytes: _runners.MaxMemoryMegaBytes, MaxCpuCores: Environment.ProcessorCount);
            using var response = await _client.PostAsJsonAsync("/agent/v1/heartbeat", request, requestToken.Token);
            response.EnsureSuccessStatusCode();

            heartbeat = (await response.Content.ReadFromJsonAsync<HeartbeatResponse>(requestToken.Token))!;
        }
        catch (OperationCanceledException) when (runsChanged.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return TimeSpan.Zero;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested
                                  && e is HttpRequestException or TaskCanceledException or JsonException)
        {
            Console.Error.WriteLine($"[Heartbeat] Failed, retrying in {RetryDelay.TotalSeconds} s: {e.Message}");
            return RetryDelay;
        }

        foreach (var closed in heartbeat.Closed)
        {
            _ = _runners.CloseAsync((closed.JobId, closed.AttemptId)); 
            Console.WriteLine($"[Heartbeat] Attempt {closed.AttemptId} of job {closed.JobId} closed.");
        }

        foreach (var assignment in heartbeat.Assignments)
        {
            Console.WriteLine(
                $"[Heartbeat] Attempt {assignment.AttemptId} of job {assignment.JobId} (type {assignment.JobTypeId}), {assignment.Resources.Count} resources");
            _ = _runners.RunAsync(assignment);
        }

        return TimeSpan.Zero;
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
