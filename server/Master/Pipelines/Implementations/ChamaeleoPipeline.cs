using System.Text.Json;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class ChamaeleoPipeline : AbstractPipeline
{
    public override string Version => "1";

    protected override async Task BuildAsync(JsonElement parameters)
    {
        var encodeParams = parameters.GetProperty("encode");
        string codec = $"Chamaeleo-{encodeParams.GetProperty("scheme").GetString()}";

        var data = await AddUploadAsync("originalData");

        int encode = await AddJobAsync("encode", JobTypes.ChamaeleoEncode, encodeParams);
        await LinkInputAsync(encode, "originalData", data);
        var encodedFasta = await OutputOfAsync(encode, "encoded.fasta");
        var model = await OutputOfAsync(encode, "model.pkl");

        var runs = Dt4ddsRuns.Create(codec, parameters.GetProperty("dilution_values").Deserialize<double[]>()!, parameters.GetProperty("seed_dt4dds").GetInt32());

        for (int i = 0; i < runs.Count; i++)
        {
            int dt4dds = await AddJobAsync($"dt4dds-{i}", JobTypes.Dt4dds, JsonSerializer.SerializeToElement(runs[i].Config));
            await LinkInputAsync(dt4dds, "encoded.fasta", encodedFasta);

            int decode = await AddJobAsync($"decode-{i}", JobTypes.ChamaeleoDecode, JsonSerializer.SerializeToElement(runs[i].Combination));
            await LinkInputAsync(decode, "originalData", data);
            await LinkInputAsync(decode, "encoded.fasta", await OutputOfAsync(dt4dds, "output.fasta"));
            await LinkInputAsync(decode, "model.pkl", model);
        }
    }
}
