namespace Gatto.Core.Home;

//a seat as its inbox folder and its journal entry name it, each segment a folder name
public static class SeatName
{
    //each character a Windows path cannot hold, such as a cloud id's slash or colon, turns into a hyphen on every system
    public static string Segment(string segment) =>
        string.Concat(segment.Select(c => c < ' ' || "\"<>|:*?\\/".Contains(c) ? '-' : c));

    public static string Of(string model, string role) =>
        $"gatto/{Segment(Gatto.Core.Models.ServedModelName.Display(model))}/{Segment(role)}";
}

//a session and the seat it runs in, as a handler and a context provider read them
public sealed record SessionSeat(Guid Id, DateTimeOffset Start, string Seat);

//what a context provider is handed: the launch folder, and the session the prompt is being composed for
public sealed record ContextRequest(string Cwd, SessionSeat Session);
