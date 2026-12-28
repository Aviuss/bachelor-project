using System.Text.Json;
using System.Text.Json.Nodes;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class DnaAeonPipeline : AbstractPipeline
{
    public override string Version => "2";

    protected override async Task BuildAsync(JsonElement parameters)
    {
        var data = await AddUploadAsync("D");

        int encode = await AddJobAsync("encode", JobTypes.DnaAeonEncode, JsonElement.Parse("{}"));
        await LinkInputAsync(encode, "D", data);
        var encodedFasta = await OutputOfAsync(encode, "encoded.fasta");
        var encodedIni = await OutputOfAsync(encode, "encoded.ini");

        var runs = Dt4ddsRuns.Create("DNA-Aeon", parameters.GetProperty("dilution_values").Deserialize<double[]>()!, parameters.GetProperty("seed_dt4dds").GetInt32());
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
}
