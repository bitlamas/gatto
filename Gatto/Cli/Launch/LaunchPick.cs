using Gatto.Roles.Serve;

namespace Gatto.Cli.Launch;

//the model a launch reaches, the port when a record gives one, and whether an answer from another model at the address counts as none
internal sealed record LaunchChoice(string Model, int? Port, bool IgnoreOthers);

//which of our servers a launch on the local endpoint reaches. a loading server is up, and a dead record is not in the list
internal static class LaunchPick
{
    //named is a model asked for by flag or role file. wanted is the loaded id, and ids compare ordinal since both come from records or loaded models
    public static LaunchChoice Decide(bool named, string wanted, IReadOnlyList<RunningInfo> up)
    {
        if (up.FirstOrDefault(r => string.Equals(r.Model, wanted, StringComparison.Ordinal)) is { } own)
            return new LaunchChoice(wanted, own.Port, IgnoreOthers: false);
        if (named) return new LaunchChoice(wanted, null, IgnoreOthers: true);
        return up.Count switch
        {
            0 => new LaunchChoice(wanted, null, IgnoreOthers: false),
            //the one server up is adopted, as a bare launch beside a single server always was
            1 => new LaunchChoice(up[0].Model, up[0].Port, IgnoreOthers: false),
            _ => new LaunchChoice(wanted, null, IgnoreOthers: true),
        };
    }
}
