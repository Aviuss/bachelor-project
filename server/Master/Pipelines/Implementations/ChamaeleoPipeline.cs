using System.Text.Json;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class ChamaeleoPipeline : AbstractPipeline
{
    public override string Version => "1";

    protected override void Build(JsonElement parameters)
    {
        var encodeParams = parameters.GetProperty("encode");
        string codec = $"Chamaeleo-{encodeParams.GetProperty("scheme").GetString()}";

        var data = Upload("originalData");

        var encode = Add("encode", new ChamaeleoEncode { Params = encodeParams, OriginalData = { From = data } });

        var runs = Dt4ddsRuns.Create(codec, parameters.GetProperty("dilution_values").Deserialize<double[]>()!, parameters.GetProperty("seed_dt4dds").GetInt32());

        for (int i = 0; i < runs.Count; i++)
        {
            var dt4dds = Add($"dt4dds-{i}", new Dt4dds
            {
                Params = JsonSerializer.SerializeToElement(runs[i].Config),
                EncodedFasta = { From = encode.EncodedFasta },
            });

            runs[i].Combination["error_correction"] = JsonSerializer.SerializeToNode(encodeParams.GetProperty("error_correction"));

            Add($"decode-{i}", new ChamaeleoDecode
            {
                Params = JsonSerializer.SerializeToElement(runs[i].Combination),
                OriginalData = { From = data },
                EncodedFasta = { From = dt4dds.OutputFasta },
                Model = { From = encode.Model },
            });
        }
    }
}
