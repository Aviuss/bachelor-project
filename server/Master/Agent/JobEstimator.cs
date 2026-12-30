using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Agent;

public static class JobEstimator
{
    private const int K = 5;
    private const double TimeoutFactor = 2;
    private const double MemoryFactor = 1.5;
    private const int MinTimeoutS = 30;
    private const int MinMemMb = 64;
    private const double MinCpu = 0.1;

    private const double StatsGrowth = 4 / 3d;

    private static string Normalized(string features) =>
        $"""
        CASE WHEN cardinality({features}) = cardinality(t.feature_means) THEN
            (SELECT array_agg((f.x - t.feature_means[f.i]) / t.feature_stds[f.i] ORDER BY f.i) FROM unnest({features}) WITH ORDINALITY AS f(x, i))::vector
        END
        """;

    public static async Task<JobEstimate> EstimateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int jobId)
    {
        var (jobTypeId, parameters) = await connection.QuerySingleAsync<(int, string)>(
            "SELECT job_type_id, params::text FROM jobs WHERE id = @jobId", new { jobId }, transaction);

        return JobTypes.ById[jobTypeId].Estimate(JsonElement.Parse(parameters));
    }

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

    private static async Task<bool> RaiseLimitsAfterFailureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId)
    {
        var attempts = (await connection.QueryAsync<(int TimeoutS, int MemMb, decimal Cpu, string? FailureReason)>(
            """
            SELECT timeout_s, mem_mb, cpu, failure_reason::text
            FROM job_attempts
            WHERE job_id = (SELECT job_id FROM job_attempts WHERE id = @attemptId)
            """,
            new { attemptId }, transaction)).ToList();

        if (!attempts.Any(attempt => attempt.FailureReason is "timeout" or "oom"))
            return false;

        int timeoutS = attempts.Max(attempt => attempt.FailureReason == "timeout" ? attempt.TimeoutS * 2 : attempt.TimeoutS);
        int memMb = attempts.Max(attempt => attempt.FailureReason == "oom" ? attempt.MemMb * 2 : attempt.MemMb);
        decimal cpu = attempts.Max(attempt => attempt.Cpu);

        await connection.ExecuteAsync(
            "UPDATE job_attempts SET timeout_s = @timeoutS, mem_mb = @memMb, cpu = @cpu WHERE id = @attemptId",
            new { attemptId, timeoutS, memMb, cpu }, transaction);

        return true;
    }

    public static async Task EstimateForMachineAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, Guid machineId)
    {
        if (await RaiseLimitsAfterFailureAsync(connection, transaction, attemptId))
            return;

        int? dimensions = await connection.QuerySingleAsync<int?>(
            "SELECT cardinality(j.features) FROM job_attempts a JOIN jobs j ON j.id = a.job_id WHERE a.id = @attemptId",
            new { attemptId }, transaction);

        if (dimensions is null)
            return;

        int? limit = dimensions == 0 ? null : K;
        var sameMachine = await NearestAsync(connection, transaction, attemptId, limit, machineId, withMemory: false);
        var time = sameMachine.Count >= K ? sameMachine : await NearestAsync(connection, transaction, attemptId, limit, null, withMemory: false);
        var memoryAndCpu = await NearestAsync(connection, transaction, attemptId, limit, null, withMemory: true);

        await connection.ExecuteAsync(
            "UPDATE job_attempts SET timeout_s = COALESCE(@TimeoutS, timeout_s), mem_mb = COALESCE(@MemMb, mem_mb), cpu = COALESCE(@Cpu, cpu) WHERE id = @attemptId",
            new
            {
                attemptId,
                TimeoutS = time.Count < K ? (int?)null : Math.Max(MinTimeoutS, (int)Math.Ceiling(time.MaxSeconds!.Value * TimeoutFactor)),
                MemMb = memoryAndCpu.Count < K ? (int?)null : Math.Max(MinMemMb, (int)Math.Ceiling(memoryAndCpu.MaxPeakMemMb!.Value * MemoryFactor)),
                Cpu = memoryAndCpu.Count < K || memoryAndCpu.AvgCpuCores is null ? (double?)null : Math.Max(MinCpu, memoryAndCpu.AvgCpuCores.Value),
            },
            transaction);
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
        NpgsqlConnection connection, NpgsqlTransaction transaction, int attemptId, int? limit, Guid? machineId, bool withMemory) =>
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
                  AND (NOT @withMemory OR a.peak_mem_mb IS NOT NULL)
                  AND (cardinality(mj.features) = 0 OR (mj.normalized_features IS NOT NULL AND j.normalized_features IS NOT NULL))
                ORDER BY j.normalized_features <-> mj.normalized_features
                LIMIT @limit
            ) nearest
            """,
            new { attemptId, limit, machineId, withMemory }, transaction);
}
