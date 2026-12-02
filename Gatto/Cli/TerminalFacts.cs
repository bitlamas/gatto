using Gatto.Core;
using Gatto.Core.Repos;

namespace Gatto.Cli;

//the two facts the terminal refusal reads, taken once at process start, and a harness sets its own so no test reads the real process
public sealed record TerminalFacts(bool SessionVariable, bool StdinRedirected)
{
    public static TerminalFacts Read() =>
        new(Environment.GetEnvironmentVariable(SessionIdentity.IdVariable) is not null, Console.IsInputRedirected);

    public bool Refuses => TerminalOnly.Refuses(SessionVariable, StdinRedirected);
}
