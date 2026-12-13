using System.Runtime.Versioning;

namespace Gatto.Roles.Audition.Work;

//the tasks a run asks, in their order. a changed brief, generator or check is another set with another number, so two pages of one number asked the same
[SupportedOSPlatform("windows")]
internal static class WorkSet
{
    public const int Number = 1;

    public static IReadOnlyList<WorkTask> One { get; } = [new W1Fix(), new W2Claims(), new W3Log(), new W4Calendar()];
}
