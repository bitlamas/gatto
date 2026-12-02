using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//every text an index or a repository hands gatto, drawn through one cut, so the REPL and the CLI print the same row
public static class RepoText
{
    public const int DescriptionCells = 120;
    public const int LicenceCells = 40;
    public const int FormatCells = 20;
    public const int NameCells = 64;
    public const string NoLicence = "no licence stated";

    public static string Description(string raw, GlyphSet g) => TermText.Field(raw, DescriptionCells, g);

    //the fallback comes after the cut, so a licence of format characters alone still reads as none
    public static string Licence(string? raw, GlyphSet g) => TermText.Field(raw ?? "", LicenceCells, g) is { Length: > 0 } l ? l : NoLicence;

    public static string Name(string raw, GlyphSet g) => TermText.Field(raw, NameCells, g);

    public static string Format(string raw, GlyphSet g) => TermText.Field(raw, FormatCells, g);
}
