using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Repl.Input;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Terminal;
using Gatto.Terminal.Tests.Fakes;

namespace Gatto.Tests.Render;

//a committed /usage block keeps its figures in the session file, so a resumed session draws it again at the width it replays at
public class UsageReplayTests
{
    private static readonly Theme T = new(new TermCaps(true, true));
    private static readonly GlyphSet U = GlyphSet.Unicode;
    private static readonly DateTimeOffset At = new(2026, 3, 4, 12, 30, 15, 250, TimeSpan.FromHours(-5));

    private static readonly UsageFigures Full = new("hosted",
    [
        new("weekly", AllowanceShape.Percent, UsedPercent: 42, ResetAt: At.AddDays(4)),
        new("max", AllowanceShape.Remaining, Remaining: 18, Total: 40),
        new("month", AllowanceShape.UsedOfTotal, Used: 120, Total: 1500),
        new("Tier One", AllowanceShape.Label),
    ], At, At.AddMinutes(-2), "billing said no", 0.4231m, true, Local: true);

    private static readonly UsageFigures Bare = new("hosted", [new("weekly", AllowanceShape.Percent)], null, null, null, null, false);

    private static (List<string> Lines, CommandEchoItem? Rebuilt) RoundTrip(CommandEchoItem item)
    {
        var model = new TranscriptModel("coder");
        model.Append(item);
        var lines = TranscriptStore.BuildLines(model, new Conversation("sys")).ToList();
        var (_, rebuilt) = TranscriptStore.Rebuild(lines, T, "coder", glyphs: U);
        return (lines, rebuilt.Items.OfType<CommandEchoItem>().SingleOrDefault());
    }

    private static CommandEchoItem Committed(UsageFigures f, int width = 120) =>
        new([.. UsageReport.Rows(f, width, T, U).Select(r => r.Rendered)], null) { Allowance = f };

    public static TheoryData<string> Forms => new() { "full", "bare" };

    //once with every field the provider can send and once with none of them
    [Theory]
    [MemberData(nameof(Forms))]
    public void The_figures_survive_the_session_file(string form)
    {
        var sent = form == "full" ? Full : Bare;

        var f = RoundTrip(Committed(sent)).Rebuilt!.Allowance!;

        Assert.Equal(sent.Rows, f.Rows);
        Assert.Equal(sent with { Rows = f.Rows }, f);
    }

    [Fact]
    public void A_field_the_provider_did_not_send_is_not_written()
    {
        var line = RoundTrip(Committed(Bare)).Lines.Single(l => l.Contains("\"allowance\"", StringComparison.Ordinal));

        Assert.Contains("\"allowance\":{\"endpoint\":\"hosted\",\"has_reader\":false,\"rows\":[{\"label\":\"weekly\",\"shape\":\"percent\"}]}", line, StringComparison.Ordinal);
    }

    //committed at 120 and replayed at 80, the bar is drawn for 80 and nothing is cut
    [Fact]
    public void A_replay_at_a_narrower_width_draws_the_block_again()
    {
        var rows = RoundTrip(Committed(Full)).Rebuilt!.Render(80, T, U).Select(TermText.StripAnsiForWidth).ToList();

        Assert.Equal(UsageReport.Rows(Full, 80, new Theme(TermCaps.Plain), U).Select(r => r.Visible), rows.Select(r => r.TrimEnd()).SkipWhile(r => r.Length == 0));
        Assert.DoesNotContain(rows, r => r.Contains(U.Ellipsis, StringComparison.Ordinal));
    }

    //the screen shows the rows alone, so only the item says whether the figures reach the session file
    [Fact]
    public void The_renderer_keeps_the_figures_on_the_block_it_commits()
    {
        var surface = new VtScreenSurface(120, 40);
        var gate = new object();
        var model = new TranscriptModel("coder");
        var painter = new ChromePainter(surface, T, gate, model) { Frame = new InputFrame(surface, T, "coder", new StatusInfo("p", "m", "coder", new CtxState(), "u"), glyphs: U), RoleForTint = "coder" };
        var renderer = new StreamRenderer(painter, surface, T, "coder", new ChromeTicker(painter, gate), gate, model: model, convoTail: () => null);
        painter.AltScreen.Enter();
        var context = new ContextFigures(65_536, 10, true, false, false, null, [new("system prompt", ContextGroup.Prefix, 10)], null);

        renderer.CommitUsage(Full);
        renderer.CommitContext(context);

        var items = model.Items.OfType<CommandEchoItem>().ToList();
        Assert.Equal([Full, null], items.Select(i => i.Allowance));
        Assert.Equal([null, context], items.Select(i => i.Context));
    }

    [Fact]
    public void Another_command_writes_no_allowance_field()
    {
        var context = new ContextFigures(65_536, 10, true, false, false, null, [new("system prompt", ContextGroup.Prefix, 10)], null);
        foreach (var item in new[] { new CommandEchoItem(["  some rows"], null), new CommandEchoItem(["  some rows"], null) { Context = context } })
        {
            var (lines, rebuilt) = RoundTrip(item);
            Assert.DoesNotContain(lines, l => l.Contains("\"allowance\"", StringComparison.Ordinal));
            Assert.Null(rebuilt!.Allowance);
        }
    }

    //a field that does not parse is dropped and the rows it was saved with are drawn
    [Theory]
    [InlineData("\"shape\":\"percent\"", "\"shape\":\"bogus\"")]
    [InlineData("\"label\":\"weekly\"", "\"label\":null")]
    [InlineData("\"has_reader\":true", "\"has_reader\":\"yes\"")]
    [InlineData("\"used_percent\":42", "\"used_percent\":\"many\"")]
    public void A_malformed_field_falls_back_to_the_rows(string from, string to)
    {
        var lines = RoundTrip(Committed(Full)).Lines;
        Assert.Contains(lines, l => l.Contains(from, StringComparison.Ordinal));

        var (_, model) = TranscriptStore.Rebuild(lines.Select(l => l.Replace(from, to, StringComparison.Ordinal)).ToList(), T, "coder", glyphs: U);

        var item = model.Items.OfType<CommandEchoItem>().Single();
        Assert.Null(item.Allowance);
        Assert.NotEmpty(item.LogicalRows);
    }
}
