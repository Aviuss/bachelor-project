using Dapper;
using Npgsql;

namespace Master.Agent;

public static class JobTimeout
{
    private const string Expired =
        "(status = 'running' AND started_at + make_interval(secs => limit_s) + interval '60 seconds' < now())";

    private const string AgentSilent =
        "(status = 'assigned' AND machine_id IN (SELECT id FROM machines WHERE last_seen_at < now() - interval '2 minutes'))";

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) {
        var expiredJobIds = (await connection.QueryAsync<int>(
            $"SELECT DISTINCT job_id FROM job_attempts WHERE {Expired} OR {AgentSilent} ORDER BY job_id",
            transaction: transaction)).ToArray();

        foreach (int jobId in expiredJobIds)
            await JobAttemptsLock.AcquireAsync(connection, transaction, jobId);

        var failedJobIds = await connection.QueryAsync<int>(
            $"""
            UPDATE job_attempts
            SET status = 'failed',
                error = CASE WHEN status = 'running' THEN 'timed out after ' || limit_s || 's'
                             ELSE 'agent stopped responding before the job started' END,
                failure_reason = CASE WHEN status = 'running' THEN 'timeout'::failure_reason
                                      ELSE 'shutdown'::failure_reason END,
                finished_at = now()
            WHERE job_id = ANY(@expiredJobIds) AND ({Expired} OR {AgentSilent})
            RETURNING job_id;
            """,
            new { expiredJobIds }, transaction);

        await JobReadiness.UpdateAsync(connection, transaction, failedJobIds);
    }
}
