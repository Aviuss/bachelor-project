using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Agent;

internal record ActiveAttemptRow(int AttemptId, string Status);

internal record AttemptRow(int AttemptId, int JobId, int JobTypeId, string ParamsJson, int TimeoutS, int MemMb);

internal record ResourceRow(
    Guid ResourceId, string Direction, string Name, bool IsList, string Location, int? ProducedBy, string? Value);

public static class AssignmentQueries
{
    public static async Task<IReadOnlyList<Assignment>> FindAsync(NpgsqlDataSource db, Guid machineId, IReadOnlyList<int> jobTypeIds)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await connection.ExecuteAsync(
            "SELECT 1 FROM machines WHERE id = @machineId FOR UPDATE",
            new { machineId }, transaction);

        var active = await connection.QueryFirstOrDefaultAsync<ActiveAttemptRow>(
            """
            SELECT id AS AttemptId, status::text AS Status
            FROM job_attempts
            WHERE machine_id = @machineId AND status IN ('assigned', 'running')
            ORDER BY id
            LIMIT 1
            """,
            new { machineId }, transaction);

        if (active?.Status == "running")
            return [];

        int? attemptId = active?.AttemptId ?? await connection.QuerySingleOrDefaultAsync<int?>(
            """
            WITH picked AS (
                SELECT a.id FROM job_attempts a
                JOIN jobs j ON j.id = a.job_id
                WHERE a.status = 'ready' AND j.job_type_id = ANY(@jobTypeIds)
                ORDER BY a.id
                LIMIT 1
                FOR UPDATE OF a SKIP LOCKED
            )
            UPDATE job_attempts a
            SET status = 'assigned', machine_id = @machineId, assigned_at = now()
            FROM picked WHERE a.id = picked.id
            RETURNING a.id
            """,
            new { machineId, jobTypeIds = jobTypeIds.ToArray() }, transaction);

        if (attemptId is null)
            return [];

        await JobEstimator.EstimateForMachineAsync(connection, transaction, attemptId.Value, machineId);

        var attempt = await connection.QuerySingleAsync<AttemptRow>(
            """
            SELECT a.id            AS AttemptId,
                   a.job_id        AS JobId,
                   j.job_type_id   AS JobTypeId,
                   j.params::text  AS ParamsJson,
                   a.limit_s       AS TimeoutS,
                   a.limit_mem_mb  AS MemMb
            FROM job_attempts a
            JOIN jobs j ON j.id = a.job_id
            WHERE a.id = @attemptId
            """,
            new { attemptId }, transaction);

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
            new { attempt.JobId }, transaction);

        await transaction.CommitAsync();

        return [new Assignment(attempt.JobId, attempt.AttemptId, attempt.JobTypeId, attempt.ParamsJson, attempt.TimeoutS, attempt.MemMb,
            resources.Select(ToResource).ToList())];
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
