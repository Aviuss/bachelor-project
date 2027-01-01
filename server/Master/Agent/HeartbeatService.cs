using Dapper;
using Npgsql;
using Shared;
using Shared.Contracts;

namespace Master.Agent;

public static class HeartbeatService
{
    private static readonly TimeSpan LongPollTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan LongPollCheckInterval = TimeSpan.FromSeconds(2);

    public static async Task<HeartbeatResponse> HeartbeatAsync(
        HttpContext http, HeartbeatRequest? request, NpgsqlDataSource db, S3manager s3)
    {
        var machineId = (Guid)http.Items[MachineAuthFilter.MachineIdKey]!;

        await using (var connection = db.CreateConnection())
        {
            await connection.ExecuteAsync(
                """
                UPDATE machines
                SET last_seen_at = now(),
                    memory_capacity_mb = COALESCE(@MaxMemoryMegaBytes, memory_capacity_mb),
                    cpu_capacity = COALESCE(@MaxCpuCores, cpu_capacity)
                WHERE id = @machineId
                """,
                new { machineId, request?.MaxMemoryMegaBytes, request?.MaxCpuCores });
        }

        var closed = new List<AttemptKey>();
        foreach (var report in request?.Reports ?? [])
        {
            var processedReport = await AttemptReports.ProcessAsync(db, s3, machineId, report);
            if (processedReport == AttemptReports.ProcessResponse.CLOSE)
                closed.Add(new AttemptKey(report.JobId, report.AttemptId));
        }

        if (request?.ShuttingDown == true)
            return new HeartbeatResponse([], []);

        var jobTypeIds = request?.JobTypeIds ?? [];
        int added = await AssignmentQueries.FillQueueAsync(db, machineId, jobTypeIds);
        for (var waited = TimeSpan.Zero;
             added == 0 && closed.Count == 0 && waited < LongPollTimeout;
             waited += LongPollCheckInterval)
        {
            await Task.Delay(LongPollCheckInterval, http.RequestAborted);
            added = await AssignmentQueries.FillQueueAsync(db, machineId, jobTypeIds);
        }

        return new HeartbeatResponse(await AssignmentQueries.GetAssignedAsync(db, machineId), closed);
    }
}
