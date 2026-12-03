using Gatto.Terminal;
namespace Gatto.Repl.Render.Chrome;

public static class Cats
{
    //the launch banner face: the role file's avatar rows when it carries one, else the default cat, and the glyph set's own cat outside Unicode
    public static string For(IReadOnlyList<string>? avatar, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        return string.Join('\n', avatar is not null && ReferenceEquals(g, GlyphSet.Unicode) ? avatar : g.Cat);
    }

    //the one-line face for chrome rows, For is a multi-line banner, and one face serves every role in both sets
    public static string Face(GlyphSet? glyphs) => (glyphs ?? GlyphSet.Unicode).Face;

    //the face shown while a prompt is up (permission or ask_user), role-agnostic and one line, a method so it can read the glyph set
    public static string WaitingOf(GlyphSet? glyphs) => (glyphs ?? GlyphSet.Unicode).Waiting;

    //the cat a screen shows when it has nothing to show (empty search, empty shelf, unreachable Hub), transcribed out of the golden
    public static string EmptyOf(GlyphSet? glyphs) => (glyphs ?? GlyphSet.Unicode).Empty;
}
