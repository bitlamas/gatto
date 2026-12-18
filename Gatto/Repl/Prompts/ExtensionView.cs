namespace Gatto.Repl.Prompts;

//one source discovery found, as the launch and the off flag left it: what the /extensions panel draws, built in Cli so Repl reads no extension type
public sealed record ExtensionView(
    string Name,
    bool On,   //the off flag's answer now
    bool Loaded,   //the script ran and committed at launch
    bool OffAtLaunch,   //gatto.json held it off, so it was never compiled this session
    string? Error,   //the first line of why it did not load, null when it loaded or was off
    bool ServesEndpoint,   //the session's endpoint is this source's, so it cannot be turned off
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Endpoints,
    bool RemovedHere = false,   //remove took it in this process, so it stays out and no toggle brings it back
    bool GoneFromDisk = false,   //it loaded and its file has left the folder since, so the launch's code still runs
    bool ChangedSinceLaunch = false,   //it loaded and its file hashes otherwise now, so the launch's code still runs
    bool AddedSinceLaunch = false,   //on disk and unknown to the launch, so it loads at the next one
    string? Origin = null,   //gatto for a vetted file, null when unknown
    bool Unaccepted = false);   //no origin vouches for it and no yes is on record at its bytes, so a launch does not run it
