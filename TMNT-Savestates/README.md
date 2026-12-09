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

There's no limit to how many saves you make. A new one is picked as soon as it's made, so F9 loads the latest unless you pick
another.

The overlay shows all of them, each with a picture and its name (where it was made, until you rename it), to load, rename and
delete. Above them you can show only the saves from one place, sort them (oldest or newest first, by name, by place) and
search their names. F6 and F7 go through the saves in the order shown, skipping those the filter hides. The game is paused
while the overlay is open, sound included, and goes on when you close it (F1, Esc or B), also after loading. It works with
the mouse (a double click loads), the arrow keys and Enter, or the D-pad and A. Its Settings tab changes the keyboard
shortcuts and turns the controller's on or off.

## Good to know

- **Nothing you do in this mode is saved.** Your real save is loaded, so your characters and unlocks are there, but progress,
  options, achievements and leaderboard scores aren't written. Start the game from Steam as usual for real play.
- **Saves last until you close the game.** They aren't kept on disk.
- A save can be loaded from anywhere: another episode, the main menu, after a game over.
- A save also brings back the game's random numbers: with exactly the same inputs, the same things happen again.
- You can't save while the game is loading or during the intro video. Online games have no savestates.
- Controllers are read directly instead of through Steam Input, so a custom Steam layout doesn't apply here
  (`steam input = on` in `savestates.ini` changes that, but the controller shortcuts may stop working).
- No game files are changed. To remove the tool, delete its folder.
- Made for game version 1.0.0.349 (shown on the main menu). If an update changes something it needs, it says so instead of
  starting.

The program keeps three files next to it: `savestates.ini` (the settings), `savestates.log` (what happened, if something goes
wrong) and `cimgui.dll` (part of the overlay).

## How it works

The program runs the installed game inside its own process, with a few of the game's functions hooked
([Harmony](https://github.com/pardeike/Harmony), included in the exe). The game is written in .NET, so everything about the
moment (characters, enemies, camera, random generator, menus) is objects in memory. Saving follows every reference from the
game's static fields and copies each object's contents, about 120,000 objects. The first save in a place keeps all of them
(about 16 MB), the next ones there only what's different (well under 1 MB, and the picture). Loading puts the contents back
into the same objects. Music and sound effects start again from where they were. Textures a save needs stay loaded while it
exists.

The overlay is [Dear ImGui](https://github.com/ocornut/imgui), through [ImGui.NET](https://github.com/ImGuiNET/ImGui.NET)
(included too), drawn over the game's finished picture with the game's own graphics library.

What isn't part of a state, so that loading doesn't disturb it: the window, your options, which controller is whose, Steam and
the network.

## Source

- `src\`: the program. `build.bat [game folder]` builds it (needs the .NET SDK and the installed game).
- `dev\StateTest`: replays recorded runs through the real game. It makes a state, plays on, loads it, plays the same stretch
  again, and compares the whole game, object by object, with the first time.
- `dev\SelfTest.cs`: the real program driven by a script, with Steam off (`-p:SelfTest=1`).
