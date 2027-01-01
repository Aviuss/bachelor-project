using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Agent;

internal record ActiveAttemptRow(double TimeLeftS, int MemMb, decimal Cpu);

internal record AttemptRow(int AttemptId, int JobId, int JobTypeId, string ParamsJson, int LimitS, int LimitMemMb, decimal LimitCpu);

internal record ResourceRow(
    Guid ResourceId, string Direction, string Name, bool IsList, string Location, int? ProducedBy, string? Value);

public static class AssignmentQueries
{
    private const int QueueTargetS = 180;
    private const int RefillBelowS = 120;

    public static async Task<bool> FillQueueAsync(NpgsqlDataSource db, Guid machineId, IReadOnlyList<int> jobTypeIds)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var (machineMemMb, machineCpu, biggestMachineMemMb) = await connection.QuerySingleAsync<(int, decimal, int)>(
            """
            SELECT memory_capacity_mb, cpu_capacity, (SELECT max(memory_capacity_mb) FROM machines_status WHERE alive)
            FROM machines
            WHERE id = @machineId
            FOR UPDATE
            """,
            new { machineId }, transaction);

        bool isBiggestMachine = machineMemMb >= biggestMachineMemMb;

        var active = await connection.QueryAsync<ActiveAttemptRow>(
            """
            SELECT coalesce(expected_s, limit_s) - coalesce(extract(epoch FROM now() - started_at), 0)::float8 AS TimeLeftS,
                   limit_mem_mb AS MemMb,
                   limit_cpu    AS Cpu
            FROM job_attempts
            WHERE machine_id = @machineId AND status IN ('assigned', 'running')
            """,
            new { machineId }, transaction);

        double Work(double timeS, int memMb, decimal cpu) =>
            Math.Clamp(timeS, 0, QueueTargetS) * Math.Max((double)memMb / machineMemMb, (double)(cpu / machineCpu));

        double work = 0;
        foreach (var attempt in active)
            work += Work(attempt.TimeLeftS, attempt.MemMb, attempt.Cpu);

        if (work >= RefillBelowS)
            return false;

        bool added = false;
        int lastId = 0;
        while (work < QueueTargetS)
        {
            int? attemptId = await connection.QuerySingleOrDefaultAsync<int?>(
                """
                SELECT a.id FROM job_attempts a
                JOIN jobs j ON j.id = a.job_id
                WHERE a.status = 'ready' AND j.job_type_id = ANY(@jobTypeIds) AND a.id > @lastId
                ORDER BY a.id
                LIMIT 1
                FOR UPDATE OF a SKIP LOCKED
                """,
                new { lastId, jobTypeIds = jobTypeIds.ToArray() }, transaction);

            if (attemptId is null)
                break;

            lastId = attemptId.Value;
            var (expected, limits) = await JobEstimator.EstimateForMachineAsync(
                connection, transaction, lastId, machineId, machineMemMb, machineCpu);

            bool tooBig = limits.MemMb > machineMemMb;
            if (tooBig && !isBiggestMachine)
                continue;

            if (tooBig)
                limits = limits with { MemMb = machineMemMb };

            await connection.ExecuteAsync(
                """
                UPDATE job_attempts
                SET status = 'assigned', machine_id = @machineId, assigned_at = now(),
                    expected_s = @ExpectedS, expected_mem_mb = @ExpectedMemMb, expected_cpu = @ExpectedCpu,
                    limit_s = @LimitS, limit_mem_mb = @LimitMemMb, limit_cpu = @LimitCpu
                WHERE id = @attemptId
                """,
                new
                {
                    attemptId, machineId,
                    ExpectedS = expected?.TimeS,
                    ExpectedMemMb = expected?.MemMb,
                    ExpectedCpu = expected?.Cpu,
                    LimitS = limits.TimeS,
                    LimitMemMb = limits.MemMb,
                    LimitCpu = limits.Cpu,
                }, transaction);

            work += Work(expected?.TimeS ?? limits.TimeS, limits.MemMb, limits.Cpu!.Value);
            added = true;
        }

        await transaction.CommitAsync();
        return added;
    }

    public static async Task<IReadOnlyList<Assignment>> GetAssignedAsync(NpgsqlDataSource db, Guid machineId)
    {
        await using var connection = await db.OpenConnectionAsync();

        var attemptIds = await connection.QueryAsync<int>(
            "SELECT id FROM job_attempts WHERE machine_id = @machineId AND status = 'assigned' ORDER BY id",
            new { machineId });

        var assignments = new List<Assignment>();
        foreach (int attemptId in attemptIds)
            assignments.Add(await GetAssignmentAsync(connection, attemptId));

        return assignments;
    }

    private static async Task<Assignment> GetAssignmentAsync(NpgsqlConnection connection, int attemptId)
    {
        var attempt = await connection.QuerySingleAsync<AttemptRow>(
            """
            SELECT a.id            AS AttemptId,
                   a.job_id        AS JobId,
                   j.job_type_id   AS JobTypeId,
                   j.params::text  AS ParamsJson,
                   a.limit_s       AS LimitS,
                   a.limit_mem_mb  AS LimitMemMb,
                   a.limit_cpu     AS LimitCpu
            FROM job_attempts a
            JOIN jobs j ON j.id = a.job_id
            WHERE a.id = @attemptId
            """,
            new { attemptId });

        var resources = await connection.QueryAsync<ResourceRow>(
            """
            SELECT r.id                    AS ResourceId,
                   'in'                    AS Direction,
                   io.name                 AS Name,
                   io.is_list              AS IsList,
                   io.location_id::text    AS Location,
                   r.produced_by           AS ProducedBy,
                   v.value::text           AS Value
            FROM job_inputs ji
            JOIN job_type_io io ON io.id = ji.job_type_io_id
            JOIN resources r ON r.id = ji.resource_id
            LEFT JOIN resource_jsonb v ON v.id = r.id
            WHERE ji.job_id = @JobId AND io.direction = 'in'

            UNION ALL

            SELECT r.id, 'out', io.name, false, io.location_id::text, NULL::int, NULL::text
            FROM resources r
            JOIN job_type_io io ON io.id = r.producer_io_id
            WHERE r.producer_job_id = @JobId AND io.direction = 'out'
            """,
            new { attempt.JobId });

        return new Assignment(attempt.JobId, attempt.AttemptId, attempt.JobTypeId, attempt.ParamsJson, attempt.LimitS, attempt.LimitMemMb, attempt.LimitCpu,
            resources.Select(ToResource).ToList());
    }

    private static Resource ToResource(ResourceRow row)
    {
        var direction = row.Direction == "in" ? ResourceDirection.Input : ResourceDirection.Output;

        return row.Location switch
        {
            "s3" => new S3Resource(row.ResourceId, direction, row.Name, row.IsList, row.ProducedBy),
            "db" => new DbResource(row.ResourceId, direction, row.Name, row.IsList,
                JsonSerializer.Deserialize<JsonElement>(row.Value is null ? "{}" : $$"""{"value":{{row.Value}}}""")),
            _ => throw new InvalidOperationException($"Unknown resource location '{row.Location}'."),
        };
    }
}
