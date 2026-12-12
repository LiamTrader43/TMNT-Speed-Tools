using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Paris.Engine;
using Paris.Engine.Context;
using Paris.Engine.Scene;

namespace TmntSavestates
{
    // The real program and the real game from its start, played by a script (TMNT_SELFTEST: its path), without Steam, Epic
    // or Discord. A command a line, each done when it's true, an update each at least:
    //   wait N              context X (part of its name, loaded)      key K [N]   K down for N updates (2)
    //   hold K              release K                                  shot NAME   the game's picture
    //   note TEXT           mark (where things are)                    play        the player in control
    //   goto K N            K pressed every 20 updates until context N
    //   mouse X Y           click, double (there)                      (in the window's pixels)
    //   quit
    static class SelfTest
    {
        static string[] _script;
        static int _at, _waited, _update;
        static readonly HashSet<Keys> _held = new HashSet<Keys>();
        static Keys _tap;
        static int _tapLeft;
        static string _out, _shot;

        public static void Install(Harmony h)
        {
            string path = Environment.GetEnvironmentVariable("TMNT_SELFTEST");
            _script = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l != "" && l[0] != '#').ToArray();
            _out = Path.ChangeExtension(path, null) + "_out";
            Directory.CreateDirectory(_out);
            var skip = new HarmonyMethod(typeof(SelfTest), nameof(Skip));
            foreach (var t in new[] { typeof(SteamHelper), typeof(EpicHelper), typeof(DiscordManager) })
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (m.ReturnType == typeof(void) && (m.Name == "Init" || m.Name == "Tick" || m.Name == "Uninit" || m.Name == "SetStatus"))
                        h.Patch(m, prefix: skip);
            h.Patch(AccessTools.Method(typeof(Paris.Engine.System.Networking.NetworkManager), "ChangeLobbyLocked"), prefix: skip); // (Epic's)
            h.Patch(AccessTools.PropertyGetter(typeof(Paris.System.Input.InputManager), "Ready"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(True)));
            h.Patch(AccessTools.PropertyGetter(typeof(Microsoft.Xna.Framework.Game), "IsActive"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(True)));
            h.Patch(AccessTools.Method(typeof(Keyboard), "GetState", new Type[0]), prefix: new HarmonyMethod(typeof(SelfTest), nameof(KeysNow)));
            h.Patch(AccessTools.Method(typeof(Mouse), "GetState"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(MouseNow)));
            Environment.SetEnvironmentVariable("FNA_GAMEPAD_NUM_GAMEPADS", "6"); // (as the game's Main does: the next patch wakes FNA before it)
            // (the window stays hidden: the pictures come from the game itself)
            h.Patch(AccessTools.Method(typeof(Microsoft.Xna.Framework.Game).Assembly.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform"), "RegisterGame"),
                transpiler: new HarmonyMethod(typeof(SelfTest), nameof(NotShown)));
            foreach (var m in typeof(GamePad).GetMethods().Where(m => m.Name == "GetState"))
                h.Patch(m, prefix: new HarmonyMethod(typeof(SelfTest), nameof(NoPad)));
            h.Patch(AccessTools.Method(typeof(Paris.Paris), "Update"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(Step)) { priority = Priority.First });
            h.Patch(AccessTools.Method(typeof(Paris.Paris), "Draw"), postfix: new HarmonyMethod(typeof(SelfTest), nameof(Drawn)));
            h.Patch(AccessTools.Method(typeof(Scene2d), "SpawnPlayers"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(SpawningAll)));
            h.Patch(AccessTools.Method(typeof(Scene2d), "GetSpawnPosition"), prefix: new HarmonyMethod(typeof(SelfTest), nameof(Spawning)));
            Paris.Game.SettingsSaveGame.ForceStartDisplayMode = Paris.Engine.Graphics.WindowDisplayMode.Windowed;
            NetTest.Install(h);
            Log.Write("self-test: " + _script.Length + " commands");
            // (no update for 15 s: where the game's thread is)
            var main = System.Threading.Thread.CurrentThread;
            new System.Threading.Thread(() =>
            {
                for (int seen = -1; ; seen = _update)
                {
                    System.Threading.Thread.Sleep(15000);
                    if (seen != _update)
                        continue;
#pragma warning disable 618
                    main.Suspend();
                    var t = new System.Diagnostics.StackTrace(main, false).ToString();
                    main.Resume();
#pragma warning restore 618
                    Log.Write("self-test: no update since u" + seen + Environment.NewLine + t);
                }
            }) { IsBackground = true }.Start();
        }

        static Scene2d _spawnScene;
        static void SpawningAll(Scene2d __instance, bool ____initialized)
        {
            if (_spawnScene == __instance && ____initialized) return;
            _spawnScene = __instance;
            Log.Write($"self-test players for a scene: initialized {____initialized}, spawner {__instance.SpawnerEnabled} (at start {__instance.SpawnerEnabledOnStart}), id {__instance.SceneID}, objects {__instance.GameObject2dList.Count}, " +
                      $"cameras {__instance.GameObject2dList.Count(g => g.GameObject is GameCamera2d)}, players {__instance.Players.Count}, active {Scene2d.Active == __instance}");
        }

        static void Spawning(Scene2d __instance)
        {
            var points = __instance.GetGameObjectsOfType<Paris.Engine.GameObject.PlayerSpawnPoint>();
            Log.Write($"self-test spawning: cameras {__instance.GameCameras?.Count}, current {(__instance.CurrentCamera == null ? "NONE" : "there")}, playfield {__instance.Playfield != null}, " +
                      $"objects {__instance.GameObject2dList.Count}, cameras among them {__instance.GameObject2dList.Count(g => g.GameObject is GameCamera2d)}, points {points.Count}, players {__instance.Players.Count}");
        }

        static bool Skip() => false;
        static bool True(ref bool __result) { __result = true; return false; }
        static bool KeysNow(ref KeyboardState __result)
        {
            var k = _held.ToList();
            if (_tapLeft > 0) k.Add(_tap);
            __result = new KeyboardState(k.ToArray());
            return false;
        }
        static IEnumerable<CodeInstruction> NotShown(IEnumerable<CodeInstruction> code)
        {
            foreach (var i in code)
            {
                if (i.operand is MethodInfo m && m.Name == "SDL_ShowWindow")
                {
                    i.opcode = System.Reflection.Emit.OpCodes.Pop;
                    i.operand = null;
                }
                yield return i;
            }
        }

        static int _mouseX, _mouseY, _clickLeft, _wheel;
        static readonly System.Diagnostics.Stopwatch _double = new System.Diagnostics.Stopwatch();
        static bool MouseNow(ref MouseState __result)
        {
            double t = _double.Elapsed.TotalMilliseconds; // (double: down for 70 ms, up for 70, down for 70)
            __result = new MouseState(_mouseX, _mouseY, _wheel, _clickLeft > 0 || _double.IsRunning && (t < 70 || t > 140 && t < 210) ? ButtonState.Pressed : ButtonState.Released, 0, 0, 0, 0);
            return false;
        }

        static string _pad; // (pad load|save|left|right: the first controller's shortcut for 12 updates)
        static int _padLeft;
        static bool NoPad(ref GamePadState __result, Microsoft.Xna.Framework.PlayerIndex __0)
        {
            __result = default;
            if (_pad != null && __0 == Microsoft.Xna.Framework.PlayerIndex.One)
            {
                var stick = new Microsoft.Xna.Framework.Vector2(_pad == "left" ? -1 : _pad == "right" ? 1 : 0, 0);
                if (_pad == "up")
                    stick.Y = 1;
                bool button = Enum.TryParse(_pad, out Buttons b); // (or any button by its name)
                __result = new GamePadState(Microsoft.Xna.Framework.Vector2.Zero, _padLeft > 0 ? stick : Microsoft.Xna.Framework.Vector2.Zero, 0, _pad == "load" || button ? 0 : 1,
                    _padLeft <= 0 ? 0 : button ? b : _pad == "load" || _pad == "save" ? Buttons.RightStick : 0);
                typeof(GamePadState).GetProperty("IsConnected").SetValue(__result, true);
                object boxed = __result;
                typeof(GamePadState).GetProperty("IsConnected").SetValue(boxed, true);
                __result = (GamePadState)boxed;
            }
            return false;
        }

        static string Context => ContextManager.Singleton?.CurrentContextNameStripped ?? "";

        static void Step()
        {
            _update++;
            if (_tapLeft > 0 && --_tapLeft >= 0)
                return;
            if (_padLeft > 0 && --_padLeft >= 0)
                return;
            if (_clickLeft > 0 && --_clickLeft >= 0)
                return;
            if (_shot != null || _at >= _script.Length)
                return;
            var p = _script[_at].Split(new[] { ' ' }, 3);
            _waited++;
            bool done = true;
            var cm = ContextManager.Singleton;
            switch (p[0])
            {
                case "wait": done = _waited > int.Parse(p[1]); break;
                case "context": done = Context.IndexOf(p[1], StringComparison.OrdinalIgnoreCase) >= 0 && Savestate.CanSave; break;
                case "key": _tap = Parse(p[1]); _tapLeft = p.Length > 2 ? int.Parse(p[2]) : 9; break;
                case "goto":
                    done = Context.IndexOf(p[2], StringComparison.OrdinalIgnoreCase) >= 0 && Savestate.CanSave;
                    if (!done && _waited % 40 == 0) { _tap = Parse(p[1]); _tapLeft = 9; }
                    break;
                case "hold": _held.Add(Parse(p[1])); break;
                case "release": _held.Remove(Parse(p[1])); break;
                case "shot": _shot = p[1]; break;
                case "play":
                    done = (Scene2d.Active?.Players.Values.OfType<Paris.Game.Actor.Player>().Any(x => x.HasControl) ?? false) && Savestate.CanSave;
                    break;
                case "arcade": // (as character select leaves things: arcade <character 0-> <difficulty>)
                    Paris.Game.GameInfo.Singleton.GameMode = Paris.Game.GameMode.Arcade;
                    Paris.Game.GameInfo.Singleton.DifficultySetting = (Paris.Engine.Game.Data.Difficulty)int.Parse(p[2]);
                    Paris.Game.GameInfo.Singleton.ResetArcade();
                    foreach (Paris.Game.System.GamePlayerInfo i in Paris.Engine.System.PlayerManager.Singleton.Players)
                    {
                        i.SelectedCharacter = byte.Parse(p[1]);
                        Log.Write($"self-test: player {i.PlayerID} is {i.GetActorTemplate()}, can spawn {i.CanCurrentlySpawn}");
                    }
                    break;
                case "story": // (as the world map leaves things: story <character 0-> <difficulty>)
                    Paris.Game.GameInfo.Singleton.GameMode = Paris.Game.GameMode.Story;
                    Paris.Game.GameInfo.Singleton.IsCustomGameMode = false;
                    Paris.Game.GameInfo.Singleton.DifficultySetting = (Paris.Engine.Game.Data.Difficulty)int.Parse(p[2]);
                    foreach (Paris.Game.System.GamePlayerInfo i in Paris.Engine.System.PlayerManager.Singleton.Players)
                    {
                        i.SelectedCharacter = byte.Parse(p[1]);
                        Log.Write($"self-test: player {i.PlayerID} is {i.GetActorTemplate()}, power level {i.PowerLevel}, save {i.Save != null}");
                    }
                    break;
                case "stage": // (as the game goes to one)
                    Paris.Game.GameInfo.Singleton.CurrentStageData = Paris.Game.System.StageList.Singleton.GetStageDataByName(p[1]);
                    cm.SwitchToContext(typeof(Paris.Game.System.Stage).AssemblyQualifiedName, 1f, Microsoft.Xna.Framework.Color.Black);
                    break;
                case "menu": cm.SwitchToContext(Paris.Game.Data.GameSettings.Singleton.GameContextMainMenu, 1f, Microsoft.Xna.Framework.Color.Black); break;
                case "to": cm.SwitchToContext(p[1] == "map" ? Paris.Game.Data.GameSettings.Singleton.GameContextWorldMap : p[1], 1f, Microsoft.Xna.Framework.Color.Black); break;
                case "audio": Log.Write($"self-test AUDIO {p[1]} {new FileInfo(Environment.GetEnvironmentVariable("SDL_DISKAUDIOFILE")).Length}"); break; // (SDL_AUDIODRIVER=disk)
                case "sounds": // (which sound effects are playing, and how far in)
                    var am = Paris.Engine.Audio.AudioManager.Singleton;
                    foreach (var x in (List<Paris.Engine.Audio.SFX>)AccessTools.Field(am.GetType(), "_sounds").GetValue(am))
                        if (x.IsPlaying)
                            foreach (var i in (Microsoft.Xna.Framework.Audio.SoundEffectInstance[])AccessTools.Field(typeof(Paris.Engine.Audio.SFX), "_soundEffectInstance").GetValue(x))
                                if (i != null && i.State == Microsoft.Xna.Framework.Audio.SoundState.Playing)
                                {
                                    FAudio.FAudioSourceVoice_GetState((IntPtr)AccessTools.Field(typeof(Microsoft.Xna.Framework.Audio.SoundEffectInstance), "handle").GetValue(i), out var vs, 0);
                                    Log.Write($"self-test SOUND {p[1]}: {x.SoundID} looped {i.IsLooped} {vs.SamplesPlayed / 48.0:F0} ms since its voice started, of {x.Duration * 1000:F0}");
                                }
                    break;
                case "mouse": _mouseX = int.Parse(p[1]); _mouseY = int.Parse(p[2]); break;
                case "click": _clickLeft = 20; break;
                case "wheel": _wheel += 120 * int.Parse(p[1]); break; // (up; down with a minus)
                case "double":
                    if (!_double.IsRunning) _double.Restart();
                    done = _double.ElapsedMilliseconds > 300;
                    if (done) _double.Reset();
                    break;
                case "pad": _pad = p[1]; _padLeft = p.Length > 2 ? int.Parse(p[2]) : 20; break;
                case "lives": foreach (Paris.Game.System.GamePlayerInfo i in Paris.Engine.System.PlayerManager.Singleton.Players) i.Lives = int.Parse(p[1]); break;
                case "clear": Paris.Engine.Messaging.MessageSystem.Singleton.SendMessage(null, 75, null, false, false); break; // (the stage's end)
                case "saves": // (that many more, one every 7 updates)
                    done = _waited > int.Parse(p[1]) * 7;
                    if (!done && _waited % 7 == 0) Mod.WantSave();
                    _waited = Math.Min(_waited, 60 * 60 * 7);
                    break;
                case "type": // (as the keyboard's text comes in)
                    foreach (char c in _script[_at].Substring(5))
                        AccessTools.Method(typeof(TextInputEXT), "OnTextInput").Invoke(null, new object[] { c });
                    break;
                case "join": // (a second player, on a controller that does nothing: join <character>)
                    Paris.Engine.System.PlayerManager.Singleton.AddPlayer(Paris.System.Input.ParisInputType.Controller1, 0);
                    ((Paris.Game.System.GamePlayerInfo)Paris.Engine.System.PlayerManager.Singleton.Players.Last()).SelectedCharacter = byte.Parse(p[1]);
                    break;
                case "everyone":
                    foreach (var x in Scene2d.Active.Players)
                        Log.Write($"self-test PLAYER {p[1]}: {x.Key.PlayerID} {((Paris.Game.Actor.Player)x.Value).Name} at {((Paris.Game.Actor.Player)x.Value).Position} hp {((Paris.Game.Actor.Player)x.Value).HP} lives {((Paris.Game.System.GamePlayerInfo)x.Key).Lives} np {((Paris.Game.System.GamePlayerInfo)x.Key).NP} state {((Paris.System.FSM.FSM)HarmonyLib.AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(x.Value)).CurrentState} control {((Paris.Game.Actor.Player)x.Value).HasControl} active {((Paris.Game.Actor.Player)x.Value).Active}");
                    break;
                case "memory":
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var alive = ((List<WeakReference>)_resources.GetValue(Paris.Engine.Graphics.Renderer.Singleton.GraphicsDevice)).Select(w => w.Target).Where(o => o != null).ToList();
                    Log.Write($"self-test MEMORY managed {GC.GetTotalMemory(true) / 1048576} MB, private {System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB, " +
                              $"{alive.OfType<Texture2D>().Count(t => !(t is RenderTarget2D))} textures, {alive.OfType<RenderTarget2D>().Count()} targets, {alive.OfType<Texture2D>().Sum(t => (long)t.Width * t.Height * 4) / 1048576} MB of pixels");
                    break;
                case "window": // (another size, as the game's debug code sets one)
                    var r = Paris.Engine.Graphics.Renderer.Singleton;
                    r.GameScale = r.WindowedGameScale = float.Parse(p[1]);
                    r.GraphicsMgr.PreferredBackBufferWidth = (int)(480 * r.GameScale);
                    r.GraphicsMgr.PreferredBackBufferHeight = (int)(270 * r.GameScale);
                    r.GraphicsMgr.ApplyChanges();
                    r.SetViewport();
                    break;
                case "hitboxes": Mod.ShowHitboxes = p[1] == "on"; break; // (src\Hitboxes.cs)
                case "boss": // (the Boss tab's Start: boss <fight 0-> <difficulty> <character> <health> <ninja power %>)
                    var bp = _script[_at].Split(' ');
                    Bosses.Rush = bp[1] == "rush"; // (boss rush <difficulty> ...)
                    if (!Bosses.Rush) Bosses.Picked = int.Parse(bp[1]);
                    Bosses.Level = int.Parse(bp[2]); Bosses.Character = int.Parse(bp[3]);
                    Bosses.Health = int.Parse(bp[4]); Bosses.Power = int.Parse(bp[5]);
                    Mod.WantBoss();
                    break;
                case "killplayers": // (every player knocked out where they stand)
                    foreach (var x in Scene2d.Active.Players.Values.OfType<Paris.Game.Actor.Player>().ToList())
                    {
                        x.HP = 0;
                        x.Kill();
                    }
                    break;
                case "rushat": // (the boss rush at fight n, 1 on, and a player can move there)
                    done = Bosses.RushNow != null && Bosses.RushNow.StartsWith($"Boss rush: {p[1]} of") && !Bosses.Travelling && Savestate.CanSave &&
                           (Scene2d.Active?.Players.Values.OfType<Paris.Game.Actor.Player>().Any(x => x.HasControl) ?? false);
                    break;
                case "killbosses": // (once a boss is fighting and a player can move: every fighting boss knocked out)
                    var fighting = Scene2d.Active?.GetGameObjectsOfType<Paris.Game.Actor.Boss>().Cast<Paris.Game.Actor.Boss>()
                        .Where(b => b.Active && !b.IsKO && ((Paris.System.FSM.FSM)HarmonyLib.AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(b)).CurrentState != 18).ToList();
                    done = fighting != null && fighting.Count > 0 && Savestate.CanSave && Scene2d.Active.Players.Values.OfType<Paris.Game.Actor.Player>().Any(x => x.HasControl);
                    if (done)
                        foreach (var b in fighting)
                        {
                            Log.Write($"self-test KILL {b.Name} in {Paris.Game.GameInfo.Singleton.CurrentStageData?.Name}, {Bosses.RushNow}");
                            b.HP = 0;
                            b.Kill();
                        }
                    break;
                case "bosses": // (every boss in the room now: bosses <tag>)
                    foreach (var b in Scene2d.Active.GetGameObjectsOfType<Paris.Game.Actor.Boss>().Cast<Paris.Game.Actor.Boss>())
                        Log.Write($"self-test BOSS {p[1]}: {b.Name} active {b.Active} at {b.Position} hp {b.HP} state {((Paris.System.FSM.FSM)HarmonyLib.AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(b)).CurrentState} ko {b.IsKO}");
                    var bc = Scene2d.Active.CurrentCamera as Paris.Game.Actor.Camera.BeatEmUpCamera;
                    var next = bc == null ? null : ((List<Paris.Game.Triggers.CameraBlockTrigger>)HarmonyLib.AccessTools.Field(bc.GetType(), "_camBlocks").GetValue(bc))?.FirstOrDefault();
                    var now = bc == null ? null : (Paris.Game.Triggers.CameraBlockTrigger)HarmonyLib.AccessTools.Field(bc.GetType(), "_cameraBlock").GetValue(bc);
                    var seq = Scene2d.Active.GetGameObjectsOfType<Paris.Game.Triggers.CameraBlockSequencer>().Cast<Paris.Game.Triggers.CameraBlockSequencer>().FirstOrDefault();
                    Log.Write($"self-test ROOM {p[1]}: {Scene2d.Active.SceneID} camera {Scene2d.Active.CurrentCamera?.Position} forced {Scene2d.ForcedSpawnPos} next block {next?.Name} block {now?.Name} " +
                              $"sequencer {(seq == null ? "-" : string.Join(",", seq.CamBlocks.Where(x => x.Active).Select(x => x.Name + (x.Done ? "+" : ""))))}");
                    break;
                case "holders": Holders(); break;
                case "mark":
                case "note": break;
                case "quit": Log.Write("self-test: the end"); System.Diagnostics.Process.GetCurrentProcess().Kill(); break;
                default: done = NetTest.Command(p, _waited); break; // (online co-op: dev\NetTest.cs)
            }
            if (done)
            {
                Log.Write($"self-test u{_update}: {_script[_at]} ({_waited}) [{Context}] {Where()}");
                _at++;
                _waited = 0;
            }
            else if (_waited > 60 * 60 && p[0] != "saves" && p[0] != "rushat")
            {
                Log.Write($"self-test: STUCK at {_script[_at]} [{Context}] {cm?.State}");
                _shot = "stuck";
                _script[_at] = "quit";
                _waited = 0;
            }
        }

        // Everything there is, nothing left out but .NET's own insides: what still leads to a scene that isn't in use
        sealed class Everything : Policy
        {
            protected override bool IsGame(Assembly a) => base.IsGame(a) || a.GetName().Name == "FNA" || a.GetName().Name == "Steamworks.NET";
            protected override bool StaticsOf(Type t) => true;
        }

        static void Holders()
        {
            var policy = new Everything();
            var w = new Walker(policy, new Dictionary<Type, TypePlan>());
            foreach (var f in policy.Statics())
                try { w.Add(f.GetValue(null)); } catch (Exception) { }
            w.Run();
            Survey.PathPolicy = policy;
            var now = new HashSet<object>(ByReference.Comparer);
            for (int i = 0; i < w.Count; i++)
                if (w.Objects[i] is Scene2d)
                    Log.Write($"self-test HOLDER {(w.Objects[i] == Scene2d.Active ? "(in use) " : "")}{w.Objects[i].GetType().Name} <- {Survey.From(w, i)}");
            Log.Write($"self-test HOLDERS: {w.Count} objects");
        }

        static Keys Parse(string k) => (Keys)Enum.Parse(typeof(Keys), k, true);

        static string Where()
        {
            var p = Scene2d.Active?.Players.Values.OfType<Paris.Game.Actor.Player>().FirstOrDefault();
            return p == null ? "music " + Paris.Engine.Audio.AudioManager.Singleton.CurrentMusicName : $"player ({p.Position.X:F2}, {p.Position.Y:F2}) hp {p.HP} score {p.Score}; stage time {Paris.Game.GameInfo.Singleton.TimeInStage:F2}; " +
                                    $"{Scene2d.Active.GameObject2dList.Count(g => g.GameObject is Paris.Game.Actor.Enemy e && e.Active)} enemies; music {Paris.Engine.Audio.AudioManager.Singleton.CurrentMusicName}";
        }

        static readonly FieldInfo _resources = AccessTools.Field(typeof(GraphicsDevice), "resources");
        static readonly FieldInfo _display = AccessTools.Field(typeof(ContextManager), "_displayRenderTarget");

        // (the window's own picture is bigger and filtered, and has the messages: they're drawn after the game's)
        static void Drawn(Microsoft.Xna.Framework.Game __instance)
        {
            if (_shot == null)
                return;
            var g = __instance.GraphicsDevice;
            int w = g.PresentationParameters.BackBufferWidth, h = g.PresentationParameters.BackBufferHeight;
            var px = new byte[w * h * 4];
            g.GetBackBufferData(px);
            for (int i = 0; i < px.Length; i += 4) { var t = px[i]; px[i] = px[i + 2]; px[i + 2] = t; px[i + 3] = 255; }
            using (var b = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                Marshal.Copy(px, 0, d.Scan0, px.Length);
                b.UnlockBits(d);
                b.Save(Path.Combine(_out, _shot + ".png"));
            }
            _shot = null;
        }
    }
}
