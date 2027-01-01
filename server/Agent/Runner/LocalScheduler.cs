using Shared.Contracts;

namespace Agent.Runner;

internal static class LocalScheduler
{
    public static JobManager.Run? PickNext(
        IReadOnlyList<JobManager.Run> waiting, IReadOnlyList<JobManager.Run> running, long machineMemMb, decimal machineCpu)
    {
        if (waiting.Count == 0)
            return null;

        long freeMemMb = machineMemMb;
        decimal freeCpu = machineCpu;
        foreach (var run in running)
        {
            freeMemMb -= run.Assignment.LimitMemMb;
            freeCpu -= run.Assignment.LimitCpu;
        }

        double Share(Assignment job) =>
            Math.Max((double)job.LimitMemMb / machineMemMb, (double)(job.LimitCpu / machineCpu));

        long oldestBatch = waiting.Min(run => run.BatchNo);
        var biggestFirst = waiting
            .Where(run => run.BatchNo == oldestBatch)
            .OrderByDescending(run => Share(run.Assignment));

        bool isMachineEmpty = running.Count == 0;
        foreach (var run in biggestFirst)
        {
            bool fits = run.Assignment.LimitMemMb <= freeMemMb && run.Assignment.LimitCpu <= freeCpu;
            if (fits || isMachineEmpty)
                return run;
        }

        return null;
    }
}
