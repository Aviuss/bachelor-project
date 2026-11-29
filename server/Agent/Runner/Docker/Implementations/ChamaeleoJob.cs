using System;
using System.Text.Json.Nodes;
using Shared.Contracts;

namespace Agent.Runner.Docker.Implementations;

public enum ChamaeleoMode
{
    Encode,
    Decode
}

public class ChamaeleoJob : DockerRunner
{
    private readonly ChamaeleoMode _mode;

    public ChamaeleoJob(Assignment assignment, ChamaeleoMode mode) : base(assignment, "chamaeleo:v1")
    {
        _mode = mode;
        ContainerInputDir = "/data/input";
        ContainerOutputDir = "/data/output";
    }

    protected override async Task PreRun(CancellationToken cancellationToken)
    {
        if (InputPath is null)
            throw new InvalidOperationException("Folders have not been prepared.");

        var config = JsonNode.Parse(ParamsJson)!.AsObject();

        switch (_mode)
        {
            case ChamaeleoMode.Encode:
                config["mode"] = "encode";
                config["input_file"] = "originalData";
                break;
            case ChamaeleoMode.Decode:
                config["mode"] = "decode";
                config["input_file"] = "encoded.fasta";
                config["model_file"] = "model.pkl";
                config["output_file"] = "decoded";
                break;
        }

        await File.WriteAllTextAsync(Path.Combine(InputPath, "config.json"), config.ToJsonString(), cancellationToken);
    }

    protected override Task PostRun(CancellationToken cancellationToken)
    {
        if (InputPath is null || OutputPath is null)
            throw new InvalidOperationException("Folders have not been prepared.");

        switch (_mode)
        {
            case ChamaeleoMode.Encode:
                File.Move(Path.Combine(OutputPath, "originalData.fasta"), Path.Combine(OutputPath, "encoded.fasta"));
                File.Move(Path.Combine(OutputPath, "originalData.pkl"), Path.Combine(OutputPath, "model.pkl"));
                break;
            case ChamaeleoMode.Decode:
                string decodedPath = Path.Combine(OutputPath, "decoded");
                string originalPath = Path.Combine(InputPath, "originalData");

                bool same = File.Exists(decodedPath)
                    && File.ReadAllBytes(decodedPath).AsSpan().SequenceEqual(File.ReadAllBytes(originalPath));

                File.WriteAllText(Path.Combine(OutputPath, "result.txt"), same ? "1" : "0");
                break;
        }

        return Task.CompletedTask;
    }
}
