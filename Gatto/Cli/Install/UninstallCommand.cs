using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Roles.Serve;

namespace Gatto.Cli.Install;

//gatto uninstall: the consent, the removal, and the helper that clears the install folder once gatto has exited
internal static class UninstallCommand
{
    //the context, the read-only site and the irreversible acts are three records. the deeds stay out of the rendering record, or a reader takes it for output only
    internal static async Task<int> RunUninstallAsync(
        CommandContext? context = null, UninstallSite? site = null, UninstallActs? acts = null, TimeSpan? keyringQuiet = null)
    {
        var ctx = context ?? CommandContext.Production();
        //interactive only, it refuses without a terminal
        if (!ctx.Interactive)
        {
            Console.Error.WriteLine(
                "gatto uninstall needs a terminal it can ask questions in. Run it directly rather "
                + "than through a pipe or a script.");
            return 2;
        }

        var home = ctx.Home;
        var where = site ?? UninstallSite.Probe(home);
        var deeds = acts ?? UninstallActs.Production;
        var installDir = where.InstallDir;
        var quiet = keyringQuiet ?? KeyringQuiet;

        //the full banner, written after the refusal so a piped run's error is the only thing it writes
        var glyphs = CommandBanner.GlyphsFor(home);   //one glyph set per run, two painters must not disagree
        CommandBanner.Write(ctx.Out, ctx.Theme, "uninstall", glyphs: glyphs,
            stamp: ctx.Stamp);

        //the theme is resolved once, the surface and the prompter both take it from the context
        var cli = ctx.Surface();
        var ask = ctx.Prompter();

        //the screen offers to stop each running server, advice to run gatto serve stop afterwards is unfollowable once gatto is gone
        ServeManager? serve = null;
        IReadOnlyList<Gatto.Roles.Serve.RunningInfo> running = [];
        try
        {
            var cfg = GattoConfig.Load(home);
            serve = deeds.ManagerFor(home, cfg.LlamaServer ?? "");
            running = serve.Running();
        }
        catch (Exception) { } //no readable config means nothing to say about a server

        //the map is built from the same reads the deletion uses, a second set could disagree with what gets removed
        string? llamaServer = null;
        var models = new List<(string, string)>();
        try
        {
            var config = GattoConfig.Load(home);
            llamaServer = config.LlamaServer;
            var modelsDir = Path.Combine(home, "models");
            foreach (var id in Gatto.Roles.Models.Model.ListIds(modelsDir))
            {
                try { models.Add((id, Gatto.Roles.Models.Model.Load(modelsDir, id).Profile.ActivePath)); }
                catch (GattoConfigException) { } //a model whose profile will not load is skipped rather than failing the whole map
            }
        }
        catch (Exception) { } //a home with no readable config still has an exe and a PATH entry to remove

        //both consent screens go through SelectPrompt, nothing here asks for a typed y or n
        var consent = UninstallConsent.Ask(ask, home, running);
        if (consent is null)
        {
            cli.Say(UninstallConsent.NothingRemoved);
            cli.Close();
            return 0;
        }

        var deleteHome = consent.Value.DeleteHome;

        //a key another folder needs stays whatever the keyring says, so it isn't asked then
        Task<bool> KeyFor(Func<bool, bool> hasKey) => AskKeyringAsync(cli, quiet, () => hasKey(deleteHome && !where.Facts.LoginKeyShared));

        //the install facts come from the site probe. an absent exe or PATH entry prints no line, RemovesAnything is asked rather than assumed
        var install = where.HasLoginKey is { } hasKey ? where.Facts with { LoginKey = await KeyFor(hasKey) } : where.Facts;

        //the caller reads whether a weights file has no model row and passes the fact in, the map never reads the disk
        var map = Uninstall.Map(installDir, home, deleteHome, install, llamaServer, models,
            [.. running.Where(r => consent.Value.Stop.Contains(r.Model))],
            otherWeightFiles: Uninstall.HasUnnamedWeights(home, models));
        cli.Blank();
        //nothing is removed until the map and the PATH entry are in place, so gatto can always say what it did
        UninstallConsent.WriteMap(cli, map);

        //the sibling notice goes before the confirm, since it changes what a yes achieves. it stays outside the map, whose rows are all the confirm covers
        if (deleteHome && Uninstall.SiblingNotice(where.SiblingGattos) is { } sibling)
        {
            cli.Blank();
            cli.Say(sibling);
        }

        cli.Blank();

        //a yes that removes nothing is a confirmation not worth asking for, and the map above has already printed
        if (!Uninstall.RemovesAnything(map))
        {
            cli.Say("there is nothing to remove. This gatto is not installed on this machine.");
            cli.Close();
            return 0;
        }

        //the confirm covers the map printed above
        if (!UninstallConsent.Confirm(ask))
        {
            cli.Say(UninstallConsent.NothingRemoved);
            cli.Close();
            return 0;
        }

        //the stops come before anything is removed, in the records' order, and each one declined names its running server
        foreach (var server in running)
        {
            //a stop writes through the writer it is handed, so it gets ServeLines built over this screen's layer
            if (serve is not null && consent.Value.Stop.Contains(server.Model))
                serve.Stop(server.Model, new ServeLines(cli, glyphs));
            else
                cli.Say(UninstallConsent.LeftRunning(server));
        }

        //the hooks of this install end before anything is removed, since gatto is leaving, and each wait is bounded by the deed itself
        deeds.EndInboxHooks(home);

        //remove the PATH entry first, so a failure here leaves an installed gatto rather than a dangling entry. the outcome is captured for the sentence below
        var pathRemoved = false;
        if (install.OnPath)
        {
            if (deeds.RemovePathEntry(installDir) is { } pathProblem)
                Console.Error.WriteLine("! " + pathProblem);
            else
                pathRemoved = true;
        }

        if (deleteHome)
        {
            //every entry that would not go is reported on its own line. the keep set from the map is passed to the delete, so the weights files it promised stay
            var treeFailures = deeds.RemoveTree(home, Uninstall.KeptUnder(map, home));
            foreach (var failure in treeFailures)
                Console.Error.WriteLine($"! couldn't remove {failure.Path}: {failure.Why}");

            //the notice is added on top of the per-entry failures above
            if (Uninstall.PartialRemovalNotice(home, treeFailures, where.SiblingGattos) is { } note)
                cli.Say(note);

            if (map.Any(i => i.Kind == OwnedKind.LoginKey && i.Removed)) await RemoveLoginKeyAsync(cli, home, deeds, quiet);
        }

        //the off-PATH sentence is said only when the entry was really removed, and it goes through cli.Say like the rest
        if (pathRemoved) cli.Say("gatto is off your PATH.");
        if (install.ExePresent)
        {
            cli.Say(OsWords.Say("the program file removes itself as this exits.", "removing the program file."));
            deeds.ArmSweeper(installDir, install.UnpackedHeld ? null : install.Unpacked);
        }
        //the closing row for the banner above, on every path that printed one
        cli.Close();
        return 0;
    }

    //long enough that a keyring that answers at once brings no row
    private static readonly TimeSpan KeyringQuiet = TimeSpan.FromMilliseconds(800);

    //a locked keyring asks for its password in a window of its own, so the terminal says what it waits for
    private static async Task<T> AskKeyringAsync<T>(CliSurface cli, TimeSpan quiet, Func<T> ask)
    {
        var answer = Task.Run(ask);
        await Task.WhenAny(answer, Task.Delay(quiet));
        if (!answer.IsCompleted) cli.Say("waiting for your keyring.");
        return await answer;
    }

    //the key goes after the logins it opens, and stays when one of them would not go
    private static async Task RemoveLoginKeyAsync(CliSurface cli, string home, UninstallActs deeds, TimeSpan quiet)
    {
        if (ExtensionSecrets.AnyIn(home))
        {
            Console.Error.WriteLine($"! {KeyringSeal.Label} stays in your keyring: {Path.Combine(home, "secrets")} still holds logins it opens");
            return;
        }
        if (await AskKeyringAsync(cli, quiet, deeds.RemoveLoginKey) is not { } why) return;
        Console.Error.WriteLine($"! couldn't remove {KeyringSeal.Label}: {why}");
        cli.Say("it is still in your keyring. Remove it in the keyring's own program.");
    }

    //what SelfInstall.RemoveFrom does, for a shell that waits for this process to end, since Windows deletes no running program
    internal static string RemovalScript(int pid, string dir)
    {
        static string Quoted(string path) => "'" + path.Replace("'", "''") + "'";
        return $"Wait-Process -Id {pid} -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 300; "
            + $"Remove-Item -LiteralPath {Quoted(SelfInstall.ExeIn(dir))} -Force -ErrorAction SilentlyContinue; "
            + $"Get-ChildItem -LiteralPath {Quoted(dir)} -Filter '{SelfInstall.AsidePrefix}*' -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; "
            + $"try {{ [IO.Directory]::Delete({Quoted(dir)}) }} catch {{ }}";
    }

    //a detached shell waits for this process to exit, a running image cannot delete itself. armed last, and best-effort, a failed sweeper leaves one file behind
    internal static void ArmSweeper(string installDir, string? unpacked)
    {
        try
        {
            //a running program's file can be deleted on Linux, so no helper has to wait for the exit
            if (!OperatingSystem.IsWindows())
            {
                SelfInstall.RemoveFrom(installDir);
                if (unpacked is not null) Directory.Delete(unpacked, recursive: true);
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoProfile -WindowStyle Hidden -Command "
                    + $"\"{RemovalScript(Environment.ProcessId, installDir)}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception)
        {
            Console.Error.WriteLine($"! couldn't remove {installDir} automatically. Delete it by hand.");
        }
    }
}
