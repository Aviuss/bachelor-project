using System;
using System.Collections.Concurrent;
using Agent.Runner.CSharp.Implementations;
using Agent.Runner.Docker.Implementations;
using Shared;
using Shared.Contracts;

namespace Agent.Runner;

public class JobManager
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

    public sealed record Run(Assignment Assignment, long BatchNo, AbstractRunner? Runner, Task? Execution, string? RejectedError);

    private readonly S3manager _s3;
    private readonly string _workDir;
    private readonly CancellationToken _stopping;
    private readonly ConcurrentDictionary<(int JobId, int AttemptId), Run> _runs = new();
    private CancellationTokenSource _changed = new();
    private long _batchNo;
    private readonly Lock _startLock = new();

    public CancellationToken ChangeToken => Volatile.Read(ref _changed).Token;

    public JobManager(S3manager s3, string workDir, IReadOnlyList<int> jobTypeIds, long maxMemoryMegaBytes, CancellationToken stopping)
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
        _stopping = stopping;
    }

    public void Receive(IReadOnlyList<Assignment> assignments)
    {
        var newAssignments = assignments.Where(assignment => !_runs.ContainsKey((assignment.JobId, assignment.AttemptId))).ToList();
        if (newAssignments.Count > 0)
            _batchNo++;

        foreach (var assignment in newAssignments)
        {
            Console.WriteLine($"[Runner] Batch {_batchNo}: attempt {assignment.AttemptId} of job {assignment.JobId} (type {assignment.JobTypeId}), {assignment.Resources.Count} resources");

            _runs[(assignment.JobId, assignment.AttemptId)] = CreateRun(assignment);
        }

        StartJobsThatFit();
    }

    private void StartJobsThatFit()
    {
        lock (_startLock)
        {
            while (!_stopping.IsCancellationRequested)
            {
                var waiting = _runs.Values.Where(run => run.Runner?.Status == RunStatus.Assigned).ToList();
                var running = _runs.Values.Where(run => run.Runner?.Status == RunStatus.Running).ToList();

                var next = LocalScheduler.PickNext(waiting, running, MaxMemoryMegaBytes, Environment.ProcessorCount);
                if (next is null)
                    return;

                Console.WriteLine($"[Runner] Starting attempt {next.Assignment.AttemptId} from batch {next.BatchNo}.");
                _ = RunAsync((next.Assignment.JobId, next.Assignment.AttemptId), next.Runner!);
            }
        }
    }

    private Run CreateRun(Assignment assignment)
    {
        if (!RunnerDefinitions.TryGetValue(assignment.JobTypeId, out var create))
            return new Run(assignment, _batchNo, null, null, $"Not found jobTypeId {assignment.JobTypeId}");

        try
        {
            var runner = create(assignment);
            runner.WorkDir = _workDir;
            runner.MaxMemoryMegaBytes = MaxMemoryMegaBytes;
            return new Run(assignment, _batchNo, runner, null, null);
        }
        catch (Exception ex)
        {
            return new Run(assignment, _batchNo, null, null, ex.Message);
        }
    }

    private async Task RunAsync((int JobId, int AttemptId) key, AbstractRunner runner)
    {
        using (runner)
        {
            var execution = runner.ExecuteAsync(_s3, _stopping);
            _runs[key] = _runs[key] with { Execution = execution };
            try
            {
                await execution;
            }
            finally
            {
                StartJobsThatFit();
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

            reports.Add(new AttemptReport(key.JobId, key.AttemptId, runner.Status, runner.Error?.Message, runner.StartedAt, runner.FinishedAt, runner.OutputResources, runner.PeakMemMb, runner.CpuAvg, runner.Reason));
        }

        return reports;
    }

    public async Task StopAsync()
    {
        foreach (var (key, run) in _runs)
        {
            if (run.Runner is null || run.Execution is null)
                continue;

            try
            {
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
        Run? run;
        lock (_startLock)
            _runs.TryRemove(key, out run);

        if (run?.Runner is null)
            return;

        if (run.Execution is null)
        {
            run.Runner.Dispose();
            return;
        }

        try
        {
            run.Runner.Cancel();
            await run.Execution;
            run.Runner.Cleanup();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[Runner] Cleanup of attempt {key.AttemptId} failed: {e.Message}");
        }
    }
}
