using System;
using Shared.Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;


namespace Agent.Runner.Docker;

public abstract class DockerRunner : AbstractRunner, IProgress<ContainerStatsResponse>
{
    private const int KilledExitCode = 137;

    private ulong _peakMemoryBytes;
    private ulong _cpuNanoseconds;
    private DateTime _lastSampleAt;

    protected string? ContainerInputDir { get; set; } = null;
    protected string? ContainerOutputDir { get; set; } = null;

    private readonly DockerClient _client;

    private readonly string _imageName;

    protected List<string>? Entrypoint { get; set; }

    protected List<string>? Cmd { get; set; }

    protected DockerRunner(Assignment assignment, string imageName) : base(assignment)
    {
        _imageName = imageName;

        var uri = OperatingSystem.IsWindows()
            ? new Uri("npipe://./pipe/docker_engine")
            : new Uri("unix:///var/run/docker.sock");

        _client = new DockerClientBuilder().WithEndpoint(uri).Build();
    }


    protected override async Task Run(CancellationToken cancellationToken)
    {
        if (InputPath is null || OutputPath is null)
            throw new InvalidOperationException("Folders have not been prepared. Call PrepareFolders() first.");

        
        List<string> binds = [];
        if (!string.IsNullOrEmpty(ContainerInputDir))
        {
            string absoluteInputPath = Path.GetFullPath(InputPath).Replace("\\", "/");
            string bindConfigIn = $"{absoluteInputPath}:{ContainerInputDir}:z";
            binds.Add(bindConfigIn);            
        }
        if (!string.IsNullOrEmpty(ContainerOutputDir))
        {
            string absoluteOutputPath = Path.GetFullPath(OutputPath).Replace("\\", "/");
            string bindConfigOut = $"{absoluteOutputPath}:{ContainerOutputDir}:z";
            binds.Add(bindConfigOut);
        }
        
        Console.WriteLine($"[Docker] Tworzenie kontenera");

        long memoryBytes = Math.Min(MemMb, MaxMemoryMegaBytes) * 1024 * 1024;

        var response = await _client.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = _imageName,
            Entrypoint = Entrypoint!,
            Cmd = Cmd!,
            HostConfig = new HostConfig
            {
                Binds = binds,
                Memory = memoryBytes,
                MemorySwap = memoryBytes
            }
        }, cancellationToken);

        string containerId = response.ID;

        if (string.IsNullOrEmpty(containerId))
            throw new InvalidOperationException("Container was not created.");

        try
        {
            await _client.Containers.StartContainerAsync(containerId, new ContainerStartParameters(), cancellationToken);
            Console.WriteLine("[Docker] Kontener wystartował.");

            using var statsCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stats = _client.Containers.GetContainerStatsAsync(containerId, new ContainerStatsParameters { Stream = true }, this, statsCancellation.Token);

            var waitResponse = await _client.Containers.WaitContainerAsync(containerId, cancellationToken);

            await statsCancellation.CancelAsync();
            await stats.ContinueWith(_ => { });
            PeakMemMb = _peakMemoryBytes > 0 ? (int)Math.Ceiling(_peakMemoryBytes / 1048576d) : null;

            var state = (await _client.Containers.InspectContainerAsync(containerId, cancellationToken)).State!;
            double sampledSeconds = (_lastSampleAt.ToUniversalTime() - DateTimeOffset.Parse(state.StartedAt).UtcDateTime).TotalSeconds;
            CpuAvg = _cpuNanoseconds > 0 && sampledSeconds > 0 ? (_cpuNanoseconds / 1e9) / sampledSeconds : null;

            using var multiplexedStream = await _client.Containers.GetContainerLogsAsync(
                containerId,
                new ContainerLogsParameters
                {
                    ShowStdout = true,
                    ShowStderr = true
                },
                CancellationToken.None
            );

            var (stdout, stderr) = await multiplexedStream.ReadOutputToEndAsync(CancellationToken.None);

            Console.WriteLine("\n--- Wynik wykonania w kontenerze ---");
            if (!string.IsNullOrEmpty(stdout)) Console.WriteLine($"STDOUT: {stdout.Trim()}");
            if (!string.IsNullOrEmpty(stderr)) Console.WriteLine($"STDERR: {stderr.Trim()}");
            Console.WriteLine("------------------------------------\n");

            if (waitResponse.StatusCode != 0)
            {
                if (state.OOMKilled)
                    Reason = FailureReason.Oom;
                else if (waitResponse.StatusCode != KilledExitCode)
                    Reason = FailureReason.Crash;

                throw new InvalidOperationException($"Container exited with code {waitResponse.StatusCode}.");
            }
        }
        finally
        {
            await _client.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true });
            Console.WriteLine("[Docker] Kontener usunięty.");
        }
    }

    void IProgress<ContainerStatsResponse>.Report(ContainerStatsResponse stats)
    {
        ulong memory = stats.MemoryStats?.Usage ?? 0;
        if (stats.MemoryStats?.Stats?.TryGetValue("inactive_file", out var inactiveFile) == true)
            memory -= Math.Min(memory, inactiveFile);

        _peakMemoryBytes = Math.Max(_peakMemoryBytes, memory);

        if (stats.CPUStats?.CPUUsage?.TotalUsage >= _cpuNanoseconds)
        {
            _cpuNanoseconds = stats.CPUStats.CPUUsage.TotalUsage;
            _lastSampleAt = stats.Read;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _client.Dispose();

        base.Dispose(disposing);
    }
}
