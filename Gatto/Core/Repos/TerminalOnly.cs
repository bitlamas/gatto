namespace Gatto.Core.Repos;

//a fetch, an arm or a delete runs only for a person at a terminal: a session variable gatto inherited or a redirected stdin refuses it
public static class TerminalOnly
{
    //gatto sets the variable on every shell call of a session and never in its own environment, so seeing it is seeing a parent gatto
    public static bool Refuses(bool sessionVariable, bool stdinRedirected) => sessionVariable || stdinRedirected;
}
