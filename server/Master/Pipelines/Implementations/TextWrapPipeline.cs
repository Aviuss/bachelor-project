using System.Text.Json;
using Shared.Contracts;

namespace Master.Pipelines.Implementations;

public class TextWrapPipeline : AbstractPipeline
{
    public override string Version => "1";

    protected override void Build(JsonElement parameters)
    {
        var text = Upload("text");

        var append = Add("append", new AppendText { Params = parameters.GetProperty("append"), Text = { From = text } });

        Add("prepend", new PrependText { Params = parameters.GetProperty("prepend"), Text = { From = append.Result } });
    }
}
