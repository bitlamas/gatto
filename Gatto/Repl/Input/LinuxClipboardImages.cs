using System.Diagnostics;
using Gatto.Core;
using Gatto.Terminal;

namespace Gatto.Repl.Input;

//reads an image off the desktop's clipboard through wl-paste on Wayland or xclip on X11, the two programs every distribution packages
internal sealed class LinuxClipboardImages : IClipboardImageNative
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly string[] Pictures = ["image/png", "image/jpeg", "image/gif", "image/bmp"];

    internal delegate byte[]? Runner(string program, string[] args);

    private readonly Runner _run;
    private readonly (string Program, string[] List, Func<string, string[]> Read)? _tool;
    private string? _picture;

    public LinuxClipboardImages() : this(Run, Environment.GetEnvironmentVariable, PathTool.Find) { }

    internal LinuxClipboardImages(Runner run, Func<string, string?> environment, Func<string, string?> find)
    {
        _run = run;
        bool Has(string name) => environment(name) is { Length: > 0 };
        if (Has("WAYLAND_DISPLAY") && find("wl-paste") is { } wl)
            _tool = (wl, ["--list-types"], type => ["--no-newline", "--type", type]);
        else if (Has("DISPLAY") && find("xclip") is { } x)
            _tool = (x, ["-selection", "clipboard", "-o", "-t", "TARGETS"], type => ["-selection", "clipboard", "-o", "-t", type]);
    }

    //the status row asks on every refresh, and each answer here would start a program, which on some desktops also takes the focus. so it offers no hint
    public ClipboardImageKind Hint() => ClipboardImageKind.None;

    public string? Missing => _tool is null ? "pasting an image needs wl-clipboard on Wayland or xclip on X11, installed and in a desktop session" : null;

    public ClipboardImageKind Available()
    {
        if (_tool is not { } tool || _run(tool.Program, tool.List) is not { } listed) return ClipboardImageKind.None;
        var types = Text(listed).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        //a copied file comes first here, file managers offer its icon or preview as an image beside it
        if (types.Contains("text/uri-list") && ReadFileDrop().Count > 0) return ClipboardImageKind.FileDrop;
        _picture = Pictures.FirstOrDefault(types.Contains);
        return _picture is not null ? ClipboardImageKind.Png
            : types.Any(t => t.StartsWith("image/", StringComparison.Ordinal)) ? ClipboardImageKind.DibOnly
            : ClipboardImageKind.None;
    }

    //the type found last, and the caller reads the real format off the bytes
    public byte[]? ReadPng() => _tool is { } tool && _picture is { } type ? _run(tool.Program, tool.Read(type)) : null;

    public IReadOnlyList<string> ReadFileDrop()
    {
        if (_tool is not { } tool || _run(tool.Program, tool.Read("text/uri-list")) is not { } list) return [];
        return [.. Text(list).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null)
            .OfType<string>()];
    }

    private static string Text(byte[] bytes) => System.Text.Encoding.UTF8.GetString(bytes);

    //null for a program that fails, hangs or sends more than an image is
    private static byte[]? Run(string program, string[] args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start)!;
            p.StandardInput.Close();
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var read = Task.Run(() => Bounded(p.StandardOutput.BaseStream));
            if (!read.Wait(Patience) || read.Result is null || !p.WaitForExit(1000))
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }   //it ended by itself
                return null;
            }
            return p.ExitCode == 0 ? read.Result : null;
        }
        catch (Exception) { return null; }   //a paste that cannot read shows a message rather than crash
    }

    private static byte[]? Bounded(Stream from)
    {
        using var all = new MemoryStream();
        var buffer = new byte[81920];
        for (int n; (n = from.Read(buffer)) > 0;)
        {
            if (all.Length + n > MaxBytes) return null;
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }
}
