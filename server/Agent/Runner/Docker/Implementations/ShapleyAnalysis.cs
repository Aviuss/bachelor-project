using System;
using Shared.Contracts;
using System.Text.Json;


namespace Agent.Runner.Docker.Implementations;


public class ShapleyAnalysis : DockerRunner
{
    protected override bool UseFilesForDbResources => false;

    public ShapleyAnalysis(Assignment assignment) : base(assignment, "shapleyanalysis:v1")
    {
        ContainerInputDir = "indir";
        ContainerOutputDir = "outdir";//null;
        Cmd = ["cmd stuff"];
    }

    protected override Task PreRun(CancellationToken cancellationToken)
    {
        var combinations = JsonDocument.Parse(ParamsJson).RootElement.GetProperty("combinations");

        foreach (var result in InputResources.OfType<DbResource>())
        {
            var combination = combinations.GetProperty(result.ResourceId.ToString());
            Console.WriteLine($"[Shapley] result {result.GetFloat()} <- {combination.GetRawText()}");
        }
        // { "codec": [STRING], "synthesis": [1/0], "sequencing": [1/0], "pcr": [1/0], "decay": [?NWM JAKI FORMAT], "result": [0-1] (zero -> not decoded, one -> decoded, in between -> decoded partially)

        // here processing

        // save .csv in:
        // InputPath

        return Task.CompletedTask;
    }

    protected override Task Run(CancellationToken cancellationToken) => Task.CompletedTask;
}
