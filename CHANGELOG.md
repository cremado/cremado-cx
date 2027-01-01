# Changes in Cremado CX

Newest first. A version is named after the official CX it is built on and Cremado's own number:
`0.19.0-cremado.2` is the second version on the official 0.19.0. What the official CX changed itself is in
[its own release notes](https://github.com/nwncxee/cx/releases).

## 0.19.0-cremado.4

Armour, clothes, hats and weapons remade in high resolution. The download is much bigger for it.

**New**

- Gear, for the server Haze: armour, belts, boots, gloves, cloaks, hats, helmets, packs, pipes, weapons and the plaid kilt are
  remade in high resolution, in the same dye colours. Many pieces are drawn new, with real leather, fur, cloth and metal. Only
  you see it, on everybody who wears the same pieces. It takes 1.1 GB. If you would rather have the old look, or play on another server, run `uninstall-gear.bat`:
  everything else stays.
- Hair on Haze keeps its own colour and its strands are cut clean. It comes with the gear.

CX itself is the same as in `0.19.0-cremado.3`, which is still there as the small download.

## 0.19.0-cremado.3

New icons in black and white, the sixth set of hotkeys on Ctrl and CapsLock, and the shadow of what you hold keeps up with you.

**New**

- Icons: 1,843 spell, feat, skill, effect and menu icons are drawn new, in black and white and much sharper. Items keep their
  own pictures and colours, scrolls included. If you would rather have the old ones, run `uninstall-icons.bat`: everything
  else stays.

**Changed**

- Quickbar: the sixth set of twelve buttons is fired with Ctrl and CapsLock held together, not with Ctrl and Shift any more.
  What is on it stays. The setting is called "Ctrl+Caps bar" now, and its keys can be changed in the quickbar settings.

**Fixed**

- The shadow of something you hold or wear no longer trails behind it and catches up with a jump as you walk. It happened
  with models that have a hidden part for their shadow, such as an umbrella.
- The installer finds the game by itself wherever it is: on any drive, from Steam, GOG or Beamdog's own launcher, or a copy in
  another folder. If it can't, a window asks for the game's folder. It also uses the user folder that Steam's launch options name.
- The installer no longer stops when Steam still lists a library on a drive that is not there.

## 0.19.0-cremado.2

A sixth set of hotkeys. NVIDIA DLSS is in the download, for RTX cards: choose it in the settings under Anti-aliasing.

**New**

- Quickbar: a sixth set of twelve buttons, fired with Ctrl and Shift held together. Its row hangs under the Ctrl set. Turn on
  "Ctrl+Shift bar" in the quickbar settings.

**Changed**

- The About page of the settings names NVIDIA DLSS while its files are there.

## 0.19.0-cremado.1

The first version on GitHub. It is the official CX 0.19.0 with everything [docs/fork-settings.md](docs/fork-settings.md) lists.
In the game it still calls itself `v0.19.0-2-gb14af22c`. From the next version on, the number shows there.

**New**

- Examine windows can be resized, open at the size you left them, and have a Close button.
- NVIDIA DLSS is in the download, for RTX cards. Choose it in the settings under Anti-aliasing. The official CX comes without it.
- Right-click "An ignored player said something." to read what they said, and again to hide it.

**Fixed**

- The line you type opens on top of a server window that covers the chat. Before, Enter did nothing there and the next letters
  went to the game as keys.
- A half-typed line survives a server window or a fade to black, and Escape closes it on a loading screen.
- Placed torches, candles and lanterns cast their shadows and no longer shine through walls. The official 0.19.0 takes them for
  spell effects.
- Surface maps load at the size their files hold, so clothes, hats and hair are sharp up close.
- Text over heads slides with the camera instead of jumping.
- Clicks and scrolling on an examine window no longer reach the chat behind it.
- What an ignored player says through the voice menu is hidden too.
