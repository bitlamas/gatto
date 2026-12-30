# Install

gatto is one file, for Windows 10 and 11, 64-bit. There is no installer to download. For Linux, see gatto on Linux (linux.md).

1. Download the zip of the latest release (https://github.com/bitlamas/gatto/releases/latest) from GitHub.
2. Right-click the zip, choose **Properties**, tick **Unblock** and press **OK**. Then extract `gatto.exe` into any folder.
3. Run it, with a double-click or from a terminal. On a PC with no model yet, it opens setup (first-run.md).

Near its end, setup asks **Should gatto install itself?** If you say yes, it copies the file to `%LOCALAPPDATA%\Programs\gatto\` and adds that folder to your own PATH. Open a new terminal, and `gatto` works in any folder. It needs no administrator permission. If you say no, run it from where it is. Only an installed gatto can update itself (update.md).

## Windows shows a warning

A blue box says **Windows protected your PC**. Choose **More info**, then **Run anyway**. Windows shows it because gatto has no code signing certificate, which is a yearly fee. It does not mean Windows found something in the file. To be sure of the file, compare its sha256 with the one on the release page before you extract it:

```
Get-FileHash .\gatto-*-win-x64.zip -Algorithm SHA256
```

## The file is gone after the download

Windows Defender can put `gatto.exe` in quarantine, because one file that holds a whole program looks to it like an archive that extracts itself. Open **Windows Security**, then **Protection history**, and restore it there.

## Remove it

`gatto uninstall` asks what to remove, and takes gatto off your PATH (uninstall.md).
