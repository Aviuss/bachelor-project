using System.Text.Json.Serialization;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Pipelines;

[JsonConverter(typeof(JsonStringEnumConverter<JobStatus>))]
internal enum JobStatus { Waiting, Queued, Running, Succeeded, Failed, Skipped }

internal record RequestRow(string PipelineType, string Version, DateTime CreatedAt, DateTime? StartedAt);

internal record UploadRow(Guid ResourceId, string Status, string? FileName, long? SizeBytes);

internal record JobRow(
    int Id, string Name, string Type, JobStatus Status, int Progress, int Attempts,
    DateTime? StartedAt, DateTime? FinishedAt, int? ExpectedSeconds, FailureReason? FailureReason);

internal record JobResourceRow(int JobId, Guid ResourceId, ResourceDirection Direction, string Name);

public static class RequestStatusService
{
    public static async Task<IResult> GetAsync(Guid requestId, NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();

        var request = await connection.QuerySingleOrDefaultAsync<RequestRow>(
            """
            SELECT t.name            AS PipelineType,
                   r.version         AS Version,
                   r.created_at      AS CreatedAt,
                   min(a.started_at) AS StartedAt
            FROM requests r
            JOIN pipeline_types t ON t.id = r.pipeline_type_id
            LEFT JOIN jobs j ON j.request_id = r.id
            LEFT JOIN job_attempts a ON a.job_id = j.id
            WHERE r.id = @requestId
            GROUP BY r.id, t.name
            """,
            new { requestId });

        if (request is null)
            return Results.NotFound(new { error = $"There is no request {requestId}." });

        var uploads = (await connection.QueryAsync<UploadRow>(
            """
            SELECT DISTINCT r.id AS ResourceId, initcap(r.status::text) AS Status, r.original_name AS FileName, r.size_bytes AS SizeBytes
            FROM jobs j
            JOIN job_inputs ji ON ji.job_id = j.id
            JOIN resources r ON r.id = ji.resource_id
            WHERE j.request_id = @requestId AND r.producer_job_id IS NULL
            """,
            new { requestId })).ToList();

        var jobs = (await connection.QueryAsync<JobRow>(
            """
            SELECT j.id   AS Id,
                   j.name AS Name,
                   t.name AS Type,
                   CASE WHEN a.status IN ('ready', 'assigned') THEN 'queued' ELSE coalesce(a.status::text, 'waiting') END AS Status,
                   CASE WHEN a.status IN ('succeeded', 'failed') THEN 100 ELSE coalesce(a.progress, 0) END AS Progress,
                   (SELECT count(*) FROM job_attempts WHERE job_id = j.id)::int AS Attempts,
                   a.started_at           AS StartedAt,
                   a.finished_at          AS FinishedAt,
                   a.expected_s           AS ExpectedSeconds,
                   a.failure_reason::text AS FailureReason
            FROM jobs j
            JOIN job_types t ON t.id = j.job_type_id
            LEFT JOIN LATERAL (
                SELECT * FROM job_attempts
                WHERE job_id = j.id
                ORDER BY status = 'succeeded' DESC, id DESC
                LIMIT 1
            ) a ON true
            WHERE j.request_id = @requestId
            ORDER BY j.id
            """,
            new { requestId })).ToList();

        var resources = (await connection.QueryAsync<JobResourceRow>(
            """
            SELECT ji.job_id AS JobId, ji.resource_id AS ResourceId, 'input' AS Direction, io.name AS Name
            FROM jobs j
            JOIN job_inputs ji ON ji.job_id = j.id
            JOIN job_type_io io ON io.id = ji.job_type_io_id
            WHERE j.request_id = @requestId

            UNION ALL

            SELECT r.producer_job_id, r.id, 'output', io.name
            FROM jobs j
            JOIN resources r ON r.producer_job_id = j.id
            JOIN job_type_io io ON io.id = r.producer_io_id
            WHERE j.request_id = @requestId
            """,
            new { requestId })).ToLookup(resource => resource.JobId);

        bool uploading = uploads.Any(upload => upload.Status == "Pending");
        bool finished = !uploading && !jobs.Any(job => job.Status is JobStatus.Queued or JobStatus.Running);

        if (finished)
            jobs = jobs.Select(job => job.Status == JobStatus.Waiting ? job with { Status = JobStatus.Skipped, Progress = 100 } : job).ToList();

        return Results.Ok(new
        {
            requestId,
            request.PipelineType,
            request.Version,
            request.CreatedAt,
            request.StartedAt,
            FinishedAt = finished ? jobs.Max(job => job.FinishedAt) : null,
            Status = uploading ? "WaitingForUpload"
                : !finished ? "Running"
                : jobs.All(job => job.Status == JobStatus.Succeeded) ? "Succeeded"
                : "FinishedWithFailures",
            Progress = (int)jobs.Average(job => job.Progress),
            JobCounts = Enum.GetValues<JobStatus>().ToDictionary(
                status => status.ToString().ToLowerInvariant(), status => jobs.Count(job => job.Status == status)),
            uploads,
            Jobs = jobs.Select(job => new
            {
                job.Name, job.Type, job.Status, job.Progress, job.Attempts,
                job.StartedAt, job.FinishedAt, job.ExpectedSeconds, job.FailureReason,
                Resources = resources[job.Id].Select(resource => new { resource.ResourceId, resource.Direction, resource.Name }),
            }),
        });
    }
}
