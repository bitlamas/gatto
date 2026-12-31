namespace Gatto.Core.Loop.Permissions;

//the one session switch that auto-allows every permission, kept separate from --yes
public sealed class WildState
{
    public bool On { get; set; }

    //the project's settings file when it forbids wild mode, null when it does not. every way of turning wild on checks it
    public string? ForbiddenBy { get; init; }
}
