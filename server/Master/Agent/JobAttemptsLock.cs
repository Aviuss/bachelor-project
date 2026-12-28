using Dapper;
using Npgsql;

namespace Master.Agent;

public static class JobAttemptsLock
{
    public static Task AcquireAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int jobId) =>
        connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext('job_attempts'), @jobId)", new { jobId }, transaction);
}
