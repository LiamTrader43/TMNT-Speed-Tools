using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Paris.Engine.Context;
using Paris.Engine.Graphics;
using Paris.Engine.System.Networking;
using Paris.Game;
using Paris.System.Input;

namespace TmntSavestates
{
    /// <summary>The part inside the game: the shortcuts, the saves and the messages.</summary>
    public sealed class Mod : MarshalByRefObject
    {
        internal sealed class Save
        {
            public Savestate State;
            public string Name, Place; // (Episode 3)
            public double Time; // (in the episode, in seconds; -1: not in one)
            public Texture2D Picture;
            // (online: the host's number for it, the game it was made in, and which other PCs made one with it)
            public int Id;
            public string Session;
            public readonly HashSet<int> Holders = new HashSet<int>();
            // (its file in the saves folder: when it was made, where, and the writing of it; State is null until it's loaded)
            public string File;
            public long Made;
            public Library.Where Where;
            public System.Threading.Tasks.Task Writing;
        }

        /// <summary>As many as are made, the oldest first; and which of them is picked (null: there's none).</summary>
        internal static readonly List<Save> Saves = new List<Save>();
        internal static Save Picked;

        static Settings _settings;
        static readonly Dictionary<string, Keys> _keys = new Dictionary<string, Keys>(); // (by their names in speedtools.ini)
        static bool _controller, _messages;
        static KeyboardState _oldKeys;
        static readonly GamePadState[] _oldPads = new GamePadState[4];
        static Save _loadWanted;
        static bool _saveWanted, _deleteWanted, _restartWanted, _bossWanted, _held;
        static readonly Stopwatch _clock = Stopwatch.StartNew();
        static double _loadGivesUp;

        public override object InitializeLifetimeService() => null;

        /// <summary>Called in the game's own domain, before any of it has run. What's wrong, or null.</summary>
        public string Install(string folder, bool quiet)
        {
            Log.Folder = folder;
            Log.Quiet = quiet;
            try
            {
                _settings = new Settings(folder);
                _keys["save"] = Key("save", Keys.F5);
                _keys["load"] = Key("load", Keys.F9);
                _keys["previous slot"] = Key("previous slot", Keys.F6);
                _keys["next slot"] = Key("next slot", Keys.F7);
                _keys["overlay"] = Key("overlay", Keys.F1);
                _keys["restart episode"] = Key("restart episode", Keys.F8);
                _controller = _settings.On("controller");
                _messages = _settings.On("messages");
                Hitboxes.On = _settings.On("hitboxes");
                return Patch();
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                return "This doesn't work with the version of the game that's installed.\n\n" + (e.InnerException ?? e).Message;
            }
        }

        static string Patch()
        {
            var policy = new GamePolicy();
            if (policy.Missing.Count > 0)
            {
                Log.Write("not in this version of the game: " + string.Join(", ", policy.Missing));
                return "This doesn't work with the version of the game that's installed (see speedtools.log).";
            }
            Savestate.Init(policy);
            var h = new Harmony("tmnt.savestates");
            Guard.Install(h);
            Shield.Install(h);
            Hitboxes.Install(h);
            Resources.Install(h);
            Party.Install(h);
            Bosses.Install(h);
            h.Patch(AccessTools.Method(typeof(Paris.Paris), "Update"), prefix: new HarmonyMethod(typeof(Mod), nameof(BeforeUpdate)));
            h.Patch(AccessTools.Method(typeof(Paris.Paris), "Draw"), postfix: new HarmonyMethod(typeof(Mod), nameof(AfterDraw)));
            h.Patch(AccessTools.Method(typeof(ContextManager), "Render"), postfix: new HarmonyMethod(typeof(Mod), nameof(AfterRender)));
            h.Patch(AccessTools.Method(typeof(ContextManager), "DoneLoading"), postfix: new HarmonyMethod(typeof(Mod), nameof(AfterLoading)));
#if SELFTEST
            SelfTest.Install(h);
#endif
            Log.Write("ready: TMNT.exe " + typeof(Paris.Paris).Assembly.GetName().Version);
            return null;
        }

        static Keys Key(string name, Keys otherwise)
        {
            if (Enum.TryParse(_settings[name], true, out Keys k) && Enum.IsDefined(typeof(Keys), k) && k != Keys.None)
                return k;
            Log.Write($"speedtools.ini: {name} = {_settings[name]} isn't a key; {otherwise} instead");
            return otherwise;
        }

        // ---- For the overlay (what it asks for is done before the game's next update) ----

        internal static readonly (string, string)[] ShortcutNames =
            { ("save", "New save"), ("load", "Load"), ("previous slot", "Previous save"), ("next slot", "Next save"), ("overlay", "This window"), ("restart episode", "Restart episode") };

        internal static Keys KeyOf(string shortcut) => _keys[shortcut];

        internal static void Bind(string shortcut, Keys key)
        {
            // (one that had that key gets this one's old key)
            var other = _keys.FirstOrDefault(k => k.Value == key && k.Key != shortcut).Key;
            if (other != null)
                Change(other, _keys[shortcut]);
            Change(shortcut, key);
            _oldKeys = Keyboard.GetState(); // (not pressed as a shortcut yet)
        }

        /// <summary>One of the keyboard's controls in the game, as the player has them.</summary>
        internal static bool UsedByGame(Keys key) => InputActionManager.Singleton.ActionSets.Any(set => set.JsonActions.Any(action =>
            action.GetInputs(ParisInputType.Keyboard).Any(i => i.Source == InputSource.Keyboard && i.InputID == (int)key)));

        static void Change(string shortcut, Keys key)
        {
            _keys[shortcut] = key;
            _settings.Set(shortcut, key.ToString());
        }

        internal static bool Controller
        {
            get => _controller;
            set
            {
                _controller = value;
                _settings.Set("controller", value ? "on" : "off");
            }
        }

        /// <summary>Whether the messages are shown on the game's picture.</summary>
        internal static bool Messages
        {
            get => _messages;
            set
            {
                _messages = value;
                _settings.Set("messages", value ? "on" : "off");
            }
        }

        /// <summary>Whether the game's hitboxes are drawn over it (src\Hitboxes.cs).</summary>
        internal static bool ShowHitboxes
        {
            get => Hitboxes.On;
            set
            {
                Hitboxes.On = value;
                _settings.Set("hitboxes", value ? "on" : "off");
            }
        }

        internal static void Rename(Save save, string name)
        {
            name = name.Trim();
            if (name == "" || name == save.Name)
                return;
            Log.Write($"{save.Name} is now {name}");
            save.Name = name;
            Party.Renamed(save);
            Library.Renamed(save);
        }

        internal static void WantSave() => _saveWanted = true;

        static (Paris.Game.System.GamePlayerInfo player, int character)? _characterWanted;

        internal static void WantCharacter(Paris.Game.System.GamePlayerInfo player, int character) => _characterWanted = (player, character);
        internal static void WantDelete() => _deleteWanted = true;
        internal static void WantBoss() => _bossWanted = true;

        internal static void WantLoad()
        {
            _loadWanted = Picked;
            _loadGivesUp = _clock.Elapsed.TotalSeconds + 15;
            if (_loadWanted == null)
                Say($"No saves yet: {_keys["save"]} makes one");
        }

        /// <summary>Why a state can't be made now (null: it can).</summary>
        internal static string WhyNotSave => Party.WhyNot ?? (Savestate.CanSave ? null : "Can't save while the game is loading");

        /// <summary>Why this save can't be loaded (null: it can, or will once the game's done loading).</summary>
        internal static string WhyNotLoad(Save save) => Party.WhyNotLoad(save);

        /// <summary>Online: what the overlay doesn't let a guest do.</summary>
        internal static bool HostDecides => Party.Online && !Party.Host;

        internal static bool Online => Party.Connected;

        // ---- Every update of the game, before it ----

        static bool _introduced, _listed;
        static Game _game;

        /// <summary>Whether the game goes on to its update: not while the overlay's open.</summary>
        static bool BeforeUpdate(Game __instance)
        {
            try
            {
                Party.Heartbeat();
                var cm = ContextManager.Singleton;
                if (cm == null || cm.PreloadState != ContextManager.PreloadingState.Finished)
                    return true;
                if (!_listed)
                {
                    _listed = true;
                    try
                    {
                        var kept = Library.List(__instance.GraphicsDevice);
                        Saves.InsertRange(0, kept);
                        Picked = Picked ?? Saves.LastOrDefault();
                        if (kept.Count > 0)
                            Log.Write($"{kept.Count} saves in the saves folder");
                    }
                    catch (Exception e) { Log.Write("the saves folder: " + e); }
                }
                if (!_introduced && Savestate.CanSave)
                {
                    _introduced = true;
                    Say($"TMNT Speed Tools on: {_keys["save"]} save, {_keys["load"]} load, {_keys["overlay"]} menu. Progress won't be saved.", 8);
                }
                _game = __instance;
                Party.Tick();
                Shortcuts(__instance);
                Bosses.Tick();
                if (_deleteWanted)
                    Delete(Picked);
                _deleteWanted = false;
                if (_saveWanted)
                    MakeSave(__instance);
                _saveWanted = false;
                if (_loadWanted != null)
                    TryLoad(__instance);
                if (_restartWanted)
                    Restart();
                _restartWanted = false;
                if (_characterWanted is var (player, character))
                {
                    _characterWanted = null;
                    Say(Roster.Switch(player, character) ?? "Now " + Roster.Name(character));
                }
                if (_bossWanted)
                {
                    _bossWanted = false;
                    if (Bosses.Start() is string why)
                        Say(why, 3);
                    else
                    {
                        if (Overlay.Open) // (on its way: the game goes on to it)
                            Overlay.Toggle();
                        Say("Going to " + Bosses.All[Bosses.Picked].Name);
                    }
                }
                // (online the game goes on: the others play on; and on its way to where a save from the folder was made)
                bool hold = Overlay.Holding && !Party.Connected && _trip == null;
                if (hold && !_held)
                    Sound.Hush();
                else if (!hold && _held)
                {
                    Sound.Unhush();
                    SkipTime(__instance);
                }
                _held = hold;
                return !hold;
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                _loadWanted = null;
                _saveWanted = _deleteWanted = _restartWanted = _bossWanted = false;
                _characterWanted = null;
                Say("That didn't work (see speedtools.log)");
                return true;
            }
        }

        static void AfterDraw(Game __instance)
        {
            Gallery.Refresh(__instance.GraphicsDevice);
            Overlay.Draw(__instance);
        }

        static void Shortcuts(Game game)
        {
            var keys = Keyboard.GetState();
            bool Pressed(Keys k) => keys.IsKeyDown(k) && !_oldKeys.IsKeyDown(k);
            bool save = Pressed(_keys["save"]), load = Pressed(_keys["load"]), overlay = Pressed(_keys["overlay"]);
            bool restart = Pressed(_keys["restart episode"]);
            int move = (Pressed(_keys["next slot"]) ? 1 : 0) - (Pressed(_keys["previous slot"]) ? 1 : 0);
            _oldKeys = keys;
            if (_controller)
                for (int i = 0; i < _oldPads.Length; i++)
                {
                    var pad = GamePad.GetState((PlayerIndex)i);
                    var old = _oldPads[i];
                    _oldPads[i] = pad;
                    if (!pad.IsConnected)
                        continue;
                    bool held = pad.Triggers.Right > 0.5f;
                    if (pad.Buttons.RightStick == ButtonState.Pressed && old.Buttons.RightStick != ButtonState.Pressed)
                    {
                        save |= held;
                        load |= !held;
                    }
                    if (held)
                        move += Side(pad) != Side(old) ? Side(pad) : 0;
                    overlay |= held && pad.ThumbSticks.Right.Y > 0.6f && old.ThumbSticks.Right.Y <= 0.6f;
                }
            if (!game.IsActive || Overlay.TakesKeys) // (another window is in front: its keys aren't ours)
                return;
            if (overlay)
                Overlay.Toggle();
            if (move != 0)
                Move(Math.Sign(move));
            if (save)
                _saveWanted = true;
            else if (load)
                WantLoad();
            if (restart)
                _restartWanted = true;
        }

        // The episode being played, from its start, as the world map starts one (online, the game takes the others along)
        static void Restart()
        {
            var stage = GameInfo.Singleton.CurrentStageData;
            if (HostDecides)
                Say("In online games the host restarts");
            else if (!(ContextManager.Singleton.CurrentContext is Paris.Game.System.Stage) || stage == null)
                Say("Restart episode works in an episode");
            else if (!Savestate.CanSave)
                Say("The game is still loading");
            else
            {
                Bosses.Cancel();
                Log.Write($"restart: Episode {stage.Index} ({stage.Name})");
                Paris.Game.System.StageList.Singleton.SwitchToStage(stage);
                Say($"Restarting Episode {stage.Index}");
            }
        }

        // To the next one or the one before, as the overlay shows them
        static void Move(int by)
        {
            Gallery.Arrange();
            var shown = Gallery.Shown;
            if (shown.Count == 0)
            {
                Say(Saves.Count > 0 ? "The filter hides all saves" : $"No saves yet: {_keys["save"]} makes one");
                return;
            }
            int at = shown.IndexOf(Picked);
            at = at < 0 ? 0 : (at + by + shown.Count) % shown.Count;
            Picked = shown[at];
            Say($"{at + 1} of {shown.Count}: {Picked.Name}");
        }

        static int Side(GamePadState s) => s.ThumbSticks.Right.X > 0.6f ? 1 : s.ThumbSticks.Right.X < -0.6f ? -1 : 0;

        static void Delete(Save s)
        {
            if (s == null)
                return;
            if (HostDecides && s.Session == Party.Session)
            {
                Say("In online games the host saves and loads");
                return;
            }
            Gallery.Arrange();
            var shown = Gallery.Shown;
            int at = shown.IndexOf(s);
            Picked = at >= 0 && shown.Count > 1 ? shown[at + 1 < shown.Count ? at + 1 : at - 1] : Saves.LastOrDefault(x => x != s);
            Saves.Remove(s);
            s.State?.Drop();
            s.Picture?.Dispose();
            Library.Deleted(s);
            Say($"Deleted {s.Name}");
            if (s.Session != null && s.Session == Party.Session)
                Party.Deleted(s);
        }

        static void MakeSave(Game game)
        {
            if (WhyNotSave is string why)
            {
                Say(why, 3);
                return;
            }
            Make(game, Party.NewId(), null);
            Party.Saved(Picked);
        }

        // (name null: made up from where it is)
        static void Make(Game game, int id, string name)
        {
            var w = Stopwatch.StartNew();
            var state = Savestate.Make();
            string place = Describe(out double time), first = time >= 0 ? $"{place}, {TimeSpan.FromSeconds(time):m\\:ss}" : place;
            if (name == null)
            {
                name = first;
                for (int n = 2; Saves.Exists(x => x.Name == name); n++)
                    name = $"{first} ({n})";
            }
            Picked = new Save { State = state, Name = name, Place = place, Time = time, Picture = Picture(game.GraphicsDevice), Id = id, Session = Party.Session,
                                Made = DateTime.Now.Ticks };
            Saves.Add(Picked);
            if (Picked.Session == null) // (online ones only load in that online game)
                try { Library.Keep(Picked); }
                catch (Exception e) { Log.Write("couldn't keep it: " + e); }
            Gallery.Reveal(Picked);
            Log.Write($"save {Saves.Count} ({name}) in {w.ElapsedMilliseconds} ms: {state.Objects} objects, {state.OwnObjects} its own, {state.Textures} textures, " +
                      $"{state.SoundsPlaying} sounds, music {state.Music}; {GC.GetTotalMemory(false) / 1048576} MB");
            Say($"Saved: {name}");
            SkipTime(game);
        }

        static readonly FieldInfo _display = AccessTools.Field(typeof(ContextManager), "_displayRenderTarget");

        // The game's picture as it was last drawn, for the overlay
        static Texture2D Picture(GraphicsDevice device)
        {
            if (!(_display.GetValue(null) is RenderTarget2D from) || from.Format != SurfaceFormat.Color)
                return null;
            var pixels = new Color[from.Width * from.Height];
            from.GetData(pixels);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i].A = 255;
            var picture = new Texture2D(device, from.Width, from.Height, false, SurfaceFormat.Color);
            picture.SetData(pixels);
            return picture;
        }

        static void TryLoad(Game game)
        {
            var s = _loadWanted;
            if (WhyNotLoad(s) is string why)
            {
                _loadWanted = null;
                Say(why, 3);
                return;
            }
            if (!Savestate.CanLoad) // (as soon as the game's done loading)
            {
                if (_clock.Elapsed.TotalSeconds < _loadGivesUp)
                    return;
                _loadWanted = null;
                Say("The game is still loading");
                return;
            }
            if (s.State == null)
            {
                FromDisk(game, s);
                return;
            }
            _loadWanted = null;
            Load(game, s);
            Party.Loaded(s);
        }

        static Save _trip; // (a save from the folder: the game's been sent to where it was made, to be loaded there)

        // A save from the folder: the game taken to where it was made (fresh, as the world map starts it), then its file read
        // and put in. From then on it's in memory as the others are.
        static void FromDisk(Game game, Save s)
        {
            if (s.File == null || s.Where == null)
            {
                _loadWanted = null;
                Say("Its file is gone", 3);
                return;
            }
            if (_trip != s && !(s.Where.Stage == null && s.Where.Here())) // (not made in an episode: loaded where it was made, if the game's there)
            {
                if (s.Where.Go() is string why)
                {
                    _loadWanted = null;
                    Say(why, 4);
                    return;
                }
                _trip = s;
                _loadGivesUp = _clock.Elapsed.TotalSeconds + 60;
                return;
            }
            if (!s.Where.Here() || !Savestate.CanSave)
            {
                if (_clock.Elapsed.TotalSeconds > _loadGivesUp)
                {
                    _loadWanted = _trip = null;
                    Say("Couldn't get to where it was made", 3);
                }
                return;
            }
            _loadWanted = _trip = null;
            Bosses.Cancel();
            var w = Stopwatch.StartNew();
            try
            {
                var d = Library.Read(s);
                long read = w.ElapsedMilliseconds;
                Savestate.Load(d, Log.Write);
                s.State = Savestate.Make();
                Log.Write($"loaded {s.Name} from {System.IO.Path.GetFileName(s.File)}: read in {read} ms, put in in {w.ElapsedMilliseconds - read} ms");
            }
            catch (Exception e)
            {
                Log.Write($"couldn't load {s.Name} from its file: {e}");
                Say("Couldn't load it: " + (e is DiskException ? e.Message : "see speedtools.log"), 4);
                return;
            }
            if (_held)
                Sound.Hush();
            Say($"Loaded: {s.Name}");
            SkipTime(game);
        }

        static void Load(Game game, Save s)
        {
            Bosses.Cancel();
            var w = Stopwatch.StartNew();
            s.State.Load();
            if (_held) // (the overlay's open: what the state has playing waits too)
                Sound.Hush();
            Log.Write($"loaded {Saves.IndexOf(s) + 1} ({s.Name}) in {w.ElapsedMilliseconds} ms; textures kept {Resources.Count}, {Resources.Waiting} of them for states only");
            Say($"Loaded: {s.Name}");
            SkipTime(game);
        }

        // ---- Online, what the host's done (Party) ----

        /// <summary>A save as the host's, by its number and name. Why it couldn't (null: it's made).</summary>
        internal static string SaveFor(int id, string name)
        {
            string why = Savestate.CanSave ? null : "the game is loading";
            if (why == null)
                Make(_game, id, name);
            else
                Say($"Couldn't save {name}: {why}");
            return why;
        }

        /// <summary>The host's load, here too. Why it couldn't (null: it's loaded).</summary>
        internal static string LoadFor(int id)
        {
            var s = Party.Find(id);
            string why = s == null ? "couldn't load: no copy of that save" : Savestate.CanLoad ? null : "couldn't load while the game was loading";
            if (why != null)
            {
                Say($"The host loaded, but this game {why}", 3);
                return why;
            }
            Picked = s;
            Load(_game, s);
            return null;
        }

        internal static void RenameFor(int id, string name)
        {
            if (Party.Find(id) is Save s && s.Name != name)
            {
                Log.Write($"{s.Name} is now {name} (the host's)");
                s.Name = name;
            }
        }

        internal static void DeleteFor(int id)
        {
            if (Party.Find(id) is Save s)
            {
                Saves.Remove(s);
                if (Picked == s)
                    Picked = Saves.LastOrDefault();
                s.State?.Drop();
                s.Picture?.Dispose();
                Say($"Deleted {s.Name}");
            }
        }

        // The game runs at a fixed rate and would hurry to make up for the time this took
        static readonly AccessTools.FieldRef<Game, TimeSpan> _behind = AccessTools.FieldRefAccess<Game, TimeSpan>("accumulatedElapsedTime");
        static readonly AccessTools.FieldRef<Game, long> _lastTicks = AccessTools.FieldRefAccess<Game, long>("previousTicks");
        static readonly AccessTools.FieldRef<Game, Stopwatch> _timer = AccessTools.FieldRefAccess<Game, Stopwatch>("gameTimer");

        static void SkipTime(Game game)
        {
            _behind(game) = TimeSpan.Zero;
            if (_timer(game) != null)
                _lastTicks(game) = _timer(game).Elapsed.Ticks;
        }

        static readonly WeakReference _prepared = new WeakReference(null);

        // (the game's done loading a place, the screen still black; with a title card up it says so every update)
        static void AfterLoading()
        {
            try
            {
                var context = ContextManager.Singleton.CurrentContext;
                if (context == null || context == _prepared.Target)
                    return;
                _prepared.Target = context;
                var w = Stopwatch.StartNew();
                Savestate.Prepare();
                Log.Write($"{ContextManager.Singleton.CurrentContextNameStripped}: ready in {w.ElapsedMilliseconds} ms");
            }
            catch (Exception e) { Log.Write(e.ToString()); }
        }

        static string Describe(out double time)
        {
            time = -1;
            var info = GameInfo.Singleton;
            var context = ContextManager.Singleton.CurrentContext;
            if (context is Paris.Game.System.Stage && info.CurrentStageData != null)
            {
                time = info.TimeInStage;
                return $"Episode {info.CurrentStageData.Index}";
            }
            if (context is Paris.Game.System.SurvivalContext)
                return "Survival";
            // ("Paris.Game.Menu.MainMenu": Main menu)
            string name = ContextManager.Singleton.CurrentContextNameStripped.Split('.', '\\', '/').Last();
            return string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));
        }

        // ---- The messages ----

        static string _message;
        static double _messageUntil;
        static int _font = -1;

        internal static void Say(string message, double seconds = 1.5)
        {
            _message = message.Replace('[', '(').Replace(']', ')'); // (the game's texts have their icons and colors in those)
            _messageUntil = _clock.Elapsed.TotalSeconds + seconds;
        }

        static void AfterRender()
        {
            if (!_messages || _message == null || Overlay.Open || _clock.Elapsed.TotalSeconds > _messageUntil)
                return;
            var r = Renderer.Singleton;
            if (_font < 0)
                _font = new Paris.Engine.Graphics.Font.FontID("NutshellNewsOutline").GetFontIndex();
            r.DrawTextAligned(_font < 0 ? r.DebugFontID : _font, new Vector2(240, 232), _message, Color.White, Color.Black, Renderer.Alignment.Centered);
        }
    }
}
