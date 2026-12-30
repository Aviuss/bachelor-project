using System;
using System.Data;
using System.IO;
using System.Runtime.InteropServices;
using Shared.Contracts;

namespace Agent;

public class Program
{
    static async Task Main(string[] args)
    {
        using var stopping = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stopping.Cancel();
        }
        using var onInterrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

        var jobTypeIds = Required("AGENT_JOB_TYPES")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => JobTypes.All.FirstOrDefault(type => type.TypeName == name)?.TypeId
                            ?? throw new InvalidOperationException($"Unknown job type '{name}'."))
            .ToList();

        long maxMemoryMegaBytes = long.Parse(Required("AGENT_MAX_MEMORY_MB"));
        double maxCpuCores = int.Parse(Required("AGENT_MAX_CPU_PERCENT")) / 100.0 * Environment.ProcessorCount;

        var runners = new Runner.RunnerFactory(CreateS3Manager(), Required("AGENT_WORK_DIR"), jobTypeIds, maxMemoryMegaBytes, maxCpuCores, stopping.Token);
        using var heartbeat = new HeartbeatClient(Required("MASTER_AGENT_URL"), Required("AGENT_TOKEN"), runners);
        await heartbeat.RunAsync(stopping.Token);

        await runners.StopAsync();
        await heartbeat.SendFinalAsync();
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not configured.");

    private static Shared.S3manager CreateS3Manager() => new(
        endpoint: Required("AWS_ENDPOINT_URL_S3"),
        region: Required("AWS_DEFAULT_REGION"),
        accessKey: Required("AWS_ACCESS_KEY_ID"),
        secretKey: Required("AWS_SECRET_ACCESS_KEY"),
        bucket: Required("S3_BUCKET"));

}



