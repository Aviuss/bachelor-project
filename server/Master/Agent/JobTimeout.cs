using Dapper;
using Npgsql;

namespace Master.Agent;

public static class JobTimeout
{
    private const string Expired =
        "status IN ('assigned', 'running') AND assigned_at + make_interval(secs => timeout_s) + interval '60 seconds' < now()";

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) {
        var expiredJobIds = (await connection.QueryAsync<int>(
            $"SELECT DISTINCT job_id FROM job_attempts WHERE {Expired} ORDER BY job_id",
            transaction: transaction)).ToArray();

        foreach (int jobId in expiredJobIds)
            await JobAttemptsLock.AcquireAsync(connection, transaction, jobId);

        var timedOutJobIds = await connection.QueryAsync<int>(
            $"""
            UPDATE job_attempts
            SET status = 'failed',
                error = 'timed out after ' || timeout_s || 's',
                finished_at = now()
            WHERE job_id = ANY(@expiredJobIds) AND {Expired}
            RETURNING job_id;
            """,
            new { expiredJobIds }, transaction);

        await JobReadiness.UpdateAsync(connection, transaction, timedOutJobIds);
    }
}
