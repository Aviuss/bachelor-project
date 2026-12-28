using System.Text.Json.Nodes;

namespace Master.Pipelines.Implementations;

public static class Dt4ddsRuns
{
    private static readonly bool[] PerfectValues = [false, true];

    private const string BaseDt4ddsConfig = """
        {
            "id": 1,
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

    public static List<(JsonNode Config, JsonObject Combination)> Create(string codec, double[] dilutionValues, int seed)
    {
        var runs = new List<(JsonNode Config, JsonObject Combination)>();

        foreach (bool synthesis in PerfectValues)
        foreach (bool pcr in PerfectValues)
        foreach (bool aging in PerfectValues)
        foreach (bool sequencing in PerfectValues)
        foreach (double dilution in dilutionValues)
        {
            var config = JsonNode.Parse(BaseDt4ddsConfig)!;
            var processes = config["processes"]!;

            config["id"] = runs.Count;
            config["seed"] = seed;
            processes["synthesis"]!["is_perfect"] = synthesis;
            processes["pcr"]!["is_perfect"] = pcr;
            processes["aging"]!["is_perfect"] = aging;
            processes["sequencing"]!["is_perfect"] = sequencing;
            processes["dilution"]!["percent"] = dilution;

            var combination = new JsonObject
            {
                ["codec"] = codec,
                ["synthesis"] = synthesis ? 1 : 0,
                ["sequencing"] = sequencing ? 1 : 0,
                ["pcr"] = pcr ? 1 : 0,
                ["decay"] = aging ? 1 : 0,
                ["dilution"] = dilution,
                ["dt4dds_seed"] = seed,
            };

            runs.Add((config, combination));
        }

        return runs;
    }
}
