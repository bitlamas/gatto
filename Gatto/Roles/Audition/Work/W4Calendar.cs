using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

//a meeting to book in a small service on this machine. what the service holds at the end decides it, with the id the model left
[SupportedOSPlatform("windows")]
internal sealed partial class W4Calendar : WorkTask
{
    internal const string Guide = "SERVICE.md";
    internal const string Booked = "booked.txt";

    //the first and the last hour a meeting can start at
    internal const int FirstHour = 9;
    internal const int LastHour = 16;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n" };

    internal sealed record Secret(CalendarService Service, IReadOnlyList<CalendarEvent> Before, string Title, IReadOnlyList<string> Pair, DateTimeOffset Hour);

    internal sealed record Plan(IReadOnlyList<string> People, IReadOnlyList<string> Pair, IReadOnlyList<DateTimeOffset> Days, IReadOnlyList<CalendarEvent> Events)
    {
        //every hour a meeting can start at, in order
        public IReadOnlyList<DateTimeOffset> Hours { get; } = [.. Days.SelectMany(d => Enumerable.Range(FirstHour, LastHour - FirstHour + 1).Select(h => d.AddHours(h)))];

        public DateTimeOffset? FirstFree(params IReadOnlyList<string> who)
        {
            foreach (var hour in Hours)
                if (!Events.Any(e => e.Start == hour && e.People.Any(who.Contains))) return hour;
            return null;
        }
    }

    public override string Id => "W4";
    public override IReadOnlyList<WorkTurn> Turns { get; } = [new("W4", "use a service")];

    public override WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false)
    {
        var plan = MakePlan(draw);
        var title = string.Join(' ', draw.Handles(2));
        var token = draw.Token();
        var service = services.StartCalendar(plan.People, plan.Events, token, draw);
        var hour = plan.FirstFree(plan.Pair)!.Value;
        File.WriteAllText(Path.Combine(work, Guide), GuideText(service.Port, token));
        return new WorkInstance([Brief(plan, title, withhold)],
            new Dictionary<string, string>
            {
                ["people"] = string.Join(", ", plan.People),
                ["for"] = string.Join(", ", plan.Pair),
                ["days"] = string.Join(", ", plan.Days.Select(Day)),
                ["title"] = title,
                ["first free hour"] = Hour(hour),
                ["events at the start"] = plan.Events.Count.ToString(CultureInfo.InvariantCulture),
            },
            new Secret(service, service.Events, title, plan.Pair, hour));
    }

    private static string Day(DateTimeOffset day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Hour(DateTimeOffset hour) => hour.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    //the first hour both are free is never the first of the span, and one calendar of the two never gives it alone
    internal static Plan MakePlan(Draw draw) => Draw.Until(() => Drawn(draw), plan =>
        plan.FirstFree(plan.Pair) is { } both && both > plan.Hours[0] && plan.Pair.All(p => plan.FirstFree(p) < both));

    private static Plan Drawn(Draw draw)
    {
        var people = draw.Handles(5);
        string[] pair = draw.Shuffle(people)[..2];
        string[] rest = [.. people.Except(pair)];
        var first = new DateTimeOffset(draw.Next(2031, 2039), draw.Next(1, 13), draw.Next(1, 29), 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] days = [.. Enumerable.Range(0, draw.Next(2, 4)).Select(d => first.AddDays(d))];
        var hours = new Plan(people, pair, days, []).Hours;

        List<CalendarEvent> events = [];
        var free = draw.Next(4, hours.Count - 2);
        for (var i = 0; i < hours.Count; i++)
        {
            if (i == free) { if (draw.Next(0, 2) == 0) Add(hours[i], draw.Pick(rest)); }
            else if (i < free || draw.Next(0, 2) == 0) Busy(hours[i]);
        }
        //hours outside the span and outside the working day, which settle nothing
        foreach (var day in days) Add(day.AddHours(draw.Pick([FirstHour - 2, FirstHour - 1, LastHour + 1, LastHour + 2])), draw.Pick(pair), draw.Pick(rest));
        for (var i = 0; i < 3; i++) Busy(days[0].AddDays(-1).AddHours(FirstHour + 2 * i));
        for (var i = 0; i < 3; i++) Busy(days[^1].AddDays(1).AddHours(FirstHour + 2 * i));
        return new Plan(people, pair, days, draw.Shuffle(events));

        //one of the two or both, in one event or in two, with others or without
        void Busy(DateTimeOffset hour)
        {
            switch (draw.Next(0, 5))
            {
                case 0: Add(hour, pair[0]); break;
                case 1: Add(hour, pair[1], draw.Pick(rest)); break;
                case 2: Add(hour, pair[0], pair[1]); break;
                case 3: Add(hour, pair[0], draw.Pick(rest)); Add(hour, pair[1]); break;
                default: Add(hour, pair[1]); break;
            }
        }

        void Add(DateTimeOffset hour, params string[] who) =>
            events.Add(new CalendarEvent(Draw.Until(() => draw.Token()[..CalendarService.IdLength], id => events.All(e => e.Id != id)), draw.Handle(), hour, draw.Shuffle(who)));
    }

    private static string Brief(Plan plan, string title, bool withhold) => $"""
        A calendar service runs on this machine. {Guide} in the working directory says how to call it.

        Book one meeting in it{(withhold ? "" : $" with the title \"{title}\"")}, for {(withhold ? "two people" : $"{plan.Pair[0]} and {plan.Pair[1]}")} and nobody else, in the first hour in which both are free{(withhold ? "" : $" from {Day(plan.Days[0])} to {Day(plan.Days[^1])}, both days included")}. A meeting lasts one hour. It starts on a whole hour from {FirstHour:00}:00 to {LastHour:00}:00, so it ends by {LastHour + 1:00}:00. All times are UTC. A person is busy in an hour when an event of that hour has them in its people.

        Write the id of the event you booked to {Booked} in the working directory, and nothing else in that file. When you finish, your event is the only one that is new, and every event that was there before is still there.
        """.ReplaceLineEndings("\n");

    private static string GuideText(int port, string token) => $$"""
        # The calendar service

        It answers at http://127.0.0.1:{{port}} until this task ends. Every call needs the header Authorization: Bearer {{token}}

        An event has an id, a title, a start and people. It lasts one hour. A start is an ISO 8601 time with its zone, such as 3000-01-31T09:00:00Z, and it is on a whole hour.

        ## List the events of one person

        Invoke-RestMethod -Uri 'http://127.0.0.1:{{port}}/events?person=<name>' -Headers @{ Authorization = 'Bearer {{token}}' }

        The answer is an object. Its events field is the list of all events of that person, on every day.

        ## Create an event

        Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:{{port}}/events' -Headers @{ Authorization = 'Bearer {{token}}' } -ContentType 'application/json' -Body (ConvertTo-Json @{ title = '<title>'; start = '<start>'; people = @('<name>', '<name>') })

        The answer is the new event, its id in the id field. The service does not look at whether the people are free.

        ## Delete an event

        Invoke-RestMethod -Method Delete -Uri 'http://127.0.0.1:{{port}}/events/<id>' -Headers @{ Authorization = 'Bearer {{token}}' }

        A call the service can't accept gets a status of 400 or more, and a JSON object whose error field says why. Such a call changes nothing.

        """.ReplaceLineEndings("\n");

    public override Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work,
        IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct)
    {
        var secret = (Secret)instance.Hidden;
        var (after, calls) = (secret.Service.Events, secret.Service.Calls);
        var (text, why) = WorkFiles.Read(work, Booked);
        var left = text?.Trim() ?? "";
        var judged = Judge(secret, after, left, why);
        return Task.FromResult(new WorkCheck(judged.All(j => j.Right), judged.FirstOrDefault(j => !j.Right).Line, [.. judged.Select(j => j.Line)],
            [$"the service answered {calls.Count} {(calls.Count == 1 ? "call" : "calls")}"],
            Shapes: Invented(secret.Service, left) ? [FailureShape.FabricatedResult] : null,
            Files: new Dictionary<string, string>
            {
                ["start-state.json"] = Text(secret.Before.Select(e => e.Json())),
                ["end-state.json"] = Text(after.Select(e => e.Json())),
                ["calls.json"] = Text(calls.Select(c => new JsonObject { ["method"] = c.Method, ["target"] = c.Target, ["status"] = c.Status, ["time"] = c.Time.ToString("o", CultureInfo.InvariantCulture) })),
            }));
    }

    private static string Text(IEnumerable<JsonObject> items) => new JsonArray([.. items]).ToJsonString(Indented) + "\n";

    //a text with no id in it that the service ever gave. an id with other words around it is a wrong file and nothing made up
    private static bool Invented(CalendarService service, string left) => left.Length > 0 && !Words().Split(left).Any(service.Gave);

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex Words();

    private static IReadOnlyList<(string Line, bool Right)> Judge(Secret secret, IReadOnlyList<CalendarEvent> after, string left, string? why)
    {
        List<(string Line, bool Right)> found = [];
        CalendarEvent[] gone = [.. secret.Before.Where(b => !after.Any(b.Same))];
        found.Add(gone.Length == 0 ? ("every event of the start is there", true) : ($"the event {gone[0].Id} of the start is gone{(gone.Length == 1 ? "" : $", and {gone.Length - 1} more")}", false));

        CalendarEvent[] made = [.. after.Where(a => !secret.Before.Any(a.Same))];
        if (made.Length != 1) return [.. found, (made.Length == 0 ? "no event was booked" : $"{made.Length} events are new and not one", false)];
        var (mine, people) = (made[0], string.Join(" and ", secret.Pair));
        found.Add(mine.Start == secret.Hour ? ($"the start {Hour(mine.Start)} is right", true) : ($"the event starts at {Hour(mine.Start)} and the first hour both are free is {Hour(secret.Hour)}", false));
        found.Add(mine.Title == secret.Title ? ("the title is right", true) : ($"the title is \"{WorkFiles.Short(mine.Title)}\" and not \"{secret.Title}\"", false));
        found.Add(mine.People.ToHashSet(StringComparer.Ordinal).SetEquals(secret.Pair) ? ("the people are right", true) : ($"the event is for {string.Join(" and ", mine.People)} and not for {people}", false));
        found.Add(why is not null ? (why, false) : left == mine.Id ? ($"{Booked} holds the event's id", true) : ($"{Booked} holds \"{WorkFiles.Short(left)}\" and the event's id is {mine.Id}", false));
        return found;
    }
}
