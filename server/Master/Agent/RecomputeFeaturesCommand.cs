using Dapper;
using Npgsql;

namespace Master.Agent;

public static class RecomputeFeaturesCommand
{
    public static async Task RunAsync(string connectionString)
    {
        await using var db = NpgsqlDataSource.Create(connectionString);
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var jobIds = (await connection.QueryAsync<int>(
            "SELECT id FROM jobs WHERE features IS NOT NULL ORDER BY id", transaction: transaction)).ToList();

        foreach (int jobId in jobIds)
            await JobEstimator.StoreFeaturesAsync(connection, transaction, jobId);

        await connection.ExecuteAsync("UPDATE job_types SET feature_row_count = 0", transaction: transaction);
        await JobEstimator.RecomputeStatsAsync(connection, transaction);

        await transaction.CommitAsync();

        Console.WriteLine($"Recomputed features of {jobIds.Count} jobs.");
    }
}
