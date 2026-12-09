using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Paris.Engine.Context;
using Paris.Engine.Graphics;
using Paris.Engine.System.Networking;
using Paris.Game;

namespace TmntSavestates
{
    /// <summary>The part inside the game: the shortcuts, the slots and the messages.</summary>
    public sealed class Mod : MarshalByRefObject
    {
        public const int Slots = 10;

        sealed class Slot
        {
            public Savestate State;
            public string Name;
        }

        static readonly Slot[] _slots = new Slot[Slots];
        static int _slot;
        static Settings _settings;
        static Keys _saveKey, _loadKey, _previousKey, _nextKey;
        static bool _controller;
        static KeyboardState _oldKeys;
        static readonly GamePadState[] _oldPads = new GamePadState[4];
        static int _loadWanted = -1;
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
                _saveKey = Key("save", Keys.F5);
                _loadKey = Key("load", Keys.F9);
                _previousKey = Key("previous slot", Keys.F6);
                _nextKey = Key("next slot", Keys.F7);
                _controller = _settings.On("controller");
                for (int i = 0; i < Slots; i++)
                    _slots[i] = new Slot();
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
                return "This doesn't work with the version of the game that's installed (see savestates.log).";
            }
            Savestate.Init(policy);
            var h = new Harmony("tmnt.savestates");
            Guard.Install(h);
            Resources.Install(h);
            h.Patch(AccessTools.Method(typeof(Paris.Paris), "Update"), prefix: new HarmonyMethod(typeof(Mod), nameof(BeforeUpdate)));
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
            Log.Write($"savestates.ini: {name} = {_settings[name]} isn't a key; {otherwise} instead");
            return otherwise;
        }

        // ---- Every update of the game, before it ----

        static bool _introduced;

        static void BeforeUpdate(Game __instance)
        {
            try
            {
                var cm = ContextManager.Singleton;
                if (cm == null || cm.PreloadState != ContextManager.PreloadingState.Finished)
                    return;
                if (!_introduced && Savestate.CanSave)
                {
                    _introduced = true;
                    Say($"Savestates on: {_saveKey} save, {_loadKey} load, {_previousKey}/{_nextKey} slot. Progress won't be saved.", 8);
                }
                Shortcuts(__instance);
                if (_loadWanted >= 0)
                    TryLoad(__instance);
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                _loadWanted = -1;
                Say("That didn't work (see savestates.log)");
            }
        }

        static void Shortcuts(Game game)
        {
            var keys = Keyboard.GetState();
            bool Pressed(Keys k) => keys.IsKeyDown(k) && !_oldKeys.IsKeyDown(k);
            bool save = Pressed(_saveKey), load = Pressed(_loadKey);
            int move = (Pressed(_nextKey) ? 1 : 0) - (Pressed(_previousKey) ? 1 : 0);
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
                }
            if (!game.IsActive) // (another window is in front: its keys aren't ours)
                return;
            if (move != 0)
            {
                _slot = (_slot + Math.Sign(move) + Slots) % Slots;
                Say($"Slot {_slot + 1}: " + (_slots[_slot].Name ?? "empty"));
            }
            if (save)
                Save(game);
            else if (load)
            {
                _loadWanted = _slot;
                _loadGivesUp = _clock.Elapsed.TotalSeconds + 15;
            }
        }

        static int Side(GamePadState s) => s.ThumbSticks.Right.X > 0.6f ? 1 : s.ThumbSticks.Right.X < -0.6f ? -1 : 0;

        static bool Online => NetworkManagerBase.Singleton != null && NetworkManagerBase.Singleton.CurrentState != NetworkSessionState.Disconnected;

        static void Save(Game game)
        {
            if (Online)
            {
                Say("No savestates in online games");
                return;
            }
            if (!Savestate.CanSave)
            {
                Say("Can't save while the game is loading");
                return;
            }
            var w = Stopwatch.StartNew();
            var s = _slots[_slot];
            var state = Savestate.Make();
            s.State?.Drop();
            s.State = state;
            s.Name = Describe();
            Log.Write($"saved slot {_slot + 1} ({s.Name}) in {w.ElapsedMilliseconds} ms: {state.Objects} objects, {state.Textures} textures, {state.SoundsPlaying} sounds, music {state.Music}; " +
                      $"{GC.GetTotalMemory(false) / 1048576} MB");
            Say($"Saved to slot {_slot + 1}");
            SkipTime(game);
        }

        static void TryLoad(Game game)
        {
            int slot = _loadWanted;
            var s = _slots[slot];
            if (s.State == null || Online)
            {
                _loadWanted = -1;
                Say(Online ? "No savestates in online games" : $"Slot {slot + 1} is empty");
                return;
            }
            if (!Savestate.CanLoad) // (as soon as the game's done loading)
            {
                if (_clock.Elapsed.TotalSeconds < _loadGivesUp)
                    return;
                _loadWanted = -1;
                Say("The game is still loading");
                return;
            }
            _loadWanted = -1;
            var w = Stopwatch.StartNew();
            s.State.Load();
            Log.Write($"loaded slot {slot + 1} ({s.Name}) in {w.ElapsedMilliseconds} ms; textures kept {Resources.Count}, {Resources.Waiting} of them for states only");
            Say($"Loaded slot {slot + 1}");
            SkipTime(game);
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

        static string Describe()
        {
            var info = GameInfo.Singleton;
            var context = ContextManager.Singleton.CurrentContext;
            if (context is Paris.Game.System.Stage && info.CurrentStageData != null)
                return $"Episode {info.CurrentStageData.Index}, {TimeSpan.FromSeconds(info.TimeInStage):m\\:ss}";
            return ContextManager.Singleton.CurrentContextNameStripped;
        }

        // ---- The messages ----

        static string _message;
        static double _messageUntil;
        static int _font = -1;

        static void Say(string message, double seconds = 1.5)
        {
            _message = message;
            _messageUntil = _clock.Elapsed.TotalSeconds + seconds;
        }

        static void AfterRender()
        {
            if (_message == null || _clock.Elapsed.TotalSeconds > _messageUntil)
                return;
            var r = Renderer.Singleton;
            if (_font < 0)
                _font = new Paris.Engine.Graphics.Font.FontID("NutshellNewsOutline").GetFontIndex();
            r.DrawTextAligned(_font < 0 ? r.DebugFontID : _font, new Vector2(240, 232), _message, Color.White, Color.Black, Renderer.Alignment.Centered);
        }
    }
}
