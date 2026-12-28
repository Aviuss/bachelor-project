using System.Text.Json;
using System.Text.Json.Nodes;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class DnaAeonPipeline : AbstractPipeline
{
    public override string Version => "2";

    protected override void Build(JsonElement parameters)
    {
        var data = Upload("D");

        var encode = Add("encode", new DnaAeonEncode { D = { From = data } });

        var runs = Dt4ddsRuns.Create("DNA-Aeon", parameters.GetProperty("dilution_values").Deserialize<double[]>()!, parameters.GetProperty("seed_dt4dds").GetInt32());
        var combinations = new JsonObject();
        var results = new List<DbOutput>();

        for (int i = 0; i < runs.Count; i++)
        {
            var dt4dds = Add($"dt4dds-{i}", new Dt4dds
            {
                Params = JsonSerializer.SerializeToElement(runs[i].Config),
                EncodedFasta = { From = encode.EncodedFasta },
            });

            var decode = Add($"decode-{i}", new DnaAeonDecode
            {
                Params = JsonSerializer.SerializeToElement(runs[i].Combination),
                // we pass combination to decode. needlessly, just to easly fetch it later. tofix :)
                OriginalData = { From = data },
                EncodedFasta = { From = dt4dds.OutputFasta },
                EncodedIni = { From = encode.EncodedIni },
            });

            combinations[decode.Result.ResourceId.ToString()] = runs[i].Combination;
            results.Add(decode.Result);
        }

        //var shapleyParams = new JsonObject { ["combinations"] = combinations };
        //Add("shapley", new ShapleyAnalysis { Params = JsonSerializer.SerializeToElement(shapleyParams), Results = { From = results } });
    }
}
