<p align="center">
  <img src="docs/assets/banner.svg" alt="mccel: Raw Accel in your terminal" width="100%">
</p>

<p align="center">
  <a href="https://github.com/SCFO-DE/mccel/releases/latest"><b>Download</b></a> ·
  <a href="https://scfo-de.github.io/mccel/">Website</a> ·
  <a href="#install">Install</a> ·
  <a href="#keys">Keys</a> ·
  <a href="#build-from-source">Build</a> ·
  <a href="https://github.com/RawAccelOfficial/rawaccel">Original Raw Accel</a>
</p>

---

**mccel** is a small, keyboard-first front end for the [Raw Accel](https://github.com/RawAccelOfficial/rawaccel) mouse acceleration driver. It runs in your terminal, draws your curve live and keeps out of your way:

- **Opening it turns your curve on.** Edits go live as you type. No Apply button.
- **Closing the window keeps it running** in the tray. A green icon means your curve is on.
- **Quitting from the tray makes your mouse raw again**, like nothing was ever running. mccel reads the driver back to check, and only then says it is off.

It uses the official, signed Raw Accel driver and the same curve math as the official app. mccel adds no driver of its own and never changes how the driver works.

<p align="center">
  <img src="docs/assets/screen-curve.svg" alt="The mccel curve screen: status RUNNING, the profile's settings on the left, the sensitivity chart on the right" width="100%">
</p>

## What you get

| | |
|---|---|
| **Live chart** | Sensitivity, velocity or gain (press `M`). While your curve runs, a dot shows where your hand is on it. If something else turns it off, the chart says so. |
| **Every Raw Accel curve** | Off, linear, classic, power, natural, jump and synchronous, with gain and each curve's own settings, plus sensitivity, Y/X ratio and rotation. |
| **Profiles** | As many as you like. Switch them from the tray without opening the window. Per mouse: DPI, polling rate, or no acceleration at all. |
| **Share codes** | `C` copies your curve as a short code; `V` pastes one from a friend. |
| **Your old settings** | On first start mccel reads your Raw Accel 1.7 `settings.json`. It only reads that file and never changes it. |
| **Tools** | cm/360 for your game and DPI, a sensitivity converter (`:match cs2 1.1`), a real polling-rate test (`:hz`) and a DPI check. |
| **Safe by default** | If the tray crashes or is killed, a tiny guard process makes the mouse raw. Signing out of Windows does the same. |
| **Backups and updates** | One-file backups of everything. Installed copies update themselves from this repo's releases. |

## Install

1. **Install the Raw Accel driver** from the official [Raw Accel 1.7.1 release](https://github.com/RawAccelOfficial/rawaccel/releases/tag/v1.7.1) (run `installer.exe`, then restart). mccel talks to this driver; it does not ship one.
2. **Install mccel** from the [latest release](https://github.com/SCFO-DE/mccel/releases/latest) (`mccel-win-Setup.exe`). Windows SmartScreen may warn the first time, because the installer is not code-signed. Choose **More info → Run anyway**.
3. Open **mccel** from the Start menu. Your curve is on as soon as the window shows **● RUNNING**.

To uninstall, quit mccel from the tray, then remove it in Windows **Settings → Apps**. The Raw Accel driver stays until you remove it with the official uninstaller.

> Using the official Raw Accel app as well? Use one at a time. Both write to the same driver, and the last one to write wins.

## Keys

<p align="center">
  <img src="docs/assets/screen-help.svg" alt="The mccel help overlay listing every key and command" width="100%">
</p>

| Key | Does |
|---|---|
| `↑` `↓` | Move |
| `←` `→` | Change a value |
| `0`–`9` | Type a value; `Enter` saves, `Esc` cancels |
| `Tab` / `1`–`5` | Pages: curve, profiles, devices, tools, settings |
| `U` | Undo |
| `M` | Sensitivity / velocity / gain chart |
| `C` `V` | Copy / paste a share code |
| `Q` | Close the window; your curve keeps running in the tray |
| `:` | Type a command, e.g. `:sens 1.2`, `:curve natural`, `:profile valorant`, `:hz` |

From a script or shortcut:

```text
mccel apply        send the saved settings to the driver and exit
mccel stop         make the mouse raw
mccel status       is the driver running a curve? (read only)
mccel use NAME     switch to a profile
mccel close        close the window and tray, and stop
```

## Does it work with anti-cheat?

mccel only sends settings to the official Raw Accel driver, the same way the official app does. On anti-cheat, read the [Raw Accel FAQ](https://github.com/RawAccelOfficial/rawaccel/blob/master/doc/FAQ.md). mccel makes no promises beyond it.

## Build from source

You need Windows 10 or 11 (x64), the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), and Visual Studio 2022 or its Build Tools with **Desktop development with C++** and **C++/CLI support** (for the `wrapper` project).

```powershell
$msbuild = "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
& $msbuild tray\RawAccel.Tray.csproj /restore /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:SolutionDir=$PWD\ /p:PublishDir=$PWD\publish\
& $msbuild terminal\RawAccel.Terminal.csproj /restore /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:SolutionDir=$PWD\ /p:PublishDir=$PWD\publish\
```

`publish\mccel.exe` is the app. The tests never touch your real driver. They run against a fake one:

```powershell
& $msbuild terminal-tests\terminal-tests.csproj /restore /t:Build /p:Configuration=Release /p:Platform=x64 /p:SolutionDir=$PWD\
$env:RAWACCEL_NO_DRIVER = "1"; dotnet vstest terminal-tests\bin\x64\Release\net8.0-windows\terminal-tests.dll
```

The pictures in this README come from the real app: [`docs/tools/screenshot.py`](docs/tools/screenshot.py) renders a screen with `--render` and draws it as SVG.

### Where things are

| Folder | What it is |
|---|---|
| `terminal/` | mccel itself (`mccel.exe`): the screens, chart, keys and driver calls |
| `tray/` | The tray icon (`mccel-tray.exe`), the crash guard and sign-out cleanup |
| `terminal-tests/` | Tests, run against a fake driver |
| `userspace-backend/`, `wrapper/`, `common/` | From Raw Accel: settings model, curve math and the driver interface |
| `driver/`, `grapher/`, `writer/`, … | The original Raw Accel driver and apps, unchanged |

## Credits

mccel is built on **[Raw Accel](https://github.com/RawAccelOfficial/rawaccel)** by a1xd, Jacob Palecki and the [Raw Accel contributors](https://github.com/RawAccelOfficial/rawaccel/graphs/contributors). The driver, the curve math and the settings model are theirs. mccel adds a terminal front end and a tray. Please support and star the original project. mccel is an independent project and is not affiliated with or endorsed by the Raw Accel team.

Released under the [MIT License](LICENSE), like Raw Accel.
