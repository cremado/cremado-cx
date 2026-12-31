# Settings this fork adds

What the fork declares on top of CX v0.19.0. The full help of each setting is in its declaration and in the settings window.
A star marks a setting with a row in that window. The others are typed in chat (`/shadow dynsoft 0`) or written in `cx.cfg`
(`shadow.dynsoft=0`). "Restart" means it is read once, at launch.

## Core

| Setting | Default | What it does |
|---|---|---|
| `general.cmdfile` | on | Runs render settings from `cx_cmd.txt` beside `cx.cfg`, one per line as typed in chat, and answers in `cx_cmd.out`. Only number and on/off settings of the render groups, plus `/alloy consts` and `/shadow movers`, which write to the log. Needs `general.commands` on. |
| `general.fpscap` | 0 (off) | CX's own frame cap: an even 1/N s grid held by a timer and a short spin. Keep the game's limiter off or above it. Loading screens run free. |
| `general.bggc` | on | A load's garbage is collected beside the game, never by stopping it in play unless the PC is short of memory. The compaction waits for a hold (a loading screen, no module). Off: v0.19.0's rule. |
| `general.settlequiet` | on | The collection after a load waits for a quiet moment: focus lost, a loading screen, a menu. Past its growth bound it still runs in play. |
| `general.spikeledger` | on | The `[spikes]` log line: every ten seconds, the frames over 16.7 ms with where their time went, and the slow engine loads by name. |
| `general.fastcores` | off | Holds the main thread on the cores Windows ranks fastest. For hybrid Intel processors. |
| `ui.atlasasync` | on | The settings window's text is baked in the background, not on the frame that opens it. |

## Quickbar

The fork's extra sets work with the CX quickbar and live on this computer, for each character (`quickbar.set4…` to
`quickbar.set6…`, `quickbar.finger…`).

| Setting | Default | What it does |
|---|---|---|
| `quickbar.caps` *, `quickbar.alt` * | off | A fourth set of twelve buttons fired with CapsLock held, and a fifth fired with the left Alt held. |
| `quickbar.ctrlshift` * | off | A sixth set of twelve buttons fired with Ctrl and CapsLock held together, in a row under the Ctrl set. It is named after the keys it had first, Ctrl and Shift. |
| `quickbar.capskeys` *, `quickbar.altkeys` *, `quickbar.ctrlshiftkeys` * | CapsLock, Alt, and Ctrl and CapsLock, with F1 to F12 | Their keys. |
| `quickbar.groups` *, `quickbar.group1` to `group4` * | off | Frames every three buttons in one colour, the same four colours in every set. |
| `quickbar.setbreak` * | off | A black bar where one set ends and the next begins. |
| `quickbar.heldset` *, `quickbar.dim` * | off, 0.3 | Dims the sets your keys don't fire right now, and by how much. |
| `quickbar.ringslot` * | off | A ring put on the bar asks for its slot, 1 or 2, and always goes there. |
| `quickbar.compassbox` *, `quickbar.compasstypeface` * | on, default | A square compass under the bar's last button when an extra set lifts the bar over the game's compass, or over that button when the sixth set has the place under it, and its font. |
| `quickbar.compassshare` * | off | Keeps the camera's heading in shared memory for a HUD program on this computer. Nothing is sent anywhere. |

Kept against upstream, with no setting:

- An item dragged out of the game's own inventory and let go over a CX window, or over a chat window's frame, goes back where it was.
  Upstream lets it fall through to the world, which drops it, offers it in a trade or, a potion, drinks it.
- A hotkey pressed while the portrait menu or the ring menu is open closes the menu and fires.

## Examine windows

| Setting | Default | What it does |
|---|---|---|
| `examine.closebutton` | on | A Close button at the lower right of each window, where the game's own panel has it. |

- An edge or a corner drags a window to another size, and every examine opens at the size the last one was left at. `Reset positions and size` undoes it.
- The cross and the pin answer down to the foot of the title bar, and a click that moves nothing saves nothing.
- A press or a wheel notch on an examine window never reaches a chat window it covers.

## Camera

| Setting | Default | What it does |
|---|---|---|
| `<mode>.overwindows` * | on | Top-down: a middle-drag that starts over a game window or a CX window still turns the camera. A server's own windows keep their presses. |

## Picture

| Setting | Default | What it does |
|---|---|---|
| `alloy.seethrough` * | off | Creatures the game draws half see-through draw that way. Off, they are solid, except your own character. |
| `alloy.contentshaders` | off, restart | Takes `cx_*.shd` from haks, NWSync and the module too. Off, only from your own folders. See `docs/shader-overrides.md`. |
| `alloy.borderdark` | on | Upstream's darkening of the tiles past the area's edge. Off leaves the ring to a `cx_fog` override, which finds the area's size in `uBorderBox.xy` by day and by night. |
| `alloy.bubbleglide` | on | Overhead text slides while the camera turns instead of jumping a few pixels at a time. |
| `alloy.dragscale` | on | The icon you drag sits on the pointer at any UI scale. |
| `alloy.iconlayers` | on | A three-part item icon whose parts are missing shows its default icon, not black squares. |
| `alloy.wholemaps` | on, restart | Normal, specular, roughness and height maps load at the size their files hold. Off is v0.19.0's rule: none larger than 1024. |
| `alloy.plteyes` | on, restart | Heads keep their eyes when drawn small: the smaller copies of a head's texture keep its tattoo layers. |
| `alloy.pltpunch` | on, restart | A dyed piece marked punchthrough stays solid in a see-through dye. |
| `alloy.kiltcloak` | on, restart | Tells a material that declares `kiltCloak` which cloak its wearer has on. |
| `alloy.washtie` | on | Flat sheets lying on one another keep one order. |
| `alloy.glowrate` | 4 | Additive glow lit by lamps shades once per 4x4 pixels. 1 is every pixel. |
| `alloy.asyncpairs` | on | A part whose own shader places it or cuts it (a kilt, hair, a plume) stays out of the picture until that shader is built, for 60 seconds in view at most, instead of drawing plain. Off is v0.19.0's rule. |
| `alloy.allocpool` | on | The log's seat census reuses its tables. No pixel changes. |
| `alloy.clicklog` | on | One `[click]` line for each press on the world or a CX window, in `cx.log` and `clicks.log`. |
| `lod.creatures` | on, restart | Creatures and what they wear draw their full mesh at every distance. |
| `lightmap.scratchkeep` | on | Keeps the lightmap bake's working memory between bakes. |
| `particles.fogslab` | 10 | Metres of fog each weather fog card stands for. 0 is the engine's own fade. |
| `anim.piecebind` | on | Grafted body pieces remember the nodes that drive them. No pixel changes. |

## Shadows and lamps

| Setting | Default | What it does |
|---|---|---|
| `shadow.dynsoft` | on | Creature shadows from lamps are as wide and soft as their distances make them. |
| `shadow.dynfloor` | 0.5 | How much of a lamp still reaches the shadow a creature casts from it on walls and floors. |
| `shadow.dynlog` | on | Names in the log what casts strong lamp shadows. |
| `shadow.dyncap` | 0 | How many lamps may redraw moving shadows in one frame. 0 is no limit: the `shadow.dynfull` (12) nearest redraw every frame, the rest every other frame. 8 is v0.19.0's own schedule, in which a shadow can trail its creature by four frames or more. |
| `shadow.nightfill` | 0.1 | The share of moonlight a surface in a moon shadow still takes. |
| `shadow.headskin` | 0.25 m | A head never shadows its own face. |
| `shadow.headself` | 0.08 m | Hair and beards marked shadow 0 cast from this far beyond themselves, so not on the skin under them. |
| `shadow.hatself` | 0.15 m | Hats skip their wearer's face the same way. |
| `shadow.meshflags` | hidden | Which of a model's own shadow flags count: off, hidden, heads or all. |
| `shadow.stocklight` | on | Lamps cast from the stock game's shadow origin, by their live shadow flag. |
| `shadow.carried` | on | Lights a creature carries cast shadows. |
| `shadow.fadecast` | off | A roof the camera fades out stops casting. |
| `shadow.hysteresis` | 0.25 | A lamp with a shadow keeps it until another is this share nearer. |
| `shadow.zoomfit` | 1.25 | Zoomed in, the sharpest sun cascade shrinks to this many times the camera's distance. |
| `shadow.biasfit` | on | The sun's depth bias follows its cascade's texel. |
| `shadow.opacity` | 0 | How much the area's Shadow Opacity lightens sun and moon shadows. |
| `shadow.floorscale` | 0 | How much a dark area lowers `shadow.floor`. |
| `light.carrycap` | 1.5 | The brightest a carried light makes what is nearest it, as a multiple of its colour. 0 is no ceiling. |
| `light.carrywrap` | off | Carried lights wrap round the body that carries them. |
| `light.darktest` | on | Darkvision's darkness test measures as the stock game does. |
| `light.bincapauto` | off | On is v0.19.0's own rule: in an area with 73 lamps or more each small part of the view keeps only its 32 strongest, from 209 only 24. It acts with `light.bincap` at 0. Off, 0 is every lamp; water, fog and see-through surfaces take the 64 strongest where more meet (`alloy.clustercap`). |

Kept against upstream, with no setting:

- A creature's see-through edges, a cloak's fur for one, are lit with the rest of the creature. Upstream lights them with the leaves,
  where the rules for a head's and a hat's own shadow are missing.

## Image and weather

| Setting | Default | What it does |
|---|---|---|
| `post.aa` = `dlss` * | FSR 3.1 | NVIDIA DLSS as one more anti-aliaser, on an RTX card. Anywhere else FSR 3.1 draws. |
| `post.dlssmode` * | Balanced | The size of the frame DLSS rebuilds from. |
| `post.dlsspreset` | auto | NVIDIA's model, pinned: K, J, L, M, or its default. |
| `post.dlssmip` | 0 | Extra texture sharpening under DLSS, down to -1. |
| `post.dlssautoexp` | on | DLSS measures the exposure itself. |
| `post.dlssext` | on, restart | Opens Vulkan with the extensions DLSS needs. |
| `post.dlssfxmv` | on | A moving see-through effect tells DLSS its own motion only where it covers half the pixel, and elsewhere the motion of what stands behind it. |
| `post.dlssskymv` | on | DLSS is told how the sky moves. |
| `post.dlssskypx` | 1.72 | The size of the sky's own pixel under DLSS, in screen pixels. 0 is off. |
| `post.fold` | on | Gamma and vibrance run inside the resolve. |
| `weather.puddlelayer` | on | The ground shows through standing water. |
| `weather.coverall` | on | Every roof shelters from the rain, whatever its shadow flag says. |
| `weather.snowenergy` | 1 | Sunlit snow takes the light a white surface would, and no more. |
| `weather.trackzoom` | on | Footprints are pressed and drawn as far as the camera sees. |

## Sound

| Setting | Default | What it does |
|---|---|---|
| `sound.songcarry` * | off | An area's music plays on through the load and fades out in the next area. Off, a song ends with its area. Rain and ambience carry on either way, by `sound.crossfade`. |

Kept against upstream, with no setting: the overhead sky view (`light.sky`, shade under cover) is made outdoors whether the sun has
been seen or not. Upstream makes none in a session begun outdoors at night, nor on a dark night with no lamp or rain near.

## Chat

| Setting | Default | What it does |
|---|---|---|
| `chat.ignore` * | empty | Players whose talk, shouts, whispers, party chat, tells, voice menu lines and overhead speech are hidden. Right-click a portrait and pick Ignore: that adds `Character (account)`, which follows the player to any character of the account. On a server that hides accounts (it shows a random code, new at each restart) it adds the character's name while only that player online bears it, and otherwise the code, which holds until it changes. For a line whose player logged out it adds nothing and says so. A typed name hides a character or an account of that name. Lines from an account a portrait ignored are dropped as they arrive; any other match is only hidden, and × shows it again. A DM's lines always show. |
| `chat.ignorenote` * | on | Says "An ignored player said something." where the line would have been, at most once every 20 seconds for each player and channel. Right-click that line to read what they said there up to their next note, 64 lines at most, and again to hide it. |

Kept against upstream, with no setting:

- `/whisper`, `/shout` and `/party` mean `/w`, `/s` and `/p`. Upstream says such a line aloud as typed.
- A bare `/w`, `/s`, `/p` or `/tk` picks its channel when that channel stays selected (`chat.sticky*`), and says nothing.
  Any channel word with only spaces after it, `/dm ` too, picks its channel whether that one stays selected or not. Upstream sends an empty message.
  A bare `/dm` is sent, for a server's own command. A tab that does not show the picked channel keeps the one it has, and chat says so.
- With `chat.drafts` off, a line cut off by a lost focus comes back the next time typing opens there, in the same session. Esc still drops it.
- A line that comes back, a draft too, goes the way it was going. A whisper returns as `/w ...` when another channel is selected by then.
  A tell to a name that reaches another player by then returns as `/tp "account" ...`, for the one it was typed to.
- A server window over the chat never keeps you from typing: the line opens on top of it, and one already open is lifted over a window that comes
  later, until you send or leave it. A fade closes the line only after two seconds without a key. Upstream refuses the line or closes it, and
  the next letters are the game's keys.
- A click on the chat's text, away from the tabs, the gear, the typing line, the scrollbar and the portraits, goes to the world.
  A window with one tab is moved by its top 28 px strip.
- On a server that hides accounts, a tell from a portrait names the character while only that player online bears the name, and otherwise the code.
  For a line whose player logged out no tell starts, whoever bears the name now, and chat says so.

## Upstream settings with another default here

| Setting | Here | Upstream | Why |
|---|---|---|---|
| `vfog.farview` * | 0 | 300 m | Fog hides what it hid before. 300 m draws hills and trees far past the fog's end, which costs frames in a forest and shows more than other players see. |
| `vfog.top` * | 22 m | 15 m | v0.19.0's fog thins from lower down. With the view ending at the fog, 15 m would cut treetops off while they still show. |
| `store.quicksell` * | off | Shift + right-click | Nothing is sold by one click. |
| `store.multisell` * | off | on | With the game's own inventory it can sell another item of the same kind, and a part split off a stack drops to the ground when the backpack is full. |

## Gone since the v0.17.3 build

Upstream does this work itself now, or the code it sped up is gone. A line for one of these in `cx.cfg` is kept and ignored.

- `general`: `cmdprobes`
- `alloy`: `visbitmap`, `sceneskip`, `setkeep`, `reskinmemo`, `arenapub`, `bindtemplate`, `loosememo`, `writeruns`, `runcopy`, `bindrepeat`,
  `drawstate`, `opsample`, `passtime`, `skincull`, `fadesplit`, `blendreject`, `blendregroup`, `blendlean`, `blendrect`, `gbufsplit`,
  `gbufprobe`, `gbufregs`, `gbuflean`, `gbufleanmat`, `gbufdepthfirst`, `gbufknock`, `gbufparity`
- `light`: `clusterblock`, `clusterselfref`, `clusterasync`, `clusterskip`, `clusteruse`, `clusterwait`, `clusterlive`, `walkcand`, `walkcache`
- `shadow`: `sunskip`, `dynslack`, `dynreach`, `dynrxcull`, `debtcut`, `debthead`, `foldvec`, `foldmemo`, `dynclear`, `staticdelta`, `staticwhole`,
  `auditprewarm`, `pagekeep`
- `anim`: `split`, `composeskip`
- `weather`: `latelight`, `latetrim`
- `post`: `dlssblendmv`
