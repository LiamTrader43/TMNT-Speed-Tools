# TMNT Savestates

Savestates for the PC version of *Teenage Mutant Ninja Turtles: Shredder's Revenge* (Steam). Save anywhere, load in an
instant, as often as you like.

## Using it

1. Start Steam. Close the game if it's open.
2. Run `TMNT-Savestates.exe`. It finds the game and starts it.

| | Keyboard | Controller |
|---|---|---|
| New save | F5 | hold right trigger, click right stick |
| Load the picked save | F9 | click right stick |
| Pick another save | F6 / F7 | hold right trigger, right stick left / right |
| Overlay | F1 | hold right trigger, right stick up |
| Restart the episode | F8 | |

F8 starts the episode you're in over, the same way the world map starts it, for individual-level practice: health, lives,
super meter and the stage timer start fresh in story mode. In arcade mode, lives and score carry on as they do from one
episode to the next. Online, only the host can restart, and everyone's game restarts with them.

There's no limit to how many saves you make. A new one is picked as soon as it's made, so F9 loads the latest unless you pick
another.

The overlay shows all of them, each with a picture and its name (where it was made, until you rename it), to load, rename and
delete. Above them you can show only the saves from one place, sort them (oldest or newest first, by name, by place) and
search their names. F6 and F7 go through the saves in the order shown, skipping those the filter hides. The game is paused
while the overlay is open, sound included, and goes on when you close it (F1, Esc or B), also after loading. It works with
the mouse (a double click loads), the arrow keys and Enter, or the D-pad and A. Its Settings tab changes the keyboard
shortcuts, turns the controller's on or off, turns off the short messages at the bottom of the picture (saved, loaded,
which save is picked) if you'd rather not see them, and shows the game's hitboxes: red where something can hit, blue where
something can be hit.

Its Characters tab switches a player to another character in the middle of an episode, right where they are: the characters
your character select would let you pick (not one another player has). Health, lives and score stay as they are. It works
when the character can move, and not in online games.

## Online co-op

Savestates work in online games when every player runs TMNT Savestates (the same version). The host decides: when the host
makes a save, every player's game makes one at the same moment, and when the host loads, renames or deletes one, every
player's game does the same. Guests see the saves in their overlay but can't load or change them (F5 and F9 say so). Online
games don't pause while the overlay is open, since the others play on; your character just stands still until you close it.

- If someone in the game doesn't have TMNT Savestates, the host can't save or load. Hovering over New save says who.
- A save only loads if every player has a copy of it: one made before someone joined, or before they left and came back,
  doesn't. Make a new one.
- Saves made offline don't load in online games, and saves made online don't load offline.

## Good to know

- **Nothing you do in this mode is saved.** Your real save is loaded, so your characters and unlocks are there, but progress,
  options, achievements and leaderboard scores aren't written. Start the game from Steam as usual for real play.
- **Saves are kept.** Every save you make offline is also written to the `saves` folder next to the program (about 2 MB
  each) and is in the overlay again the next time you start the game. Loading one from an earlier run takes the game to its
  episode first (a few seconds), then it's as quick as any other. Saves made outside an episode (a menu, the world map)
  load once you're back there. Deleting a save in the overlay sends its file to the Recycle Bin. Saves made online aren't
  kept: they only load in that online game.
- A save can be loaded from anywhere: another episode, the main menu, after a game over.
- A save also brings back the game's random numbers: with exactly the same inputs, the same things happen again.
- You can't save while the game is loading or during the intro video.
- Controllers are read directly instead of through Steam Input, so a custom Steam layout doesn't apply here
  (`steam input = on` in `savestates.ini` changes that, but the controller shortcuts may stop working).
- No game files are changed. To remove the tool, delete its folder.
- Made for game version 1.0.0.349 (shown on the main menu). If an update changes something it needs, it says so instead of
  starting.

The program keeps three files next to it: `savestates.ini` (the settings), `savestates.log` (what happened, if something goes
wrong) and `cimgui.dll` (part of the overlay), and the `saves` folder.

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
