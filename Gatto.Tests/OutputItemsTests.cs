using Gatto.Core.Client;

namespace Gatto.Tests;

public class OutputItemsTests
{
    [Fact]
    public void Drops_reasoning_keeps_stubs_in_order() =>
        Assert.Equal(
            "[{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]",
            OutputItems.WithoutReasoning(
                "[{\"type\":\"reasoning\",\"x\":1},{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]"));

    //the filter runs on every request under the none policy, so one value must always give the same bytes
    [Fact]
    public void Same_input_same_bytes()
    {
        const string items = "[{\"type\":\"reasoning\",\"summary\":[{\"text\":\"don't \\u00e9\"}]},{\"type\":\"message\",\"phase\":\"final_answer\"}]";
        Assert.Equal(OutputItems.WithoutReasoning(items), OutputItems.WithoutReasoning(items));
    }

    [Fact]
    public void Null_in_null_out() => Assert.Null(OutputItems.WithoutReasoning(null));

    [Fact]
    public void All_reasoning_leaves_an_empty_array() =>
        Assert.Equal("[]", OutputItems.WithoutReasoning("[{\"type\":\"reasoning\"}]"));

    [Fact]
    public void Not_an_array_is_returned_unchanged() =>
        Assert.Equal("{\"type\":\"reasoning\"}", OutputItems.WithoutReasoning("{\"type\":\"reasoning\"}"));
}
