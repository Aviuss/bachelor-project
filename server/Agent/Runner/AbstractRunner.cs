using System;
using System.Text.Json;
using Shared;
using Shared.Contracts;

namespace Agent.Runner;

public abstract class AbstractRunner : IDisposable
{
    public RunStatus Status { get; private set; } = RunStatus.Assigned;
    public bool IsFinished => Status is RunStatus.Succeeded or RunStatus.Failed or RunStatus.Cancelled;

    private readonly CancellationTokenSource _cancellation = new();

    public void Cancel() => _cancellation.Cancel();
    public Exception? Error { get; private set; }
    public FailureReason? Reason { get; protected set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public int? PeakMemMb { get; protected set; }
    public double? CpuAvg { get; protected set; }

    protected int JobId { get; }
    protected int AttemptId { get; }
    protected int JobTypeId { get; }
    protected string ParamsJson { get; }
    protected int MemMb { get; }
    protected IReadOnlyCollection<Resource> InputResources { get; }

    private readonly List<Resource> _outputResources;
    public IReadOnlyList<Resource> OutputResources => _outputResources;

    protected string? InputPath { get; private set; }
    protected string? OutputPath { get; private set; }

    protected AbstractRunner(Assignment assignment)
    {
        JobId = assignment.JobId;
        AttemptId = assignment.AttemptId;
        JobTypeId = assignment.JobTypeId;
        ParamsJson = assignment.ParamsJson;
        MemMb = assignment.LimitMemMb;
        Timeout = TimeSpan.FromSeconds(assignment.LimitS);

        var byDir = assignment.Resources.ToLookup(r => r.Direction);
        InputResources = byDir[ResourceDirection.Input].ToList();
        _outputResources = byDir[ResourceDirection.Output].ToList();
    }

    internal string WorkDir { get; set; } = null!;
    internal long MaxMemoryMegaBytes { get; set; }

    private string JobFolder => Path.Combine(WorkDir, JobId.ToString());
    private string AttemptFolder => Path.Combine(JobFolder, AttemptId.ToString());

    private void PrepareFolders()
    {
        string inputFolder = Path.Combine(AttemptFolder, "input");
        string outputFolder = Path.Combine(AttemptFolder, "output");

        Directory.CreateDirectory(inputFolder);
        Directory.CreateDirectory(outputFolder);

        InputPath = inputFolder;
        OutputPath = outputFolder;

        File.WriteAllText(Path.Combine(inputFolder, "config.json"), ParamsJson);
    }


    protected virtual bool UseFilesForDbResources => true;
    private TimeSpan Timeout { get; }

    protected virtual Task PreRun(CancellationToken cancellationToken) => Task.CompletedTask;
    protected abstract Task Run(CancellationToken cancellationToken);
    protected virtual Task PostRun(CancellationToken cancellationToken) => Task.CompletedTask;

    protected static string FileName(Resource resource) {
        string format = resource is DbResource ? ".txt" : "";

        string name = resource.IsList
            ? Path.Combine(resource.Name, resource.ResourceId.ToString())
            : resource.Name;

        return name + format;
    }

    private static string ToFileContent(DbResource resource) => resource.GetJson().GetRawText();

    private async Task DownloadResource(Resource resource, S3manager s3, string inputPath, CancellationToken cancellationToken)
    {
        string fileName = FileName(resource);

        if (resource.IsList)
            Directory.CreateDirectory(Path.Combine(inputPath, resource.Name));

        switch (resource)
        {
            case S3Resource s3Resource:
                await s3.DownloadResource(s3Resource.GetKey(), inputPath, fileName, cancellationToken);
                break;
            case DbResource db when UseFilesForDbResources:
                await File.WriteAllTextAsync(Path.Combine(inputPath, fileName), ToFileContent(db), cancellationToken);
                break;
        }
    }

    private async Task PrepareInputs(S3manager s3, CancellationToken cancellationToken)
    {
        PrepareFolders();
        await Task.WhenAll(InputResources.Select(r => DownloadResource(r, s3, InputPath!, cancellationToken)));
    }

    protected void SetOutputValue<T>(string name, T value)
    {
        int index = _outputResources.FindIndex(r => r is DbResource && r.Name == name);
        if (index < 0)
            throw new ArgumentException($"There is no DB output named '{name}'.", nameof(name));

        var resource = (DbResource)_outputResources[index];
        _outputResources[index] = resource with { Value = JsonSerializer.SerializeToElement(new { value }) };
    }

    private async Task UploadOutputs(S3manager s3, CancellationToken cancellationToken)
    {
        await CollectDbOutputs(OutputPath!, cancellationToken);
        await Task.WhenAll(_outputResources.OfType<S3Resource>().Select(r => UploadResource(r, s3, OutputPath!, AttemptId, cancellationToken)));
    }

    private async Task CollectDbOutputs(string outputPath, CancellationToken cancellationToken)
    {
        for (int i = 0; i < _outputResources.Count; i++)
        {
            var resource = _outputResources[i];

            if (resource is DbResource)
            {
                var dbResource = (DbResource)resource;

                if (UseFilesForDbResources)
                    _outputResources[i] = await ReadDbOutput(dbResource, outputPath, cancellationToken);
                else
                {
                    bool hasValue = dbResource.Value.ValueKind == JsonValueKind.Object
                                    && dbResource.Value.TryGetProperty("value", out _);

                    if (!hasValue)
                        throw new InvalidOperationException($"Output resource '{dbResource.Name}' has no value.");
                }
            }
        }
    }

    private static async Task<DbResource> ReadDbOutput(DbResource resource, string outputPath, CancellationToken cancellationToken)
    {
        string fileName = FileName(resource);
        string filePath = Path.Combine(outputPath, fileName);

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Output resource '{resource.Name}' was not produced.", fileName);

        string content = await File.ReadAllTextAsync(filePath, cancellationToken);

        var value = JsonSerializer.Deserialize<JsonElement>(content);

        return resource with { Value = JsonSerializer.SerializeToElement(new { value }) };
    }

    private static async Task UploadResource(S3Resource resource, S3manager s3, string outputPath, int attemptId, CancellationToken cancellationToken)
    {
        string fileName = FileName(resource);

        if (!File.Exists(Path.Combine(outputPath, fileName)))
            throw new FileNotFoundException($"Output resource '{resource.Name}' was not produced.", fileName);

        await s3.WriteResource(resource.GetKey(attemptId), outputPath, fileName, cancellationToken);
    }

    public void Cleanup()
    {
        if (!IsFinished)
            throw new InvalidOperationException($"Attempt {AttemptId} is not finished yet.");

        if (Directory.Exists(AttemptFolder))
            Directory.Delete(AttemptFolder, recursive: true);

        if (Directory.Exists(JobFolder) && !Directory.EnumerateFileSystemEntries(JobFolder).Any())
            Directory.Delete(JobFolder);

        InputPath = null;
        OutputPath = null;
    }

    public async Task ExecuteAsync(S3manager s3, CancellationToken stoppingToken)
    {
        if (Status != RunStatus.Assigned)
            throw new InvalidOperationException($"Attempt {AttemptId} has already been started.");

        Status = RunStatus.Running;
        StartedAt = DateTimeOffset.UtcNow;
        await Task.Yield();

        using var timeout = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token, stoppingToken, timeout.Token);
        var cancellationToken = linked.Token;
        Exception? error = null;
        bool cancelled = false;
        try
        {
            await PrepareInputs(s3, cancellationToken);
            await PreRun(cancellationToken);
            await Run(cancellationToken);
            await PostRun(cancellationToken);
            await UploadOutputs(s3, cancellationToken);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            cancelled = true;
            Console.WriteLine($"[Runner] Próba {AttemptId} anulowana.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            error = new OperationCanceledException("Agent shut down.");
            Reason = FailureReason.Shutdown;
            Console.WriteLine($"[Runner] Próba {AttemptId} przerwana przez wyłączenie agenta.");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            error = new TimeoutException($"Attempt exceeded the time limit of {Timeout.TotalMinutes} minutes.");
            Reason = FailureReason.Timeout;
            Console.WriteLine($"[Runner] Próba {AttemptId} przekroczyła limit czasu ({Timeout.TotalMinutes} min).");
        }
        catch (Exception ex)
        {
            error = ex;
            Reason ??= FailureReason.Error;
            Console.WriteLine($"[Runner] Próba {AttemptId} nie powiodła się: {ex.Message}");
        }
        finally
        {
            Error = error;
            FinishedAt = DateTimeOffset.UtcNow;
            Status = cancelled ? RunStatus.Cancelled
                : error is null ? RunStatus.Succeeded
                : RunStatus.Failed;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}
