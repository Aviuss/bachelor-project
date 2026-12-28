using System.Text.Json;
using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Agent;

public static class JobEstimator
{
    public static async Task<JobEstimate> EstimateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int jobId)
    {
        var (jobTypeId, parameters) = await connection.QuerySingleAsync<(int, string)>(
            "SELECT job_type_id, params::text FROM jobs WHERE id = @jobId", new { jobId }, transaction);

        return JobTypes.ById[jobTypeId].Estimate(JsonElement.Parse(parameters));
    }
}
