using System.Text.RegularExpressions;

namespace Gatto.Core.Repos;

//a repository the user names, kept in lower case since the host folds case, so two spellings are one repository
public sealed record RepoAddress(string Owner, string Repo)
{
    public const string Form = "an address is read as https://github.com/<owner>/<repo>";
    private const string Site = "https://github.com/";
    private const string RawRoot = "https://raw.githubusercontent.com/";

    private static readonly Regex OwnerRule = new(@"\A[A-Za-z0-9-]{1,39}\z");
    private static readonly Regex RepoRule = new(@"\A[A-Za-z0-9._-]{1,100}\z");

    //the form gatto.json and every row hold
    public string Text => Owner + "/" + Repo;

    //the qualified form of an extension this repository offers, which add takes when a name is in two repositories
    public string Qualify(string name) => Text + "/" + name;

    //the address of a file at the root of the repository's default branch
    public Uri Raw(string file) => new(RawRoot + Owner + "/" + Repo + "/HEAD/" + file);

    //either form the user types: the full https address or the short one, a trailing slash then a trailing .git dropped
    public static bool TryParse(string? typed, out RepoAddress address)
    {
        address = null!;
        var s = (typed ?? "").Trim();
        if (s.StartsWith(Site, StringComparison.OrdinalIgnoreCase)) s = s[Site.Length..];
        else if (s.Contains("://", StringComparison.Ordinal)) return false;
        if (s.EndsWith('/')) s = s[..^1];
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return TryParseShort(s, out address);
    }

    //the short form alone, as gatto.json keeps it, so a url there is a config error and never read as an address
    public static bool TryParseShort(string? raw, out RepoAddress address)
    {
        address = null!;
        var parts = (raw ?? "").Split('/');
        if (parts.Length != 2) return false;
        var (owner, repo) = (parts[0], parts[1]);
        if (!OwnerRule.IsMatch(owner) || !RepoRule.IsMatch(repo) || repo is "." or "..") return false;
        address = new RepoAddress(owner.ToLowerInvariant(), repo.ToLowerInvariant());
        return true;
    }
}
