namespace Gatto.Terminal;

//which glyph vocabulary to speak. auto asks the host, the explicit values override it for a misjudged one
public enum GlyphMode
{
    Auto,
    Unicode,
    Ascii,
}

//a whole frame of box glyphs, taken as one group since nobody draws a corner alone. under ASCII every joint is + and the vertical is |
public sealed record BoxSet(
    string TopLeft, string TopMid, string TopRight,
    string MidLeft, string Cross, string MidRight,
    string BottomLeft, string BottomMid, string BottomRight,
    string Vertical);

//one table, two sets, resolved once at launch and handed down. a render path reading the environment would let two surfaces disagree on the vocabulary
public sealed class GlyphSet
{
    //don't retype it by eye, copy it byte for byte (a miscopied glyph is exactly what a byte census catches late)
    private static readonly string[] AsciiCat =
    [
        @"/l,",
        @"(^,^7",
        @" l  ~\",
        @" UUf_,)/"
    ];

    //the banner cat in braille dots (the blank braille cell pads it, a trim would eat spaces). role cats live in role files
    private static readonly string[] UnicodeCat =
    [
        "\u2800\u2800\u2800\u2800\u28b0\u2809\u2822\u28c0\u28c0\u2860\u2812\u2846",
        "\u2800\u2800\u2800\u2800\u285c\u2860\u2884\u2800\u2880\u2824\u2858\u2844",
        "\u28b0\u2809\u2846\u2808\u2823\u2840\u2822\u2814\u2824\u2802\u2860\u280b",
        "\u284e\u2870\u2801\u2880\u2814\u280a\u2809\u2809\u2809\u284f\u2800\u2800",
        "\u2887\u2823\u28e0\u2803\u2810\u2809\u2809\u28a2\u2800\u284f\u28e2\u2840",
        "\u2800\u2811\u28ba\u28c0\u28c0\u28c0\u28ce\u2879\u288e\u28c9\u28c6\u2878",
    ];

    //ascii purr face, kept as ruled even though the Unicode side moved on (w mouth where Unicode has a space)
    internal const string AsciiFace = "(=^.w.^)>";

    //the header face, ASCII side: AsciiEmpty's eyes with AsciiFace's tail. the Unicode side doesn't mirror this
    internal const string AsciiHeader = "(^. .^)>";

    //ascii wild face: the brackets stand for ears, the mouth is the ASCII w. the Unicode side doesn't match it
    internal const string AsciiWild = ">^.w.^<";

    //the Unicode tail beside this is an integral sign now, the slash doesn't transliterate it
    internal const string AsciiWaiting = "(^._.^)/";

    //the Unicode empty cat has a katakana arm and a closed mouth this one can't show
    internal const string AsciiEmpty = "(^. .^)/";

    //every face character except the tail must be single-width in all five terminal fonts, or fallback draws it unevenly. a browser can't check this
    public static GlyphSet Unicode { get; } = new()
    {
        Ok = "\u2713", Bad = "\u2717", Warn = "\u26a0", Vision = "\u25c8", Prompt = "\u276f",
        Loaded = "\u25cf", Rule = "\u2500", Dot = "\u00b7", OtherBuild = "\u25b3", NotRun = "\u2013", DevBuild = "\u2726",
        Tested = "\U0001F5F9", PassedHere = "\u2605", FailedHere = "\U0001F5F7",
        Cat = UnicodeCat, Face = "(^\u00b7 \u00b7^)\u27c6",
        Waiting = "(^\u00b7 \u00b7^)\u222b", Empty = "(^\u00b7_\u00b7^)\uff89",
        Header = "(^\u00b7 \u00b7^)\u2cca",
        Ellipsis = "\u2026", MidEllipsis = "\u22ef",
        Down = "\u2193", Up = "\u2191", Right = "\u2192", Left = "\u2190", Continue = "\u21b3",
        DownKey = "\u2193", UpKey = "\u2191", ArrowsKey = "\u2191\u2193", LeftRightKey = "\u2190\u2192",
        Bar = "\u258f", Notice = "\u27c6", Corner = "\u2514", Angle = "\u203a", Approx = "\u2248", Elbow = "\u23bf",
        HeavyRule = "\u2501", Caret = "\u25be", CaretUp = "\u25b4", Triangle = "\u25b8", Bullet = "\u2022",
        AtMost = "\u2264", Sum = "\u03a3", Ring = "\u25cb", Times = "\u00d7", Range = "\u2013",
        Cloud = "\U0001F6C8", Block = "\u2588", Shade = "\u2591", Swatch = "\u25a0",
        Box = new("\u250c", "\u252c", "\u2510", "\u251c", "\u253c", "\u2524",
                  "\u2514", "\u2534", "\u2518", "\u2502"),
        Wild = "\u2265^\u2022-\u2022^\u2264",
    };

    //the transliteration for hosts without glyphs. every character a DOS console always had, a fallback needing a font is no fallback
    public static GlyphSet Ascii { get; } = new()
    {
        Ok = "+", Bad = "x", Warn = "!", Vision = "*", Prompt = ">",
        Loaded = "o", Rule = "-", Dot = ".", OtherBuild = "^", NotRun = "-", DevBuild = "*",
        Tested = "v", PassedHere = "*", FailedHere = "x",
        Cat = AsciiCat, Face = AsciiFace, Waiting = AsciiWaiting, Empty = AsciiEmpty,
        Header = AsciiHeader,
        Ellipsis = "...", MidEllipsis = "...",
        Down = "v", Up = "^", Right = "->", Left = "<-", Continue = "->",
        DownKey = "Down", UpKey = "Up", ArrowsKey = "arrows", LeftRightKey = "<>",
        Bar = "|", Notice = "#", Corner = "`", Angle = ">", Approx = "~", Elbow = "`-",
        HeavyRule = "=", Caret = "v", CaretUp = "^", Triangle = ">", Bullet = "*",
        AtMost = "<=", Sum = "sum", Ring = "o", Times = "x", Range = "-",
        Cloud = "@", Block = "#", Shade = ".", Swatch = "#",
        Box = new("+", "+", "+", "+", "+", "+", "+", "+", "+", "|"),
        Wild = AsciiWild,
    };

    //satisfied, verified, done
    public required string Ok { get; init; }

    //something gatto tried didn't work
    public required string Bad { get; init; }

    //gatto couldn't do it and measured nothing
    public required string Warn { get; init; }

    //the model's repo has an mmproj
    public required string Vision { get; init; }

    //the cursor mark, doubles as the REPL prompt
    public required string Prompt { get; init; }

    //the weights the session holds
    public required string Loaded { get; init; }

    //a horizontal rule
    public required string Rule { get; init; }

    //the middle dot joining facts on one row
    public required string Dot { get; init; }

    //the pinned llama.cpp build can't load this architecture
    public required string OtherBuild { get; init; }

    //the mark after the banner's build sha on a development build. BMP on the Unicode side, since the banner stays BMP-only and --version keeps the astral one
    public required string DevBuild { get; init; }

    //the file passed gatto's own runs, from the register that ships with gatto
    public required string Tested { get; init; }

    //the last audition of the file on this machine passed
    public required string PassedHere { get; init; }

    //the last audition of the file on this machine failed or was disqualified
    public required string FailedHere { get; init; }

    //a task nobody asked for. this is an EN dash, em dashes must never appear on screen
    public required string NotRun { get; init; }

    //the banner cat, one string per line
    public required IReadOnlyList<string> Cat { get; init; }

    //the one-line purr face, the tail is what tells it from the other faces. the body is shared by the whole cat family
    public required string Face { get; init; }

    //the face the ticker shows while a prompt is up
    public required string Waiting { get; init; }

    //the cat a screen shows when it has nothing to show, the only one that also closes its mouth
    public required string Empty { get; init; }

    //the face that opens a command and shows in the wizard title while nothing runs. it shares the purr face's body, only the last cell differs
    public required string Header { get; init; }

    //the face wild mode shows, the one face that doesn't share the body. the OFF arm shows no face
    public required string Wild { get; init; }

    //everything here is a required init member, one style. members stay separate even when their twins overlap, folding them would change the Unicode drawing

    //the ellipsis that ends a truncated sentence. its ascii twin is three cells, so rows using it are width-checked
    public required string Ellipsis { get; init; }

    //the ellipsis marking omitted lines, not truncated text. same twin, different Unicode glyph, hence its own member
    public required string MidEllipsis { get; init; }

    //tokens coming down from the model
    public required string Down { get; init; }

    //tokens going up, and the history key
    public required string Up { get; init; }

    //the down arrow as a key the user presses. in key hints the ascii twin is a letter the user will type, so key members spell words
    public required string DownKey { get; init; }

    //the up arrow key, same reason as DownKey. the caret is worse, no keyboard has that character
    public required string UpKey { get; init; }

    //both arrows as one key hint. the ascii twin is several cells wider, so that hint sheds first on narrow consoles
    public required string ArrowsKey { get; init; }

    //the left and right arrows as one key hint, the pair that steps a setting and takes no press
    public required string LeftRightKey { get; init; }

    //a move to the right, or a change from one value to another
    public required string Right { get; init; }

    //a move back to the left
    public required string Left { get; init; }

    //the continuation arrow that hangs a follow-on row under its parent
    public required string Continue { get; init; }

    //the thin bar beside a quoted block
    public required string Bar { get; init; }

    //opens a row gatto writes on its own, the tail of the purr face. a fallback font draws it in most terminals, so a space always follows
    public required string Notice { get; init; }

    //the corner under a typed command, where gatto's answer hangs, as the elbow is the one under a tool call
    public required string Corner { get; init; }

    //the angle that points at a choice on a row
    public required string Angle { get; init; }

    //a figure that is estimated rather than measured
    public required string Approx { get; init; }

    //the corner under a tool call, where its result hangs
    public required string Elbow { get; init; }

    //the filled half of a progress bar, Rule is the empty half. the two must stay distinguishable at one cell
    public required string HeavyRule { get; init; }

    //an open block that a key would collapse
    public required string Caret { get; init; }

    //the caret turned up, a list ordered the other way
    public required string CaretUp { get; init; }

    //a closed block that a key would open
    public required string Triangle { get; init; }

    //a list item in rendered markdown
    public required string Bullet { get; init; }

    //at most, in a count the user is being asked to approve
    public required string AtMost { get; init; }

    //the running total of a turn's work
    public required string Sum { get; init; }

    //a tool call, Loaded's filled circle is for prose
    public required string Ring { get; init; }

    //a close mark, on something the user can dismiss
    public required string Times { get; init; }

    //the separator inside a range. its own member even though it draws identically to NotRun, typography and status are different things
    public required string Range { get; init; }

    //before the model name when the endpoint is in the cloud, the one sign of it on the footer
    public required string Cloud { get; init; }

    //a used cell of the /context bar
    public required string Block { get; init; }

    //a free cell of the /context bar
    public required string Shade { get; init; }

    //the colour key before a row of the /context table, drawn with space around it so stacked keys stay apart
    public required string Swatch { get; init; }

    //the table frame, see BoxSet
    public required BoxSet Box { get; init; }


    //on auto, Unicode if WT_SESSION or TERM_PROGRAM is set, ascii for legacy conhost which sets neither. it's a heuristic, the override serves both directions
    public static GlyphSet Resolve(GlyphMode mode, IReadOnlyDictionary<string, string?> env) =>
        mode switch
        {
            GlyphMode.Unicode => Unicode,
            GlyphMode.Ascii => Ascii,
            _ => IsLegacyConsole(env) ? Ascii : Unicode,
        };

    //one detection for the resolver and the install nudge to share. it answers about the host even when unicode was forced
    public static bool IsLegacyConsole(IReadOnlyDictionary<string, string?> env) =>
        !Set(env, "WT_SESSION") && !Set(env, "TERM_PROGRAM") && !IsLinuxTerminal(env);

    //a Linux terminal names itself in TERM. the bare text console draws few glyphs, and dumb promises nothing
    private static bool IsLinuxTerminal(IReadOnlyDictionary<string, string?> env) =>
        OperatingSystem.IsLinux() && env.TryGetValue("TERM", out var term) && term is { Length: > 0 } and not ("linux" or "dumb");

    //the host's environment read one way, the dictionary is case-insensitive on purpose. a differently-spelled variable mustn't read as unset
    public static IReadOnlyDictionary<string, string?> HostEnv() =>
        System.Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value as string, StringComparer.OrdinalIgnoreCase);

    private static bool Set(IReadOnlyDictionary<string, string?> env, string key) =>
        env.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v);
}
