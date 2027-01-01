using System.Text.Json;

namespace Shared.Contracts;

public class AppendText() : Job(311, "append-text")
{
    public S3Input Text { get; } = new("text.txt");
    public S3Output Result { get; } = new("text.txt");

    public override JobEstimate DefaultEstimate(JsonElement parameters) => new(MemMb: 50, Cpu: 0.1m, TimeS: 30);
}

public class PrependText() : Job(411, "prepend-text")
{
    public S3Input Text { get; } = new("text.txt");
    public S3Output Result { get; } = new("text.txt");

    public override JobEstimate DefaultEstimate(JsonElement parameters) => new(MemMb: 50, Cpu: 0.1m, TimeS: 30);
}

public class DnaAeonEncode() : Job(1, "dna-aeon-encode")
{
    public S3Input D { get; } = new("D");
    public S3Output EncodedFasta { get; } = new("encoded.fasta");
    public S3Output EncodedIni { get; } = new("encoded.ini");

    public override double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) =>
    [
        Math.Log(inputSizes[D.Name] + 1)
    ];
}

public class DnaAeonDecode() : Job(2, "dna-aeon-decode")
{
    public S3Input OriginalData { get; } = new("originalData");
    public S3Input EncodedFasta { get; } = new("encoded.fasta");
    public S3Input EncodedIni { get; } = new("encoded.ini");
    public DbOutput Result { get; } = new("result");

    public override double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) =>
    [
        Math.Log(inputSizes[EncodedFasta.Name] + 1),
    ];
}

public class Dt4dds() : Job(3, "dt4dds")
{
    public S3Input EncodedFasta { get; } = new("encoded.fasta");
    public S3Output OutputFasta { get; } = new("output.fasta");
    public S3Output Stats { get; } = new("stats.json");

    public override double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) =>

    [
        Math.Log(inputSizes[EncodedFasta.Name] + 1),
    ];
}

public class ShapleyAnalysis() : Job(4, "shapley-analysis")
{
    public DbListInput Results { get; } = new("results");
}

public class ChamaeleoEncode() : Job(5, "chamaeleo-encode")
{
    public S3Input OriginalData { get; } = new("originalData");
    public S3Output EncodedFasta { get; } = new("encoded.fasta");
    public S3Output Model { get; } = new("model.pkl");

    public override double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) =>
        [Math.Log(inputSizes[OriginalData.Name] + 1)];

    public override string Group(JsonElement parameters) =>
        $"{parameters.GetProperty("scheme").GetString()}-{ErrorCorrectionName(parameters)}";

    public static string ErrorCorrectionName(JsonElement parameters) =>
        parameters.TryGetProperty("error_correction", out var correction) && correction.ValueKind == JsonValueKind.Object
            ? correction.GetProperty("name").GetString()!
            : "none";
}

public class ChamaeleoDecode() : Job(6, "chamaeleo-decode")
{
    public S3Input OriginalData { get; } = new("originalData");
    public S3Input EncodedFasta { get; } = new("encoded.fasta");
    public S3Input Model { get; } = new("model.pkl");
    public DbOutput Result { get; } = new("result");

    public override double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) =>
    [
        Math.Log(inputSizes[EncodedFasta.Name] + 1),
    ];

    public override string Group(JsonElement parameters) =>
        $"{parameters.GetProperty("codec").GetString()}-{ChamaeleoEncode.ErrorCorrectionName(parameters)}";
}

public static class JobTypes
{
    public static readonly AppendText AppendText = new();
    public static readonly PrependText PrependText = new();
    public static readonly DnaAeonEncode DnaAeonEncode = new();
    public static readonly DnaAeonDecode DnaAeonDecode = new();
    public static readonly Dt4dds Dt4dds = new();
    public static readonly ShapleyAnalysis ShapleyAnalysis = new();
    public static readonly ChamaeleoEncode ChamaeleoEncode = new();
    public static readonly ChamaeleoDecode ChamaeleoDecode = new();

    public static readonly IReadOnlyList<Job> All =
        [AppendText, PrependText, DnaAeonEncode, DnaAeonDecode, Dt4dds, ShapleyAnalysis, ChamaeleoEncode, ChamaeleoDecode];

    public static readonly IReadOnlyDictionary<int, Job> ById = All.ToDictionary(type => type.TypeId);
}
