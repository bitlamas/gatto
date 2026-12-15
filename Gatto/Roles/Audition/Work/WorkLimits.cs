namespace Gatto.Roles.Audition.Work;

//what bounds one turn of a work task: the tokens the model writes, its rounds, its silences, one tool call, and the bytes kept of the files it left
internal sealed record WorkLimits(int TokenCap, int Rounds, TimeSpan FirstToken, TimeSpan Stall, TimeSpan Tool, long CopyBytes)
{
    //from measured runs, with a wide margin. the largest turn that was done wrote 24,938 tokens, another took 45 rounds, and no tool call of one ran past 28 seconds
    public static readonly WorkLimits Default = new(
        TokenCap: 60_000,
        Rounds: 150,
        FirstToken: TaskLimits.Default.FirstToken,
        Stall: TaskLimits.Default.Stall,
        Tool: TimeSpan.FromMinutes(3),   //never under 130 seconds, a shell call ends on its own terms in that time
        CopyBytes: 8L * 1024 * 1024);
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
