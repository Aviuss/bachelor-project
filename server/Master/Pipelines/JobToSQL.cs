using Dapper;
using Npgsql;
using Shared.Contracts;

namespace Master.Pipelines;

public static class JobToSQL
{
    public static async Task RunAsync(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await connection.ExecuteAsync(
            "INSERT INTO pipeline_types (name) VALUES (@name) ON CONFLICT (name) DO NOTHING",
            PipelineFactory.PipelineDefinitions.Keys.Select(name => new { name }), transaction);

        await connection.ExecuteAsync(
            "INSERT INTO job_types (id, name) VALUES (@TypeId, @TypeName) ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name",
            JobTypes.All.Select(type => new { type.TypeId, type.TypeName }), transaction);

        await connection.ExecuteAsync(
            """
            INSERT INTO job_type_io (job_type_id, direction, name, location_id, is_list)
            VALUES (@TypeId, @Direction::io_direction, @Name, @Location::resource_location, @IsList)
            ON CONFLICT (job_type_id, direction, name) DO UPDATE
            SET location_id = EXCLUDED.location_id, is_list = EXCLUDED.is_list
            """,
            JobTypes.All.SelectMany(type => type.Ports.Select(port => new
            {
                type.TypeId,
                Direction = port is InputPort ? "in" : "out",
                port.Name,
                Location = port.Location.ToString().ToLowerInvariant(),
                IsList = port is InputPort { IsList: true },
            })),
            transaction);

        await transaction.CommitAsync();
    }
}
