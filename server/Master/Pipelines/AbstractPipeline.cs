using Master.Agent;
using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Pipelines;

public abstract class AbstractPipeline
{
    private readonly List<UploadSlot> _uploads = [];
    private readonly List<(string Name, Job Job)> _jobs = [];

    public abstract string Version { get; }

    protected abstract void Build(JsonElement parameters);

    public async Task<PipelineCreated> InstantiateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int pipelineTypeId, string? email, JsonElement parameters)
    {
        Build(parameters);

        var requestId = await connection.QuerySingleAsync<Guid>(
            "INSERT INTO requests (pipeline_type_id, version, email) VALUES (@pipelineTypeId, @Version, @email) RETURNING id",
            new { pipelineTypeId, Version, email }, transaction);

        await connection.ExecuteAsync(
            "INSERT INTO resources (id) VALUES (@ResourceId)",
            _uploads.Select(upload => new { upload.ResourceId }), transaction);

        var jobIds = new List<int>();
        foreach (var (name, job) in _jobs)
            jobIds.Add(await InsertJobAsync(connection, transaction, requestId, name, job));

        await JobReadiness.UpdateAsync(connection, transaction, jobIds);

        return new PipelineCreated(requestId, _uploads);
    }

    protected S3Output Upload(string name)
    {
        var upload = new S3Output(name);
        _uploads.Add(new UploadSlot(name, upload.ResourceId));
        return upload;
    }

    protected T Add<T>(string name, T job) where T : Job
    {
        _jobs.Add((name, job));
        return job;
    }

    private static async Task<int> InsertJobAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid requestId, string name, Job job)
    {
        var inputs = job.Ports.OfType<InputPort>().ToList();
        foreach (var input in inputs)
        {
            if (input.Sources.Count == 0)
                throw new InvalidOperationException($"Input '{input.Name}' of job '{name}' is not linked.");
        }

        int jobId = await connection.QuerySingleAsync<int>(
            """
            INSERT INTO jobs (request_id, name, job_type_id, params)
            VALUES (@requestId, @name, @TypeId, @Params::jsonb)
            RETURNING id
            """,
            new { requestId, name, job.TypeId, Params = job.Params.GetRawText() }, transaction);

        await connection.ExecuteAsync(
            """
            INSERT INTO resources (id, producer_job_id, producer_io_id)
            SELECT @ResourceId, @jobId, id FROM job_type_io
            WHERE job_type_id = @TypeId AND direction = 'out' AND name = @Name
            """,
            job.Ports.OfType<OutputPort>().Select(output => new { output.ResourceId, jobId, job.TypeId, output.Name }),
            transaction);

        await connection.ExecuteAsync(
            """
            INSERT INTO job_inputs (job_id, job_type_io_id, resource_id)
            SELECT @jobId, id, @ResourceId FROM job_type_io
            WHERE job_type_id = @TypeId AND direction = 'in' AND name = @Name
            """,
            inputs.SelectMany(input => input.Sources.Select(source => new { jobId, source.ResourceId, job.TypeId, input.Name })),
            transaction);

        return jobId;
    }
}
