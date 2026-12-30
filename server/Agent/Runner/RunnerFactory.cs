using System;
using System.Collections.Concurrent;
using Agent.Runner.CSharp.Implementations;
using Agent.Runner.Docker.Implementations;
using Shared;
using Shared.Contracts;

namespace Agent.Runner;

public class RunnerFactory
{
    private static readonly Dictionary<int, Func<Assignment, AbstractRunner>> RunnerDefinitions = new()
    { // JobTypeId : creates AbstractRunner
        [JobTypes.AppendText.TypeId] = a => new AppendTextJob(a),
        [JobTypes.PrependText.TypeId] = a => new PrependTextJob(a),
        [JobTypes.DnaAeonEncode.TypeId] = a => new DnaAeonJob(a, DnaAeonMode.Encode),
        [JobTypes.DnaAeonDecode.TypeId] = a => new DnaAeonJob(a, DnaAeonMode.Decode),
        [JobTypes.Dt4dds.TypeId] = a => new DT4DDS(a),
        [JobTypes.ShapleyAnalysis.TypeId] = a => new ShapleyAnalysisJob(a),
        [JobTypes.ChamaeleoEncode.TypeId] = a => new ChamaeleoJob(a, ChamaeleoMode.Encode),
        [JobTypes.ChamaeleoDecode.TypeId] = a => new ChamaeleoJob(a, ChamaeleoMode.Decode),
    };

    public IReadOnlyList<int> JobTypeIds { get; }
    public long MaxMemoryMegaBytes { get; }
    public double MaxCpuCores { get; }

    private sealed record Run(AbstractRunner? Runner, Task? Execution, string? RejectedError);

    private readonly S3manager _s3;
    private readonly string _workDir;
    private readonly CancellationToken _stopping;
    private readonly ConcurrentDictionary<(int JobId, int AttemptId), Run> _runs = new();
    private CancellationTokenSource _changed = new();

    public CancellationToken ChangeToken => Volatile.Read(ref _changed).Token;

    public RunnerFactory(S3manager s3, string workDir, IReadOnlyList<int> jobTypeIds, long maxMemoryMegaBytes, double maxCpuCores, CancellationToken stopping)
    {
        var missing = JobTypes.All.Where(type => !RunnerDefinitions.ContainsKey(type.TypeId)).Select(type => type.TypeName).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"No runner for job types: {string.Join(", ", missing)}.");

        if (jobTypeIds.Count == 0)
            throw new InvalidOperationException("No job types configured.");

        JobTypeIds = jobTypeIds;
        _s3 = s3;
        _workDir = workDir;
        MaxMemoryMegaBytes = maxMemoryMegaBytes;
        MaxCpuCores = maxCpuCores;
        _stopping = stopping;
    }

    public async Task RunAsync(Assignment assignment)
    {
        var key = (assignment.JobId, assignment.AttemptId);
        if (_runs.ContainsKey(key))
            return;

        if (!RunnerDefinitions.TryGetValue(assignment.JobTypeId, out var create))
        {
            _runs.TryAdd(key, new Run(null, null, $"Not found jobTypeId {assignment.JobTypeId}"));
            return;
        }

        AbstractRunner runner;
        try
        {
            runner = create(assignment);
            runner.WorkDir = _workDir;
            runner.MaxMemoryMegaBytes = MaxMemoryMegaBytes;
            runner.MaxCpuCores = MaxCpuCores;
        }
        catch (Exception ex)
        {
            _runs.TryAdd(key, new Run(null, null, ex.Message));
            return;
        }

        using (runner)
        {
            var execution = runner.ExecuteAsync(_s3, _stopping);
            _runs[key] = new Run(runner, execution, null);
            try
            {
                await execution;
            }
            finally
            {
                Interlocked.Exchange(ref _changed, new CancellationTokenSource()).Cancel();
            }
        }
    }

    public IReadOnlyList<AttemptReport> GetReports()
    {
        var reports = new List<AttemptReport>();

        foreach (var (key, run) in _runs)
        {
            var runner = run.Runner;
            if (runner is null)
            {
                reports.Add(new AttemptReport(key.JobId, key.AttemptId, RunStatus.Failed, run.RejectedError, null, null, [], FailureReason: FailureReason.Error));
                continue;
            }

            reports.Add(new AttemptReport(key.JobId, key.AttemptId, runner.Status, runner.Error?.Message, runner.StartedAt, runner.FinishedAt, runner.OutputResources, runner.PeakMemMb, runner.CpuSeconds, runner.Reason));
        }

        return reports;
    }

    public async Task StopAsync()
    {
        foreach (var (key, run) in _runs)
        {
            if (run.Runner is null)
                continue;

            try
            {
                if (run.Execution is not null)
                    await run.Execution;
                run.Runner.Cleanup();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[Runner] Cleanup of attempt {key.AttemptId} failed: {e.Message}");
            }
        }
    }

    public async Task CloseAsync((int JobId, int AttemptId) key)
    {
        if (!_runs.TryRemove(key, out var run) || run.Runner is null)
            return;

        try
        {
            run.Runner.Cancel();
            if (run.Execution is not null)
                await run.Execution;
            run.Runner.Cleanup();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[Runner] Cleanup of attempt {key.AttemptId} failed: {e.Message}");
        }
    }
}
