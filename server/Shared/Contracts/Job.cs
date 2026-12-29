using System.Text.Json;

namespace Shared.Contracts;

public record JobEstimate(int MemMb, decimal Cpu, int TimeoutS);

public abstract class Port(string name, ResourceLocation location)
{
    public string Name { get; } = name;
    public ResourceLocation Location { get; } = location;
}

public abstract class OutputPort(string name, ResourceLocation location) : Port(name, location)
{
    public Guid ResourceId { get; } = Guid.NewGuid();
}

public class S3Output(string name) : OutputPort(name, ResourceLocation.S3);

public class DbOutput(string name) : OutputPort(name, ResourceLocation.DB);

public abstract class InputPort(string name, ResourceLocation location, bool isList) : Port(name, location)
{
    public bool IsList { get; } = isList;
    public abstract IReadOnlyList<OutputPort> Sources { get; }
}

public class S3Input(string name) : InputPort(name, ResourceLocation.S3, isList: false)
{
    public S3Output? From { get; set; }
    public override IReadOnlyList<OutputPort> Sources => From is null ? [] : [From];
}

public class DbInput(string name) : InputPort(name, ResourceLocation.DB, isList: false)
{
    public DbOutput? From { get; set; }
    public override IReadOnlyList<OutputPort> Sources => From is null ? [] : [From];
}

public class DbListInput(string name) : InputPort(name, ResourceLocation.DB, isList: true)
{
    public IReadOnlyList<DbOutput> From { get; set; } = [];
    public override IReadOnlyList<OutputPort> Sources => From;
}

public abstract class Job(int typeId, string typeName)
{
    public int TypeId { get; } = typeId;
    public string TypeName { get; } = typeName.Any(char.IsWhiteSpace)
        ? throw new ArgumentException($"Job type name '{typeName}' must not contain spaces.", nameof(typeName))
        : typeName;
    public JsonElement Params { get; init; } = JsonElement.Parse("{}");

    public IEnumerable<Port> Ports => GetType().GetProperties()
        .Where(property => property.PropertyType.IsAssignableTo(typeof(Port)))
        .Select(property => (Port)property.GetValue(this)!);

    public virtual JobEstimate Estimate(JsonElement parameters) => new(MemMb: 1024, Cpu: 1.0m, TimeoutS: 600);

    public virtual double[] Features(JsonElement parameters, IReadOnlyDictionary<string, long> inputSizes) => [];

    public virtual string Group(JsonElement parameters) => "";
}
