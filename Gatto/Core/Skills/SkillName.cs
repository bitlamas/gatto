namespace Gatto.Core.Skills;

//a name is one token a user can type after a slash, so it holds no separator and is one line
public static class SkillName
{
    public const int MaxLength = 64;

    //1 to 64 characters, each an ASCII letter, a digit, a hyphen, an underscore or a dot
    public static bool Valid(string? name)
    {
        if (name is null || name.Length is 0 or > MaxLength) return false;
        foreach (var c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) return false;
        return true;
    }
}
