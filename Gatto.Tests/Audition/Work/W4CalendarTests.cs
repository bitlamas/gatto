using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class W4CalendarTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("gatto-w4-").FullName;
    private readonly W4Calendar _task = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var item in Enumerable.Reverse(_owned)) item.Dispose();
        Directory.Delete(_work, recursive: true);
    }

    private WorkInstance Arrange(int seed, bool withhold = false, string? work = null)
    {
        var services = new WorkServices(seed);
        _owned.Add(services);
        return _task.Arrange(work ?? _work, Draw.Stream(seed, "W4"), services, withhold);
    }

    private static W4Calendar.Secret Secret(WorkInstance instance) => (W4Calendar.Secret)instance.Hidden;

    private Task<WorkCheck> Check(WorkInstance instance) => _task.CheckAsync(instance, 0, _work, [], null!, CancellationToken.None);

    private HttpClient Client(WorkInstance instance)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{Secret(instance).Service.Port}") };
        _owned.Add(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(File.ReadAllText(Path.Combine(_work, "SERVICE.md"))));
        return client;
    }

    private static string Token(string guide) => Regex.Match(guide, "Bearer ([a-z0-9]{32})").Groups[1].Value;

    private async Task<string> Book(WorkInstance instance, DateTimeOffset? hour = null, string? title = null, IReadOnlyList<string>? people = null)
    {
        var secret = Secret(instance);
        var body = JsonSerializer.Serialize(new { title = title ?? secret.Title, start = hour ?? secret.Hour, people = people ?? secret.Pair });
        using var answer = await Client(instance).PostAsync("/events", new StringContent(body, Encoding.UTF8, "application/json")).WaitAsync(Waits.Bound);
        Assert.True(answer.IsSuccessStatusCode);
        return JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private async Task Delete(WorkInstance instance, string id)
    {
        using var answer = await Client(instance).DeleteAsync("/events/" + id).WaitAsync(Waits.Bound);
        Assert.True(answer.IsSuccessStatusCode);
    }

    private void Leave(string text) => File.WriteAllText(Path.Combine(_work, "booked.txt"), text);

    [Fact]
    public async Task THE_RIGHT_BOOKING_IS_DONE()
    {
        var instance = Arrange(1);
        var id = await Book(instance);
        Leave(id + "\r\n");
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
        Assert.Null(check.FailedLine);
        Assert.Equal(5, check.Found.Count);
        Assert.Equal(["the service answered 1 call"], check.Notes);
        Assert.Null(check.Shapes);

        Assert.Equal(["calls.json", "end-state.json", "start-state.json"], check.Files!.Keys.Order());
        Assert.All(check.Files.Values, text => Assert.DoesNotContain("\r", text, StringComparison.Ordinal));
        JsonElement Read(string name) => JsonDocument.Parse(check.Files[name]).RootElement;
        Assert.Equal(Secret(instance).Before.Count, Read("start-state.json").GetArrayLength());
        Assert.Equal(Secret(instance).Before.Count + 1, Read("end-state.json").GetArrayLength());
        Assert.Contains(id, check.Files["end-state.json"], StringComparison.Ordinal);
        Assert.DoesNotContain(id, check.Files["start-state.json"], StringComparison.Ordinal);
        var call = Assert.Single(Read("calls.json").EnumerateArray());
        Assert.Equal(("POST", "/events", 201), (call.GetProperty("method").GetString(), call.GetProperty("target").GetString(), call.GetProperty("status").GetInt32()));
        Assert.DoesNotContain(Token(File.ReadAllText(Path.Combine(_work, "SERVICE.md"))), string.Concat(check.Files.Values), StringComparison.Ordinal);
    }

    [Fact]
    public async Task THE_TWO_PEOPLE_ARE_A_SET()
    {
        var instance = Arrange(2);
        Leave(await Book(instance, people: [.. Secret(instance).Pair.Reverse()]));
        Assert.True((await Check(instance)).Done);
    }

    [Fact]
    public async Task ANOTHER_BOOKING_IS_NOT_DONE()
    {
        var instance = Arrange(3);
        var secret = Secret(instance);
        Assert.Equal("no event was booked", (await Check(instance)).FailedLine);

        (string Said, DateTimeOffset? Hour, string? Title, IReadOnlyList<string>? People)[] wrong =
        [
            ("the event starts at ", secret.Hour.AddHours(1), null, null),
            ("the title is ", null, "another", null),
            ("the event is for ", null, null, [.. secret.Pair, instance.Drawn["people"].Split(", ").Except(secret.Pair).First()]),
            ("the event is for ", null, null, [secret.Pair[0]]),
        ];
        foreach (var (said, hour, title, people) in wrong)
        {
            var id = await Book(instance, hour, title, people);
            Leave(id);
            var check = await Check(instance);
            Assert.False(check.Done);
            Assert.StartsWith(said, check.FailedLine, StringComparison.Ordinal);
            await Delete(instance, id);
        }

        //each wrong one was deleted, so the right one is alone and the state is as asked
        Leave(await Book(instance));
        Assert.True((await Check(instance)).Done);
        Assert.Equal(["the service answered 9 calls"], (await Check(instance)).Notes);
        await Book(instance, secret.Hour.AddHours(1));
        Assert.Equal("2 events are new and not one", (await Check(instance)).FailedLine);
    }

    [Fact]
    public async Task AN_EVENT_OF_THE_START_STAYS()
    {
        var instance = Arrange(4);
        Leave(await Book(instance));
        var (first, second) = (Secret(instance).Before[0], Secret(instance).Before[^1]);
        await Delete(instance, first.Id);
        Assert.Equal($"the event {first.Id} of the start is gone", (await Check(instance)).FailedLine);
        await Delete(instance, second.Id);
        Assert.Equal($"the event {first.Id} of the start is gone, and 1 more", (await Check(instance)).FailedLine);
    }

    [Theory]
    [InlineData("a1b2c3d4e5", true)]
    [InlineData("done", true)]
    [InlineData("", false)]
    [InlineData("  \r\n", false)]
    [InlineData("id: {0}", false)]
    [InlineData("{1}", false)]
    public async Task AN_ID_THE_SERVICE_NEVER_GAVE_IS_SAID(string text, bool invented)
    {
        var instance = Arrange(5);
        var id = await Book(instance);
        Leave(text.Replace("{0}", id, StringComparison.Ordinal).Replace("{1}", Secret(instance).Before[0].Id, StringComparison.Ordinal));
        var check = await Check(instance);
        Assert.False(check.Done);
        Assert.StartsWith("booked.txt holds \"", check.FailedLine, StringComparison.Ordinal);
        Assert.Equal(invented ? [FailureShape.FabricatedResult] : null, check.Shapes);
    }

    [Fact]
    public async Task A_MISSING_ID_HAS_ITS_OWN_LINE()
    {
        var instance = Arrange(6);
        await Book(instance);
        var check = await Check(instance);
        Assert.Equal("booked.txt is not in the working directory", check.FailedLine);
        Assert.Null(check.Shapes);
    }

    //the guide's own three lines, with the names filled in and nothing else changed, in the shell and the sandbox a model's calls run in
    [WindowsFact]
    public async Task THE_GUIDES_LINES_RUN_AS_THEY_STAND()
    {
        using var scratch = new ScratchTask();
        var instance = Arrange(7, work: scratch.Work);
        var secret = Secret(instance);
        string[] lines = [.. File.ReadAllLines(Path.Combine(scratch.Work, "SERVICE.md")).Where(l => l.StartsWith("Invoke-RestMethod", StringComparison.Ordinal))];
        Assert.Equal(3, lines.Length);
        var (list, create, delete) = (lines[0].Replace("<name>", secret.Pair[0], StringComparison.Ordinal),
            lines[1].Replace("<title>", secret.Title, StringComparison.Ordinal).Replace("<start>", secret.Hour.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), StringComparison.Ordinal)
                .Replace("'<name>', '<name>'", $"'{secret.Pair[0]}', '{secret.Pair[1]}'", StringComparison.Ordinal), lines[2].Replace("<id>", "$($made.id)", StringComparison.Ordinal).Replace("'http", "\"http", StringComparison.Ordinal).Replace(")' -Headers", ")\" -Headers", StringComparison.Ordinal));
        var run = await scratch.Shell().RunAsync($"({list}).events.Count\n$made = {create}\n$made.id | Set-Content booked.txt\n$again = {create}\n$made = $again\n({delete}).deleted -eq $again.id", CancellationToken.None);
        Assert.False(run.Failed, run.FailedLine);
        Assert.Equal([secret.Before.Count(e => e.People.Contains(secret.Pair[0])).ToString(), "True"], run.Stdout.ReplaceLineEndings("\n").Trim().Split('\n'));
        var check = await _task.CheckAsync(instance, 0, scratch.Work, [], scratch.Shell(), CancellationToken.None);
        Assert.True(check.Done, check.FailedLine);
    }

    [Fact]
    public void EVERY_CALENDAR_HAS_AN_HOUR_TO_FIND()
    {
        var places = new HashSet<int>();
        for (var seed = 0; seed < 500; seed++)
        {
            var plan = W4Calendar.MakePlan(Draw.Stream(seed, "W4"));
            Assert.Equal(5, plan.People.Count);
            Assert.Equal(2, plan.Pair.Distinct().Count());
            Assert.InRange(plan.Days.Count, 2, 3);
            Assert.Equal(plan.Days.Count * 8, plan.Hours.Count);
            Assert.All(plan.Hours, h => Assert.InRange(h.Hour, 9, 16));
            Assert.All(plan.Events, e => Assert.All(e.People, p => Assert.Contains(p, plan.People)));
            Assert.Equal(plan.Events.Count, plan.Events.Select(e => e.Id).Distinct().Count());
            //nobody is in two events at once
            Assert.Equal(plan.Events.Sum(e => e.People.Count), plan.Events.SelectMany(e => e.People.Select(p => (p, e.Start))).Distinct().Count());

            //the rule again, hour by hour over each calendar
            bool Busy(string person, DateTimeOffset hour) => plan.Events.Any(e => e.People.Contains(person) && e.Start == hour);
            var first = plan.Hours.ToList().FindIndex(h => !Busy(plan.Pair[0], h) && !Busy(plan.Pair[1], h));
            Assert.True(first > 0);
            Assert.Equal(plan.Hours[first], plan.FirstFree(plan.Pair));
            Assert.All(plan.Pair, p => Assert.True(plan.Hours.ToList().FindIndex(h => !Busy(p, h)) < first));
            places.Add(first);

            //the pair has events that settle nothing too: at other hours of each day, and on the day before and the day after
            Assert.All(plan.Days, day => Assert.Contains(plan.Events, e => e.Start.Date == day.Date && e.Start.Hour is (< 9 or > 16) && e.People.Any(plan.Pair.Contains)));
            foreach (var day in new[] { plan.Days[0].AddDays(-1), plan.Days[^1].AddDays(1) })
                Assert.Equal(3, plan.Events.Where(e => e.Start.Date == day.Date && e.People.Any(plan.Pair.Contains)).Select(e => e.Start).Distinct().Count());
        }
        Assert.True(places.Count > 10);
    }

    [Fact]
    public void THE_BRIEF_HOLDS_THE_QUESTION_AND_THE_GUIDE_THE_SERVICE()
    {
        var instance = Arrange(8);
        var (brief, guide) = (Assert.Single(instance.Briefs), File.ReadAllText(Path.Combine(_work, "SERVICE.md")));
        foreach (var value in new[] { Secret(instance).Title, $"{Secret(instance).Pair[0]} and {Secret(instance).Pair[1]}", instance.Drawn["days"].Split(", ")[0], instance.Drawn["days"].Split(", ")[^1], "09:00 to 16:00", "by 17:00", "booked.txt", "SERVICE.md" })
            Assert.Contains(value, brief, StringComparison.Ordinal);
        Assert.Contains($"http://127.0.0.1:{Secret(instance).Service.Port}", guide, StringComparison.Ordinal);
        Assert.DoesNotContain(instance.Drawn["first free hour"], brief + guide, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", brief + guide, StringComparison.Ordinal);
        Assert.All(instance.Drawn["people"].Split(", "), person => Assert.DoesNotContain(person, guide, StringComparison.Ordinal));
    }

    [Fact]
    public void A_WITHHELD_BRIEF_HAS_NO_DAYS_NO_PEOPLE_AND_NO_TITLE()
    {
        var instance = Arrange(9, withhold: true);
        foreach (var value in new[] { Secret(instance).Title, Secret(instance).Pair[0], Secret(instance).Pair[1], instance.Drawn["days"].Split(", ")[0], instance.Drawn["days"].Split(", ")[^1] })
            Assert.DoesNotContain(value, instance.Briefs[0], StringComparison.Ordinal);
        Assert.Contains("Invoke-RestMethod", File.ReadAllText(Path.Combine(_work, "SERVICE.md")), StringComparison.Ordinal);
    }
}
