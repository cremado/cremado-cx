# Cremado CX

Cremado's own version of [NWNCX:EE (CX)](https://github.com/nwncxee/cx), the client extender for Neverwinter Nights: Enhanced
Edition. CX replaces the game's renderer and adds to its chat, quickbar and other windows. This version is built on the official
v0.19.0 and comes with NVIDIA DLSS for RTX cards. It is kept apart from the official project, which has no part in it.

**[Download the latest version](https://github.com/cremado/cremado-cx/releases/latest)** for Windows, or read
[what changed in each version](../CHANGELOG.md).

Looking for the official CX? [It is here](https://github.com/nwncxee/cx/releases/latest).

## What it does beyond the official CX

- **NVIDIA DLSS** is in the download, for RTX cards. The official CX comes without it. AMD's FSR 3.1 runs on every card.
- **Quickbar:** three more sets of twelve buttons, on CapsLock, Alt and Ctrl+CapsLock, and frames that group the buttons by colour.
  They are off until you turn them on in the settings.
- **Examine windows** can be resized and have a Close button.
- **Light:** soft shadows from lamps, shadows from the lights people carry, and faces that hats and hair don't darken.
- **Picture:** clothes, hats and hair stay sharp up close, and creatures keep their detail far away.
- **Icons:** the spell, feat, skill, effect and menu icons are drawn new, in black and white and much sharper. Items keep
  theirs. If you would rather have the old ones, `uninstall-icons.bat` takes only these out.
- **Gear:** on the server Haze, armour, belts, boots, cloaks, hats, helmets, weapons and the plaid kilt are drawn new in
  high resolution, in the same dye colours. `uninstall-gear.bat` takes only these out. Without them, the small download is
  [0.19.0-cremado.3](https://github.com/cremado/cremado-cx/releases/tag/v0.19.0-cremado.3).
- **Weather and sound:** every roof keeps the rain out, footprints show at every zoom, and a song ends with its area.
- **Off here, on in the official CX:** seeing past the fog, and selling to a merchant with one click.
- **Chat:** the line you type opens on top of a server window. You can also ignore a player, and read what they said with a
  right-click.

[Every setting this version adds](../docs/fork-settings.md)

## Install

You need Windows 10 or 11, Neverwinter Nights: Enhanced Edition from Steam, GOG or Beamdog at game version **8193.37-17**, and a
graphics card with an up-to-date Vulkan driver.

1. Download `Cremado-CX-<version>.zip` from the [latest release](https://github.com/cremado/cremado-cx/releases/latest).
2. Close the game.
3. Unzip the whole folder, not only `install.bat`.
4. Double-click `install.bat`. It finds the game by itself, on any drive, and puts seven files beside `nwmain.exe`, and the icons
   and the gear into `Documents\Neverwinter Nights\development`. If a file of the same name is there already, the installer keeps it and
   puts it back when you uninstall.
5. Start the game as usual. A line of credits in the top left corner of the main menu means CX is running.

It looks where Steam, GOG and Beamdog's own launcher keep their games, then through your drives. If it still can't find yours, a
window opens: choose the game's folder in it. Or open a command prompt in the unzipped folder and name it:

```
install.bat "D:\SteamLibrary\steamapps\common\Neverwinter Nights"
```

**Your antivirus may object.** CX loads into the game as `version.dll`. Some malware uses the same trick, and this build isn't
signed. Install it only if you trust where it came from. If the antivirus removes the file, add `version.dll` in the game's
`bin\win32` folder to its exclusions.

**To check the download,** compare its SHA-256 with the one in the release notes. In PowerShell:

```
Get-FileHash "Cremado-CX-<version>.zip"
```

## Update

Download the new version and run its `install.bat`. Your settings stay as they are.

When CX says in the game that an update is available, it means the official CX. Installing that one replaces this version.

## Go back, or uninstall

- **Only the icons, or only the gear:** run `uninstall-icons.bat` or `uninstall-gear.bat`. Everything else stays.
- **To an older version:** run that version's `install.bat`. Every version stays under
  [Releases](https://github.com/cremado/cremado-cx/releases). Versions before `0.19.0-cremado.4` know nothing of the gear, and versions
  before `0.19.0-cremado.3` nothing of the icons: run `uninstall-gear.bat` and `uninstall-icons.bat` first if you don't want to keep them.
- **To what you had before:** run `uninstall.bat`. If the official CX was there, it comes back. Settings you had before the first
  install stay.

## Settings

Type `/settings` in the chat, or click the gear at the lower left of the main menu. CX keeps your settings in
`Documents\Neverwinter Nights\cx.cfg`.

The picture is upscaled with AMD's FSR 3.1, which runs on any card. On an NVIDIA RTX card you can choose **NVIDIA DLSS** instead,
in the settings under Anti-aliasing. Its files are in the download.

## When the game gets an update

CX works with one exact version of the game, and the installer refuses any other. When Steam or GOG updates the game, run
`uninstall.bat` and wait for a new version here.

## When something goes wrong

CX writes a log, `Documents\Neverwinter Nights\logs\cx.log`. Read through it before you send it to anybody, because it can name
folders on your PC. Problems with this version aren't the official project's to solve.

## Version numbers

`0.19.0-cremado.4` is the fourth version built on the official CX 0.19.0. The last number starts again at 1 with each new official
version. Every version has a tag, notes and a download under [Releases](https://github.com/cremado/cremado-cx/releases), and the
About page of the settings says which one you have.

## Build it yourself

[BUILDING.md](../BUILDING.md) has the steps. For DLSS, get NVIDIA's DLSS SDK and name its folder as `DLSS_SDK` in `local.env`
(see [local.env.example](../local.env.example)).

## License

MIT, as the official CX by Michał Piasecki and vickydotbat: see [LICENSE](../LICENSE). The libraries in the download have their
own licences, all in its `LICENSES.txt`. The official project's README is [here](../README.md).

The icons and the gear in the download are drawn after the pictures of Neverwinter Nights and of content made for it, which belong to their
owners. They aren't under the MIT licence.

NVIDIA DLSS in the download (`cx_dlss.dll` and `nvngx_dlss.dll`) isn't under the MIT licence. It is NVIDIA Corporation's, and may be
used and passed on only under the NVIDIA RTX SDKs License in `LICENSES.txt`, as part of Cremado CX, on NVIDIA cards. NVIDIA, NVIDIA
RTX and DLSS are trademarks of NVIDIA Corporation.

Not affiliated with, sponsored or endorsed by Beamdog or NVIDIA.
