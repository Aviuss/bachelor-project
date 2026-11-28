using System.Text.Json;
using System.Text.Json.Nodes;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class DnaAeonPipeline : AbstractPipeline
{
    public override string Version => "2";

    private static readonly bool[] PerfectValues = [false, true];
    private static readonly double[] DilutionValues = [0.2, 0.4, 0.6, 0.8, 1.0];

    private const string BaseDt4ddsConfig = """
        {
            "id": 1,
            "seed": 1,
            "output_format": "fasta",
            "output_merge": true,
            "output_dereplication": false,

            "processes": {

                "synthesis": {
                    "is_perfect": false,
                    "method": "Array",
                    "oligo_distribution_type": "lognormal",
                    "oligo_distribution_params": {"mean": 0, "sigma": 0.30},
                    "sampling": 1000,
                    "volume": 10
                },

                "pcr": {
                    "is_perfect": false,
                    "pcr_mode": "HiFi",
                    "primers": "primers_2",
                    "template_volume": 1,
                    "volume": 20,
                    "efficiency_mean": 1,
                    "n_cycles": 20
                },

                "aging": {
                    "is_perfect": false,
                    "n_halflives": 2
                },

                "dilution": {
                    "percent": 1.0
                },

                "sequencing": {
                    "is_perfect": false,
                    "n_reads": 100000
                }
            },

            "clustering": {
                "enabled": false,
                "identity": 0.8,
                "consensus": false,
                "min_cluster_size": 1,
                "strand": "plus"
            }
        }
        """;

    protected override async Task BuildAsync(JsonElement parameters)
    {
        var data = await AddUploadAsync("D");

        int encode = await AddJobAsync("encode", JobTypes.DnaAeonEncode, JsonElement.Parse("{}"));
        await LinkInputAsync(encode, "D", data);
        var encodedFasta = await OutputOfAsync(encode, "encoded.fasta");
        var encodedIni = await OutputOfAsync(encode, "encoded.ini");

        var runs = Dt4ddsRuns();
        var combinations = new JsonObject();
        var results = new List<Guid>();

        for (int i = 0; i < runs.Count; i++)
        {
            int dt4dds = await AddJobAsync($"dt4dds-{i}", JobTypes.Dt4dds, JsonSerializer.SerializeToElement(runs[i].Config));
            await LinkInputAsync(dt4dds, "encoded.fasta", encodedFasta);

            int decode = await AddJobAsync($"decode-{i}", JobTypes.DnaAeonDecode, JsonSerializer.SerializeToElement(runs[i].Combination));
            // we pass combination to decode. needlessly, just to easly fetch it later. tofix :)
            await LinkInputAsync(decode, "originalData", data);
            await LinkInputAsync(decode, "encoded.fasta", await OutputOfAsync(dt4dds, "output.fasta"));
            await LinkInputAsync(decode, "encoded.ini", encodedIni);

            var result = await OutputOfAsync(decode, "result");
            combinations[result.ToString()] = runs[i].Combination;
            results.Add(result);
        }

        //var shapleyParams = new JsonObject { ["combinations"] = combinations };
        //int shapley = await AddJobAsync("shapley", JobTypes.ShapleyAnalysis, JsonSerializer.SerializeToElement(shapleyParams));
        //foreach (var result in results)
        //    await LinkInputAsync(shapley, "results", result);
    }

    private static List<(JsonNode Config, JsonObject Combination)> Dt4ddsRuns()
    {
        var runs = new List<(JsonNode Config, JsonObject Combination)>();

        foreach (bool synthesis in PerfectValues)
        foreach (bool pcr in PerfectValues)
        foreach (bool aging in PerfectValues)
        foreach (bool sequencing in PerfectValues)
        foreach (double dilution in DilutionValues)
        {
            var config = JsonNode.Parse(BaseDt4ddsConfig)!;
            var processes = config["processes"]!;

            config["id"] = runs.Count;
            processes["synthesis"]!["is_perfect"] = synthesis;
            processes["pcr"]!["is_perfect"] = pcr;
            processes["aging"]!["is_perfect"] = aging;
            processes["sequencing"]!["is_perfect"] = sequencing;
            processes["dilution"]!["percent"] = dilution;

            var combination = new JsonObject
            {
                ["codec"] = "DNA-Aeon",
                ["synthesis"] = synthesis ? 1 : 0,
                ["sequencing"] = sequencing ? 1 : 0,
                ["pcr"] = pcr ? 1 : 0,
                ["decay"] = aging ? 1 : 0,
                ["dilution"] = dilution,
            };

            runs.Add((config, combination));
        }

        return runs;
    }
}
