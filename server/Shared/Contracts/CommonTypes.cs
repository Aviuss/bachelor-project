using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shared.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ResourceDirection>))]
public enum ResourceDirection
{
    Input,
    Output
}

[JsonConverter(typeof(JsonStringEnumConverter<ResourceLocation>))]
public enum ResourceLocation
{
    S3,
    DB
}


[JsonPolymorphic(TypeDiscriminatorPropertyName = "location")]
[JsonDerivedType(typeof(S3Resource), "S3")]
[JsonDerivedType(typeof(DbResource), "DB")]
public abstract record Resource(Guid ResourceId, ResourceDirection Direction, string Name, bool IsList);

public record S3Resource(Guid ResourceId, ResourceDirection Direction, string Name, bool IsList, int? ProducedBy)
    : Resource(ResourceId, Direction, Name, IsList)
{
    public string GetKey(int? attemptId = null) => (Direction, ProducedBy, attemptId) switch
    {
        (ResourceDirection.Input, int producer, null) => $"{ResourceId}/{producer}",
        (ResourceDirection.Input, null, null) => $"{ResourceId}/upload",
        (ResourceDirection.Output, null, int attempt) => $"{ResourceId}/{attempt}",
        _ => throw new ArgumentException(
            $"Invalid key request for {Direction} resource '{Name}' (producedBy={ProducedBy}, attemptId={attemptId}).",
            nameof(attemptId)),
    };
}

public record DbResource(Guid ResourceId, ResourceDirection Direction, string Name, bool IsList, JsonElement Value)
    : Resource(ResourceId, Direction, Name, IsList)
{
    public JsonElement GetJson() => Get();
    public int GetInt() => Get().GetInt32();
    public float GetFloat() => Get().GetSingle();
    public double GetDouble() => Get().GetDouble();
    public bool GetBool() => Get().GetBoolean();

    private JsonElement Get()
    {
        if (Value.ValueKind != JsonValueKind.Object || !Value.TryGetProperty("value", out var value))
            throw new InvalidOperationException($"Resource '{Name}' has no value.");

        return value;
    }
}


[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus
{
    Ready,
    Assigned,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

[JsonConverter(typeof(JsonStringEnumConverter<FailureReason>))]
public enum FailureReason
{
    Timeout,
    Oom,
    Error,
    Shutdown,
    Crash
}

public record Assignment(int JobId, int AttemptId, int JobTypeId, string ParamsJson, int LimitS, int LimitMemMb, decimal LimitCpu, IReadOnlyCollection<Resource> Resources);

public record AttemptReport(int JobId, int AttemptId, RunStatus Status, string? Error, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, IReadOnlyList<Resource> Outputs, int? PeakMemMb = null, double? CpuAvg = null, FailureReason? FailureReason = null);

public record HeartbeatRequest(IReadOnlyList<AttemptReport> Reports, IReadOnlyList<int>? JobTypeIds = null, bool ShuttingDown = false, long? MaxMemoryMegaBytes = null, double? MaxCpuCores = null);

public record AttemptKey(int JobId, int AttemptId);

public record HeartbeatResponse(IReadOnlyList<Assignment> Assignments, IReadOnlyList<AttemptKey> Closed);
