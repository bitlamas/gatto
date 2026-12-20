using Gatto.Core.Acquire;

namespace Gatto.Core.Models;

//the name a screen shows for the model string a request carries. the string itself is never rewritten, a server may match it exactly
internal static class ServedModelName
{
    //a llama-server started without an alias answers to its gguf path, shown as the file name alone and without a shard suffix. any other string, a cloud id with a slash included, shows as it is
    public static string Display(string modelString)
    {
        if (!modelString.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return modelString;
        //the server may run on another system than this one, so both separators count
        var file = modelString[(modelString.LastIndexOfAny(['/', '\\']) + 1)..];
        return ShardName.Parse(file) is { IsSet: true } shard ? shard.Stem : Path.GetFileNameWithoutExtension(file);
    }
}
