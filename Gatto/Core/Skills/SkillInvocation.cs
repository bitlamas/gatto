using Gatto.Core.Client;

namespace Gatto.Core.Skills;

//the texts a skill invoked by name sends, draws and leaves behind a compaction
public static class SkillInvocation
{
    public const string ArgumentsToken = "$ARGUMENTS";

    //the head names the file and its folder, the body follows, and the argument goes in for each token or on a last line of its own, never twice
    public static string Message(Skill skill, string argument)
    {
        var typed = argument.Trim();
        var head = $"instructions to follow for {skill.Name}, from {skill.Path}. the files they name are in that file's folder.";
        var body = skill.Body.Trim('\n');
        if (body.Contains(ArgumentsToken, StringComparison.Ordinal)) return head + "\n\n" + body.Replace(ArgumentsToken, typed, StringComparison.Ordinal);
        return typed.Length == 0 ? head + "\n\n" + body : head + "\n\n" + body + "\n\nargument the user typed: " + typed;
    }

    //the mark the record carries, an argument only when one was typed
    public static SkillMark Mark(Skill skill, string argument) =>
        new(skill.Name, skill.Path, argument.Trim() is { Length: > 0 } a ? a : null);

    //the command a skill answers to, its name after the slash
    public static string Command(string name) => $"/{name}";

    //the one row the screen draws for the record, the line as the user typed it
    public static string Row(SkillMark mark) => mark.Argument is { } a ? $"/{mark.Name} {a}" : $"/{mark.Name}";

    //what a compaction keeps in place of the message, so a model compacted inside a skill reads the file again rather than carrying its body
    public static string Kept(SkillMark mark)
    {
        var line = $"the user invoked {mark.Name}. its instructions are in {mark.Path} and no longer in this conversation.";
        return mark.Argument is { Length: > 0 } a ? line + "\n\nargument the user typed: " + a : line;
    }
}
