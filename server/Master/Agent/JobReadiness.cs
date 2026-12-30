using Dapper;
using Npgsql;

namespace Master.Agent;

public static class JobReadiness
{
    private const int MaxAttempts = 3;

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<int> jobIds) {
        foreach (int jobId in jobIds.Distinct().Order())
        {
            await JobAttemptsLock.AcquireAsync(connection, transaction, jobId);

            var estimate = await JobEstimator.EstimateAsync(connection, transaction, jobId);

            int created = await connection.ExecuteAsync(
                """
                INSERT INTO job_attempts (job_id, status, mem_mb, cpu, timeout_s)
                SELECT job.id, 'ready'::attempt_status, @MemMb, @Cpu, @TimeoutS
                FROM jobs AS job
                WHERE job.id = @jobId
                  AND job.id NOT IN (SELECT job_id FROM job_attempts WHERE status <> 'failed')
                  AND (SELECT COUNT(*) FROM job_attempts WHERE job_id = job.id AND status = 'failed' AND failure_reason IS DISTINCT FROM 'shutdown') < @MaxAttempts
                  AND 'available' = ALL (
                      SELECT resource.status
                      FROM job_inputs AS link
                      JOIN resources AS resource ON resource.id = link.resource_id
                      WHERE link.job_id = job.id);
                """,
                new { jobId, estimate.MemMb, estimate.Cpu, estimate.TimeoutS, MaxAttempts },
                transaction);

            if (created == 1)
                await JobEstimator.StoreFeaturesAsync(connection, transaction, jobId);
        }
    }
}
