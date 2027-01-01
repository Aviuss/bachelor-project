using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Agent;

public static class JobEstimator
{
    private const int K = 5;
    private const int TimeoutFactor = 2;
    private const double MemoryFactor = 1.5;
    private const int DefaultTimeS = 300;
    private const int MinLimitS = 30;
    private const int MinLimitMemMb = 50;
    private const decimal MinLimitCpu = 0.1m;

    private const double StatsGrowth = 4 / 3d;

    private static string Normalized(string features) =>
        $"""
        CASE WHEN cardinality({features}) = cardinality(t.feature_means) THEN
            (SELECT array_agg((f.x - t.feature_means[f.i]) / t.feature_stds[f.i] ORDER BY f.i) FROM unnest({features}) WITH ORDINALITY AS f(x, i))::vector
        END
        """;

    public static async Task StoreFeaturesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int jobId)
    {
        var (jobTypeId, parameters) = await connection.QuerySingleAsync<(int, string)>(
            "SELECT job_type_id, params::text FROM jobs WHERE id = @jobId", new { jobId }, transaction);

        var inputs = (await connection.QueryAsync<(string Name, long? Size)>(
            """
            SELECT io.name, r.size_bytes
            FROM job_inputs ji
            JOIN job_type_io io ON io.id = ji.job_type_io_id
            JOIN resources r ON r.id = ji.resource_id
            WHERE ji.job_id = @jobId AND io.location_id = 's3'
            """,
            new { jobId }, transaction)).ToList();

        if (inputs.Any(input => input.Size is null))
            return;

        var type = JobTypes.ById[jobTypeId];
        var json = JsonElement.Parse(parameters);
        var inputSizes = inputs.GroupBy(input => input.Name).ToDictionary(group => group.Key, group => group.Sum(input => input.Size!.Value));

        await connection.ExecuteAsync(
            $"""
            UPDATE jobs SET features = @Features, feature_group = @Group,
                normalized_features = (SELECT {Normalized("@Features::float8[]")} FROM job_types t WHERE t.id = jobs.job_type_id)
            WHERE id = @jobId
            """,
            new { jobId, Features = type.Features(json, inputSizes), Group = type.Group(json) }, transaction);
    }

    private static async Task<JobEstimate> RaiseLimitsAfterFailureAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, JobEstimate limits)
    {
        var failedAttempts = await connection.QueryAsync<(int TimeoutS, int MemMb, string? FailureReason)>(
            """
            SELECT limit_s, limit_mem_mb, failure_reason::text
            FROM job_attempts
            WHERE status = 'failed' AND job_id = (SELECT job_id FROM job_attempts WHERE id = @attemptId)
            """,
            new { attemptId }, transaction);

        foreach (var attempt in failedAttempts)
        {
            if (attempt.FailureReason == "timeout")
                limits = limits with { TimeS = Math.Max(limits.TimeS, attempt.TimeoutS * 2) };

            if (attempt.FailureReason == "oom")
                limits = limits with { MemMb = Math.Max(limits.MemMb, attempt.MemMb * 2) };
        }

        return limits;
    }

    public static async Task<(JobEstimate? Expected, JobEstimate Limits)> EstimateForMachineAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, Guid machineId, int maxMachineMemMb, decimal maxMachineCpu)
    {
        var expected = await EstimateFromHistoryAsync(connection, transaction, attemptId, machineId);
        var estimate = expected
            ?? await EstimateFromJobTypeAsync(connection, transaction, attemptId)
            ?? new JobEstimate(maxMachineMemMb, maxMachineCpu, DefaultTimeS);

        int memLimitMb = Math.Max(MinLimitMemMb, (int)Math.Ceiling(estimate.MemMb * MemoryFactor));
        if (estimate.MemMb <= maxMachineMemMb)
            memLimitMb = Math.Min(memLimitMb, maxMachineMemMb);

        decimal cpuLimit = Math.Clamp(estimate.Cpu ?? maxMachineCpu, MinLimitCpu, maxMachineCpu);
        int timeoutS = Math.Max(MinLimitS, estimate.TimeS * TimeoutFactor);
        var limits = new JobEstimate(memLimitMb, cpuLimit, timeoutS);

        return (expected, await RaiseLimitsAfterFailureAsync(connection, transaction, attemptId, limits));
    }

    private static async Task<JobEstimate?> EstimateFromJobTypeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId)
    {
        var (jobTypeId, parameters) = await connection.QuerySingleAsync<(int, string)>(
            "SELECT j.job_type_id, j.params::text FROM job_attempts a JOIN jobs j ON j.id = a.job_id WHERE a.id = @attemptId",
            new { attemptId }, transaction);

        return JobTypes.ById[jobTypeId].DefaultEstimate(JsonElement.Parse(parameters));
    }

    private static async Task<JobEstimate?> EstimateFromHistoryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, Guid machineId)
    {
        int? dimensions = await connection.QuerySingleAsync<int?>(
            "SELECT cardinality(j.features) FROM job_attempts a JOIN jobs j ON j.id = a.job_id WHERE a.id = @attemptId",
            new { attemptId }, transaction);

        if (dimensions is null)
            return null;

        int? limit = dimensions == 0 ? null : K;
        var sameMachine = await NearestAsync(connection, transaction, attemptId, limit, machineId);
        var allMachines = await NearestAsync(connection, transaction, attemptId, limit, null);

        if (allMachines.Count < K || allMachines.MaxPeakMemMb is null)
            return null;

        bool knowsMachine = sameMachine.Count >= K;
        int timeS = (int)Math.Ceiling((knowsMachine ? sameMachine : allMachines).MaxSeconds!.Value);
        decimal? cpu = knowsMachine ? (decimal?)sameMachine.AvgCpuCores : null;

        return new JobEstimate(allMachines.MaxPeakMemMb.Value, cpu, timeS);
    }

    public static async Task RecomputeStatsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var typeIds = await connection.QueryAsync<int>(
            """
            SELECT j.job_type_id
            FROM jobs j
            JOIN job_types t ON t.id = j.job_type_id
            WHERE cardinality(j.features) > 0
            GROUP BY j.job_type_id, t.feature_row_count
            HAVING count(*) > t.feature_row_count * @StatsGrowth
            """,
            new { StatsGrowth }, transaction);

        foreach (int typeId in typeIds)
        {
            await connection.ExecuteAsync(
                $"""
                UPDATE job_types t
                SET feature_means = stats.means, feature_stds = stats.stds, feature_row_count = stats.n
                FROM (
                    SELECT array_agg(mean ORDER BY i) AS means, array_agg(std ORDER BY i) AS stds, max(n) AS n
                    FROM (
                        SELECT f.i, avg(f.x) AS mean, coalesce(nullif(stddev_pop(f.x), 0), 1) AS std, count(*)::int AS n
                        FROM jobs j, unnest(j.features) WITH ORDINALITY AS f(x, i)
                        WHERE j.job_type_id = @typeId
                        GROUP BY f.i
                    ) per_feature
                ) stats
                WHERE t.id = @typeId;

                UPDATE jobs j SET normalized_features = {Normalized("j.features")}
                FROM job_types t
                WHERE t.id = j.job_type_id AND j.job_type_id = @typeId;
                """,
                new { typeId }, transaction);
        }
    }

    private static Task<(int Count, double? MaxSeconds, int? MaxPeakMemMb, double? AvgCpuCores)> NearestAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, int? limit, Guid? machineId) =>
        connection.QuerySingleAsync<(int Count, double? MaxSeconds, int? MaxPeakMemMb, double? AvgCpuCores)>(
            """
            SELECT count(*)::int, max(seconds), max(peak_mem_mb), avg(cpu_avg)
            FROM (
                SELECT extract(epoch FROM a.finished_at - a.started_at)::float8 AS seconds, a.peak_mem_mb, a.cpu_avg
                FROM job_attempts mine
                JOIN jobs mj ON mj.id = mine.job_id
                JOIN jobs j ON j.job_type_id = mj.job_type_id AND j.feature_group = mj.feature_group
                JOIN job_attempts a ON a.job_id = j.id
                WHERE mine.id = @attemptId
                  AND a.status = 'succeeded'
                  AND (@machineId::uuid IS NULL OR a.machine_id = @machineId)
                  AND (cardinality(mj.features) = 0 OR (mj.normalized_features IS NOT NULL AND j.normalized_features IS NOT NULL))
                ORDER BY j.normalized_features <-> mj.normalized_features
                LIMIT @limit
            ) nearest
            """,
            new { attemptId, limit, machineId }, transaction);
}
