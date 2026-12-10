<p align="center">
  <img src="docs/social-preview.png" alt="TMNT Speed Tools: practice tools for speedrunners" width="860">
</p>

<p align="center">
  Speedrun practice tools for the PC version of <i>Teenage Mutant Ninja Turtles: Shredder's Revenge</i> (Steam):<br>
  savestates, hitboxes, an episode restart key and a character switch.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-x64-0078D6?style=flat-square&logo=windows&logoColor=white" alt="Windows x64">
  <img src="https://img.shields.io/badge/game%20version-1.0.0.349-7ac943?style=flat-square" alt="Game version 1.0.0.349">
  <img src="https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?style=flat-square" alt=".NET Framework 4.8">
  <img src="https://img.shields.io/github/license/LiamTrader43/TMNT-Speed-Tools?style=flat-square" alt="License">
</p>

## Features

- **Savestates**: save anywhere and load in an instant, as often as you like. Each save has a picture and a name and is
  kept on disk for next time
- **Instant loads** from anywhere: another episode, the main menu, after a game over
- **Episode restart** on one key, for individual-level practice
- **Hitboxes** on screen: what can hit, and what can be hit
- **Character switch** in the middle of an episode, right where you stand
- **Online co-op savestates**: the host saves and loads for everyone in the game
- **Same randomness**: a save brings back the game's random numbers, so with exactly the same inputs, the same things
  happen again

## Getting started

1. Download [`TMNT-Speed-Tools.exe`](https://github.com/LiamTrader43/TMNT-Speed-Tools/raw/main/TMNT-Speed-Tools.exe).
2. Start Steam. Close the game if it's open.
3. Run `TMNT-Speed-Tools.exe`. It finds the game and starts it.

> [!IMPORTANT]
> **Nothing you do while TMNT Speed Tools runs is saved.** Your real save is loaded, so your characters and unlocks are there, but
> progress, options, achievements and leaderboard scores aren't written. Start the game from Steam as usual for real play.

## Controls

| | Keyboard | Controller |
|---|:---:|:---:|
| New save | <kbd>F5</kbd> | hold <kbd>RT</kbd>, click <kbd>R3</kbd> |
| Load the picked save | <kbd>F9</kbd> | click <kbd>R3</kbd> |
| Pick another save | <kbd>F6</kbd> / <kbd>F7</kbd> | hold <kbd>RT</kbd>, right stick left / right |
| Overlay | <kbd>F1</kbd> | hold <kbd>RT</kbd>, right stick up |
| Restart the episode | <kbd>F8</kbd> | |

<kbd>RT</kbd> is the right trigger and <kbd>R3</kbd> a click of the right stick.

There's no limit to how many saves you make. A new one is picked as soon as it's made, so <kbd>F9</kbd> loads the latest
unless you pick another.

<kbd>F8</kbd> starts the episode you're in over, the same way the world map starts it, for individual-level practice:
health, lives, super meter and the stage timer start fresh in story mode. In arcade mode, lives and score carry on as they
do from one episode to the next. Online, only the host can restart, and everyone's game restarts with them.

> [!TIP]
> Every keyboard shortcut can be changed in the overlay's Settings tab, and the controller's can be turned off there.

## The overlay

<p align="center">
  <img src="docs/overlay.png" alt="The overlay: eight saves from different episodes, each with its picture and name" width="860">
</p>

<kbd>F1</kbd> shows all your saves, each with a picture and its name (where it was made, until you rename it), to load,
rename and delete. Above them you can show only the saves from one place, sort them (oldest or newest first, by name, by
place) and search their names. <kbd>F6</kbd> and <kbd>F7</kbd> go through the saves in the order shown, skipping those the
filter hides.

The game is paused while the overlay is open, sound included, and goes on when you close it (<kbd>F1</kbd>,
<kbd>Esc</kbd> or <kbd>B</kbd>), also after loading. It works with the mouse (a double click loads), the arrow keys and
<kbd>Enter</kbd>, or the D-pad and <kbd>A</kbd>.

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/saved.png" alt="April on the Coney Island beach, the message Saved: Episode 9, 0:03 at the bottom">
      <p><b>Save and load anywhere.</b> A short message at the bottom of the picture says what happened: saved, loaded,
      which save is picked. They can be turned off in Settings.</p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/hitboxes.png" alt="Raphael hitting a Foot soldier, with red and blue boxes drawn over everyone">
      <p><b>Hitboxes.</b> Red where something can hit, blue where something can be hit. The outlines show how far each box
      reaches in depth: two things only touch if those overlap too.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/characters.png" alt="The Characters tab: buttons for Leo, Mikey, Raph, Don, April and Splinter">
      <p><b>Characters.</b> Switch a player to another character in the middle of an episode, right where they are:
      the characters your character select would let you pick (not one another player has). Health, lives and score stay
      as they are. It works when the character can move, and not in online games.</p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/settings.png" alt="The Settings tab: keyboard shortcuts, controller shortcuts, messages and hitboxes">
      <p><b>Settings.</b> Change the keyboard shortcuts, turn the controller's on or off, hide the messages and show the
      hitboxes.</p>
    </td>
  </tr>
</table>

## Online co-op

Savestates work in online games when every player runs TMNT Speed Tools (the same version). The host decides: when the host
makes a save, every player's game makes one at the same moment, and when the host loads, renames or deletes one, every
player's game does the same. Guests see the saves in their overlay but can't load or change them (<kbd>F5</kbd> and
<kbd>F9</kbd> say so). Online games don't pause while the overlay is open, since the others play on; your character just
stands still until you close it.

> [!WARNING]
> If someone in the game doesn't have TMNT Speed Tools, the host can't save or load. Hovering over **New save** says who.

- A save only loads if every player has a copy of it: one made before someone joined, or before they left and came back,
  doesn't. Make a new one.
- Saves made offline don't load in online games, and saves made online don't load offline.

## Good to know

- **Saves are kept.** Every save you make offline is also written to the `saves` folder next to the program (about 2 MB
  each) and is in the overlay again the next time you start the game. Loading one from an earlier run takes the game to its
  episode first (a few seconds), then it's as quick as any other. Saves made outside an episode (a menu, the world map)
  load once you're back there. Deleting a save in the overlay sends its file to the Recycle Bin. Saves made online aren't
  kept: they only load in that online game.
- You can't save while the game is loading or during the intro video.
- Controllers are read directly instead of through Steam Input, so a custom Steam layout doesn't apply here
  (`steam input = on` in `speedtools.ini` changes that, but the controller shortcuts may stop working).
- No game files are changed. To remove the tool, delete its folder.
- The program keeps three files next to it: `speedtools.ini` (the settings), `speedtools.log` (what happened, if something
  goes wrong) and `cimgui.dll` (part of the overlay), and the `saves` folder.
- Coming from TMNT Savestates (this program's old name)? Put the new exe in the same folder: your `savestates.ini` becomes
  `speedtools.ini`, keys and all, and your saves are still there. `TMNT-Savestates.exe` and `savestates.log` can go.

> [!NOTE]
> Made for game version 1.0.0.349 (shown on the main menu). If an update changes something it needs, it says so instead of
> starting.

## How it works

The program runs the installed game inside its own process, with a few of the game's functions hooked
([Harmony](https://github.com/pardeike/Harmony), included in the exe). The game is written in .NET, so everything about the
moment (characters, enemies, camera, random generator, menus) is objects in memory. Saving follows every reference from the
game's static fields and copies each object's contents, about 120,000 objects. The first save in a place keeps all of them
(about 16 MB), the next ones there only what's different (well under 1 MB, and the picture). Loading puts the contents back
into the same objects. Music and sound effects start again from where they were. Textures a save needs stay loaded while it
exists.

A save's file has every object's contents and, for what it only points to (pictures, sounds, the game's own services and
code), a name to find that again in another run. Loading it there takes the game to the same episode, pairs the file's
objects with the game's own from the same starting points, makes the ones that aren't there and puts every content back.
A file can only make the kinds of objects a save has, point only to the game's own code and name only the game's own files.

The overlay is [Dear ImGui](https://github.com/ocornut/imgui), through [ImGui.NET](https://github.com/ImGuiNET/ImGui.NET)
(included too), drawn over the game's finished picture with the game's own graphics library.

What isn't part of a state, so that loading doesn't disturb it: the window, your options, which controller is whose, Steam and
the network.

## Source

- `src\`: the program. `build.bat [game folder]` builds it (needs the .NET SDK and the installed game).
- `dev\StateTest`: replays recorded runs through the real game. It makes a state, plays on, loads it, plays the same stretch
  again, and compares the whole game, object by object, with the first time. `--disk-save` and `--disk-load` do it across two
  runs of the game, through a file.
- `dev\SelfTest.cs`: the real program driven by a script, with Steam off (`-p:SelfTest=1`).
- `dev\NetTest.cs`: two of those playing online with each other on one PC, Epic's lobby and connection replaced by a local
  socket (the rest is the game's own).
- `docs\`: the pictures on this page, taken in the real game with `dev\SelfTest.cs`.
