namespace Gatto.Roles.Audition.Work;

//what bounds one turn of a work task: the tokens the model writes, its rounds, its silences, one tool call, and the bytes kept of the files it left
internal sealed record WorkLimits(int TokenCap, int Rounds, TimeSpan FirstToken, TimeSpan Stall, TimeSpan Tool, long CopyBytes)
{
    //provisional: the token cap, the rounds, the tool time and the copy are placeholders until measured runs set them
    public static readonly WorkLimits Default = new(
        TokenCap: 60_000,
        Rounds: 150,
        FirstToken: TaskLimits.Default.FirstToken,
        Stall: TaskLimits.Default.Stall,
        Tool: TimeSpan.FromMinutes(10),   //never under 130 seconds, a shell call ends on its own terms in that time
        CopyBytes: 64L * 1024 * 1024);
}

//which allowance cut the turn, or None when nothing did
internal enum WorkStop
{
    None,

    //the model wrote past the token cap
    Tokens,

    //nothing came from the server for the whole allowance
    Stall,

    //the turn took as many rounds of calls as it may
    Rounds,

    //one tool call ran past its allowance
    Tool,
}
