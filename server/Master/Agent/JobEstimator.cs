namespace Master.Agent;

public record JobEstimate(int MemMb, decimal Cpu, int TimeoutS);

public static class JobEstimator
{
    public static JobEstimate Estimate(int jobId) => new(MemMb: 1024, Cpu: 1.0m, TimeoutS: 3600);
}
