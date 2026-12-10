using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Paris.Engine;
using Paris.Engine.Context;
using Paris.Engine.Graphics;
using Paris.Engine.Save;
using Paris.Engine.Scene;
using Paris.Game;
using Paris.Game.Controller;
using Paris.System.Input;

// The real game, run one frame at a time:
// - started the way its own developer entry point does it (GameSettings.GameContextEntryPoint "Stage:<name>": straight
//   into the stage's context after its startup), with the player that character select would have made: a scripted
//   controller, its input set every stage frame from the recording;
// - its random generator seeded as the stage starts loading (as the oracle does), sounds timed in game time;
// - every update exactly one 1/60 s step of its main loop, then one draw, recorded (no wall clock anywhere).
static partial class Runner
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static Dictionary<string, string> _opts;
    static Scn _scn;
    static ScriptedController _controller;
    static int _seed;
    static string _stageName, _character;
    static int? _difficulty;
    static Twister _twister;
    static string _worldMap;     // (--worldmap: the stages completed in its save)
    static bool _howToPlay;      // (--howtoplay)
    static Take _take;           // (--take: the port's run to replay and check against)
    static int _audioOffset;
    static string _audioPath;    // (--audio)
    static readonly List<string> _audioMarks = new List<string>();
    static readonly Stopwatch _wall = new Stopwatch();
    static double _audioOpen, _frame0Wall, _paceStart = -1, _maxLag;
    static long _paceBytes;

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint ms);     // (the sounds' clock: the take's pauses kept it going while the game was halted)

    static int _update;          // (the game's updates so far: one frame each)
    static int _stageFrame = -1; // (the stage's frames ticked: -1 before its first)
    static int _stageTicks;      // (Stage.Tick calls this update)
    static long _draws;          // (the random draws since the first stage frame, as the oracle counts them)
    static int _lastMti = -1;
    static int _mismatches;
    static readonly FieldInfo _mtiField = AccessTools.Field(typeof(Paris.MersenneTwister), "_mti");
    static readonly FieldInfo _randomField = AccessTools.Field(typeof(Paris.ParisMath), "_random");

    static string Opt(string key, string def = null) => _opts.TryGetValue(key, out var v) ? v : def;

    public static int Run(Dictionary<string, string> opts)
    {
        _opts = opts;
        _menu = Opt("menu");
        _stageName = Opt("stage", "1"); // (its number, or the stage list's name: Stage01)
        if (int.TryParse(_stageName, out int stageNumber))
            _stageName = $"Stage{stageNumber:D2}";
        _character = Opt("char", "Leo");
        _seed = int.Parse(Opt("seed", "1"));
        if (Opt("difficulty") is string d)
            _difficulty = int.Parse(d);
        if (Opt("scn") is string scnPath)
            _scn = new Scn(scnPath);
        if (Opt("take") is string takePath)
        {
            _take = new Take(takePath);
            _stageName = _take.StageName;
            _character = _take.Character;
            _difficulty = _take.Difficulty;
            Console.WriteLine($"take {Path.GetFileName(takePath)}: {_take.StagePath}, {_take.Character}, palette {_take.Palette}, " +
                              $"difficulty {_take.Difficulty}, {_take.Frames.Count} frames, {_take.Events.Count} events, generator at {_take.RngAtLoad.Mti} -> {_take.RngAtStart.Mti}" +
                              (_take.Carry ? $", carried score {_take.Score} lives {_take.Lives}" : ""));
        }
        int frames = int.Parse(Opt("frames", _take != null ? _take.Frames.Count.ToString() : _scn != null ? _scn.Frames.Count.ToString() : "600"));
        Console.WriteLine($"stage {_stageName}, {_character}, seed {_seed}, {frames} frames" +
                          (_scn != null ? $", input and checks from {Path.GetFileName(Opt("scn"))} ({_scn.Frames.Count} frames)" : ""));

        if (Opt("log") is string logPath)
        {
            var config = new NLog.Config.LoggingConfiguration();
            var target = new NLog.Targets.FileTarget("file") { FileName = logPath, Layout = "${level:uppercase=true} ${logger} ${message}" };
            config.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, target);
            NLog.LogManager.Configuration = config;
        }

        // As the game's Program.Main sets things up (its command line's /windowed and /singlethread flags too: no
        // display mode change, loading on this thread), sound going nowhere unless --sound.
        Environment.SetEnvironmentVariable("SDL_AUDIO_CHANNELS", "2");
        // (--audio out.wav: the game's sound as it mixes it, through SDL's disk driver: the frames then go at 60 a second
        // of wall time so the sound keeps up; compose.py lines it up with the frames)
        _audioPath = Opt("audio");
        if (_audioPath != null)
        {
            Environment.SetEnvironmentVariable("SDL_AUDIODRIVER", "disk");
            Environment.SetEnvironmentVariable("SDL_DISKAUDIOFILE", _audioPath + ".raw");
            timeBeginPeriod(1);
        }
        else if (Opt("sound") == null)
            Environment.SetEnvironmentVariable("SDL_AUDIODRIVER", "dummy");
        _wall.Start();
        SDL2.SDL.SDL_SetHint("SDL_AUDIO_CHANNELS", "2");
        try { SoundEffect.MasterVolume = SoundEffect.MasterVolume; }
        catch (NoAudioHardwareException) { }
        _audioOpen = _wall.Elapsed.TotalSeconds; // (the sound device opened: the disk driver's file starts here)
        Environment.SetEnvironmentVariable("FNA_GAMEPAD_NUM_GAMEPADS", "6");
        SettingsSaveGame.ForceStartDisplayMode = WindowDisplayMode.Windowed;
        // (contexts load on the game's loading thread, waited for at once: its /singlethread path skips the title card's
        // wait and never fades the stage in, leaving the game "loading" (which mutes animation sounds) on a black screen)
        ContextManager.ThreadedSaveSystem = false;
        Renderer.ForcedScale = float.Parse(Opt("scale", "4"));

        Patch();
        Threading.EnsureUIThread();
        var game = new global::Paris.Paris();
        Threading.ProcessorCount = 4;
        Threading.SetThreadType(Threading.Type.Main);
        game.IsFixedTimeStep = false;
        Renderer.Singleton.VSync = false;
        ApplySettings();
        // (--worldmap Stage01,Stage02: the story's world map instead, a fresh save with those stages completed once (the
        // last one the last played), the hero at --map-pl and --map-score; each of its HUD's ticks is a frame)
        _worldMap = Opt("worldmap");
        // (--howtoplay [--htp-story]: the How To Play from its context switch, as from the main menu: ContextManager's
        // load and fade in; each of its HUD's ticks is a frame)
        _howToPlay = Opt("howtoplay") != null;
        if (_menu != null)
            Paris.Game.Data.GameSettings.Singleton.GameContextEntryPoint = MenuEntry();
        else if (_howToPlay)
            Paris.Game.Data.GameSettings.Singleton.GameContextEntryPoint = Paris.Game.Data.GameSettings.Singleton.GameContextHowToPlay;
        else if (_worldMap != null)
            Paris.Game.Data.GameSettings.Singleton.GameContextEntryPoint = Paris.Game.Data.GameSettings.Singleton.GameContextWorldMap;
        else
        Paris.Game.Data.GameSettings.Singleton.GameContextEntryPoint = _take != null && _take.Survival
            ? typeof(Paris.Game.System.SurvivalContext).AssemblyQualifiedName // (straight into a survival run: SurvivalContext's Init sets it up)
            : "Stage:" + _stageName;

        // Game.Run without its loop: initialize (the window stays hidden: FNA shows it when its loop starts), active
        var gameType = typeof(Microsoft.Xna.Framework.Game);
        MethodInfo M(string name) => gameType.GetMethod(name, All, null, name == "Update" || name == "Draw" ? new[] { typeof(GameTime) } : Type.EmptyTypes, null);
        var update = M("Update");
        var draw = M("Draw");
        var beginDraw = M("BeginDraw");
        var endDraw = M("EndDraw");
        Call(M("DoInitialize"), game);
        gameType.GetProperty("IsActive", All).SetValue(game, true);

        // The pictures: the game's own frame (ContextManager's display target, at the game's resolution, before it's
        // scaled to the window through the display filter). Not the window's backbuffer: FNA3D's D3D11 driver makes a
        // staging texture for each read of it and never frees them (a frame's worth of memory every frame).
        var display = (Microsoft.Xna.Framework.Graphics.RenderTarget2D)AccessTools.Field(typeof(ContextManager), "_displayRenderTarget").GetValue(ContextManager.Singleton);
        int w = display.Width, h = display.Height;
        Console.WriteLine($"rendering {game.GraphicsDevice.PresentationParameters.BackBufferWidth}x{game.GraphicsDevice.PresentationParameters.BackBufferHeight}, recording the game's {w}x{h} frame");
        var capture = Opt("video") is string video ? new Capture(video, w, h) : null;
        string shots = Opt("shots");
        int shotEvery = int.Parse(Opt("shot-every", "600"));
        if (shots != null)
            Directory.CreateDirectory(shots);
        var pixels = new byte[w * h * 4];

        var step = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60);
        bool traceStart = Opt("trace-start") != null;
        // (--video-from n: the video from stage frame n on; --pace-from n: real time from stage frame n on, as fast as
        // it goes before, for --audio: the sound's only wanted from about there)
        int videoFrom = int.Parse(Opt("video-from", "0")), paceFrom = int.Parse(Opt("pace-from", "-1"));
        int pacedUpdates = 0;
        // (--card-shot out.png [--card-at n]: the stage's title card, n updates (90) after it's fully faded in, then the
        // run ends)
        string cardShot = Opt("card-shot");
        int cardAt = int.Parse(Opt("card-at", "90")), cardIn = 0;
        var watch = Stopwatch.StartNew();
        int code = 0;
        try
        {
            int lastFrame = -1, lastFrameUpdate = 0;
            while (_stageFrame + 1 < frames)
            {
                // (the stage no longer ticking, 20 s of updates on: the game's moved on (a game over): the run ends)
                if (_stageFrame != lastFrame)
                {
                    lastFrame = _stageFrame;
                    lastFrameUpdate = _update;
                }
                else if (_stageFrame >= 0 && _update - lastFrameUpdate > 12000)
                {
                    Console.WriteLine($"the stage stopped ticking after frame {_stageFrame} (update {lastFrameUpdate})");
                    break;
                }
                GameTimeAudio.Frame = _update + _audioOffset;
                var gt = new GameTime(TimeSpan.FromTicks(step.Ticks * _update), step);
                _stageTicks = 0;
                Call(update, game, gt);
                if (traceStart && _stageFrame < 30)
                    TraceStart();
                // (the card fully shown: its song timer running, which starts once it's faded in)
                if (cardShot != null && _stageFrame < 0 && (float)_songTimerField.GetValue(ContextManager.Singleton) > 0 &&
                    ((Paris.Engine.Graphics.FadeFX)_titleFadeField.GetValue(ContextManager.Singleton)).Fadestate == FadeState.FadedIn)
                    cardIn++;
                if (_stageTicks > 1)
                    throw new InvalidOperationException($"update {_update}: {_stageTicks} stage frames in one update");
                if (_stageTicks == 1)
                {
                    // (--audio: where the sound file was as the frame happened: its wall time, its size)
                    if (_audioPath != null)
                        _audioMarks.Add($"{_stageFrame} {_wall.Elapsed.TotalSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture)} {new FileInfo(_audioPath + ".raw").Length}");
                    Check(_stageFrame);
                    Twister.Frame = _stageFrame + 1;
                }
                if ((bool)Call(beginDraw, game))
                {
                    Call(draw, game, gt);
                    bool grab = _stageFrame >= videoFrom && _stageFrame >= 0 && _stageTicks == 1;
                    if (grab && (capture != null || (shots != null && _stageFrame % shotEvery == 0)))
                    {
                        display.GetData(pixels);
                        capture?.Write(pixels);
                        if (shots != null && _stageFrame % shotEvery == 0)
                            Capture.SavePng(pixels, w, h, Path.Combine(shots, $"f{_stageFrame:D6}.png"));
                    }
                    // (--shot-anchor <event text>: the updates counted from the first event with that text: a000123.png)
                    int shotAt = _shotAnchor >= 0 ? _update - _shotAnchor : Opt("shot-anchor") != null ? int.MinValue : _update;
                    if (MenuMode && shots != null && _shotUpdates.Contains(shotAt))
                    {
                        display.GetData(pixels);
                        Capture.SavePng(pixels, w, h, Path.Combine(shots, Opt("shot-anchor") != null ? $"a{shotAt:D6}.png" : $"u{_update:D6}.png"));
                    }
                    if (cardShot != null && cardIn == cardAt)
                    {
                        display.GetData(pixels);
                        Capture.SavePng(pixels, w, h, cardShot);
                        Console.WriteLine($"title card: {cardShot} (update {_update})");
                    }
                    Call(endDraw, game);
                }
                _update++;
                StatesAfterUpdate();
                DiskAfterUpdate();
                if (cardShot != null && cardIn >= cardAt)
                    break;
                if (_audioPath != null && (paceFrom < 0 || _stageFrame >= paceFrom))
                {
                    // (60 updates a second of wall time, from the first; or, --pace audio (the default), an update per
                    // 800 samples the disk driver has written: when the game's mixing is slow it writes slower than
                    // real time, and the game then waits for it, its sound in step with its frames)
                    if (_paceStart < 0)
                    {
                        _paceStart = _wall.Elapsed.TotalSeconds;
                        _paceBytes = new FileInfo(_audioPath + ".raw").Length;
                    }
                    pacedUpdates++;
                    if (Opt("pace", "audio") == "audio")
                    {
                        long want = _paceBytes + (long)pacedUpdates * 800 * 8 - 32768;
                        var waited = Stopwatch.StartNew();
                        while (new FileInfo(_audioPath + ".raw").Length < want && waited.ElapsedMilliseconds < 2000)
                            System.Threading.Thread.Sleep(1);
                    }
                    else
                    {
                        double target = _paceStart + pacedUpdates / 60.0, now = _wall.Elapsed.TotalSeconds;
                        if (target > now)
                            System.Threading.Thread.Sleep((int)((target - now) * 1000));
                        else if (_stageFrame >= 0)
                            _maxLag = Math.Max(_maxLag, now - target);
                    }
                }
                // (before the stage: its loads run on threads in wall time; updates spun flat out starve them when the
                // machine's busy, so a breath each)
                if (_stageFrame < 0)
                    System.Threading.Thread.Sleep(2);
                if (_stageFrame < 0 && _update > 60 * 1200)
                    throw new InvalidOperationException("the stage didn't start in 20 minutes of updates");
                if (_stageFrame >= 0 && _stageFrame % 600 == 0 && _stageTicks == 1)
                    Console.WriteLine($"frame {_stageFrame} (update {_update}, {watch.Elapsed.TotalSeconds:F0} s, memory {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB, private {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB)");
            }
            Console.WriteLine($"done: {_stageFrame + 1} stage frames, {_update} updates, {watch.Elapsed.TotalSeconds:F0} s" +
                              (_take != null ? $", {(_mismatches == 0 ? "every frame matched the port's take" : _mismatches + " frames differed from the port's take, the first " + _firstMismatch)}" : _scn != null ? $", {(_mismatches == 0 ? "every checked frame matched the recording" : _mismatches + " frames differed from the recording")}" : ""));
        }
        catch (Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null)
                e = e.InnerException;
            Console.WriteLine($"stopped at update {_update}, stage frame {_stageFrame}: {e}");
            code = 1;
        }
        capture?.Finish();
        if (_audioPath != null)
        {
            // (the driver's file as it is: the program then ends at once, as the game's own Main does, since the sound
            // shutting down would start the file again)
            double end = _wall.Elapsed.TotalSeconds;
            string pcm = _audioPath + ".raw";
            long bytes = new FileInfo(pcm).Length;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            File.WriteAllText(_audioPath + ".json", string.Format(inv,
                "{{\"pcm\": \"{0}\", \"format\": \"f32le\", \"rate\": 48000, \"channels\": 2, \"open\": {1}, \"frame0\": {2}, \"end\": {3}, \"bytes\": {4}, \"max_lag\": {5}}}",
                pcm.Replace("\\", "/"), _audioOpen, _frame0Wall, end, bytes, _maxLag));
            File.WriteAllLines(_audioPath + ".frames", _audioMarks);
            Console.WriteLine($"sound: {bytes / 384000.0:F1} s of audio over {end - _audioOpen:F1} s; frame 0 at {_frame0Wall - _audioOpen:F2} s; worst lag {_maxLag * 1000:F0} ms");
        }
        _twister?.Close();
        Console.Out.Flush();
        if (_audioPath != null)
            Process.GetCurrentProcess().Kill();
        Environment.Exit(code);
        return code;
    }

    static object Call(MethodInfo m, object o, params object[] args) => m.Invoke(o, args);

    // --trace-start: each update from the title card's last second to the stage's frame 30: whether the stage ticked,
    // the title card's fade, ContextManager's fade and loading state (what the port's stage start has to do)
    static readonly FieldInfo _fadeFXField = AccessTools.Field(typeof(ContextManager), "_fadeFX");
    static readonly FieldInfo _loadingStateField = AccessTools.Field(typeof(ContextManager), "_loadingState");
    static readonly FieldInfo _justDoneField = AccessTools.Field(typeof(ContextManager), "_justDoneLoading");
    static readonly FieldInfo _titleFadeField = AccessTools.Field(typeof(Paris.Game.GameContextManager), "_titleCardFade");
    static readonly FieldInfo _songTimerField = AccessTools.Field(typeof(Paris.Game.GameContextManager), "_songPlayingTimer");

    static void TraceStart()
    {
        var cm = ContextManager.Singleton;
        var title = (Paris.Engine.Graphics.FadeFX)_titleFadeField.GetValue(cm);
        float song = (float)_songTimerField.GetValue(cm);
        if (title.Fadestate == FadeState.FadedIn && song > 1f / 60 && _stageFrame < 0)
            return;
        var fade = (Paris.Engine.Graphics.FadeFX)_fadeFXField.GetValue(cm);
        Console.WriteLine($"trace update {_update}: stage ticked {_stageTicks} (frame {_stageFrame}), card {title.Fadestate} " +
                          $"{title.CurrentFadeIntensity:F4} song {song:F4}, fade {fade.Fadestate} {fade.CurrentFadeIntensity:F4}, " +
                          $"loading {_loadingStateField.GetValue(cm)} justDone {_justDoneField.GetValue(cm)} Loading {cm.Loading}");
    }

    // ---- The game, patched ----

    static void Patch()
    {
        var h = new Harmony("tmn3ds.syncdemo");
        TmntSavestates.Resources.Install(h);
        // --hitboxes: the tool's hitbox view drawn every frame (src\Hitboxes.cs), which must leave the game playing the same
        if (Opt("hitboxes") != null)
        {
            TmntSavestates.Hitboxes.Install(h);
            TmntSavestates.Hitboxes.On = true;
        }
        // Nothing online and nothing of the player's written: no Steam, Epic or Discord, no analytics, no saves.
        foreach (var (type, names) in new[]
                 {
                     (typeof(SteamHelper), new[] { "Init", "Tick", "Uninit" }),
                     (typeof(EpicHelper), new[] { "Init", "Tick", "Uninit" }),
                     (typeof(DiscordManager), new[] { "Init", "Tick", "Uninit", "SetStatus" }),
                     (typeof(GameAnalytics), new[] { "Init", "PostUserInfo", "PostInfo", "Uninit" }),
                 })
            foreach (var m in type.GetMethods(All | BindingFlags.DeclaredOnly).Where(m => names.Contains(m.Name) && m.ReturnType == typeof(void)))
                h.Patch(m, prefix: new HarmonyMethod(typeof(Runner), nameof(Skip)));
        // (GameInfo.StartSurvival unlocks the online lobby: nothing online here)
        h.Patch(AccessTools.Method(typeof(Paris.Engine.System.Networking.NetworkManager), "ChangeLobbyLocked"),
            prefix: new HarmonyMethod(typeof(Runner), nameof(Skip)));
        h.Patch(AccessTools.Method(typeof(SaveSystem), "Save"), prefix: new HarmonyMethod(typeof(Runner), nameof(NoSave)));
        h.Patch(AccessTools.Method(typeof(SaveSystemBase), "Delete"), prefix: new HarmonyMethod(typeof(Runner), nameof(NoDelete)));
        h.Patch(AccessTools.Method(typeof(SaveSystem), "DeleteSave"), prefix: new HarmonyMethod(typeof(Runner), nameof(Skip)));
#if !NETFRAMEWORK
        // (the .NET 8 build, for comparing runtimes: the save folder's access check uses a .NET Framework-only API)
        h.Patch(AccessTools.Method(typeof(SaveSystem), "GetOSPath"), prefix: new HarmonyMethod(typeof(Runner), nameof(OSPath)));
#endif
        // FNA's content root is the program's folder: the game's (its file opens, as TitleLocation.Path is inlined)
        h.Patch(AccessTools.PropertyGetter(typeof(Microsoft.Xna.Framework.Game).Assembly.GetType("Microsoft.Xna.Framework.TitleLocation"), "Path"),
            prefix: new HarmonyMethod(typeof(Runner), nameof(TitlePath)));
        h.Patch(AccessTools.Method(typeof(Microsoft.Xna.Framework.TitleContainer), "OpenStream"),
            prefix: new HarmonyMethod(typeof(Runner), nameof(TitleFile)));

        // The frame: one step of the main loop exactly (Paris.Tick's own step), the stage's frames counted
        var paris = typeof(global::Paris.Paris);
        h.Patch(paris.GetMethod("Tick", All, null, new[] { typeof(float) }, null), prefix: new HarmonyMethod(typeof(Runner), nameof(FixedStep)));
        // (not Paris.StartInit: its preloaders are found through Assembly.GetCallingAssembly, which a patched copy of it
        // isn't; AttackListPreload, which links every attack to the next in its combo, never ran)
        var stage = typeof(Paris.Game.System.Stage);
        h.Patch(AccessTools.Method(stage, "Init"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeStageInit)));
        // (a survival take: the run set up as the character select's StartSurvival does, before the switch to its first
        // context (not in its Init: GamePlayerInfo.ComboPoints reaches for the current survival context's manager, not
        // made yet there); each of its contexts' ticks is a frame, as a stage's)
        h.Patch(typeof(ContextManager).GetMethod("SwitchToContext", All, null, new[] { typeof(string), typeof(bool) }, null),
            prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeSwitchToContext)), postfix: new HarmonyMethod(typeof(Runner), nameof(WaitForLoad)));
        h.Patch(AccessTools.Method(stage, "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeStageTick)));
        var survival = typeof(Paris.Game.System.SurvivalContext);
        h.Patch(AccessTools.Method(survival, "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeStageTick)));
        if (Opt("worldmap") != null)
        {
            h.Patch(AccessTools.Method(typeof(Paris.Game.HUD.WorldMap), "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeMapTick)));
            h.Patch(AccessTools.Method(typeof(ContextManager), "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeContextTick)),
                postfix: new HarmonyMethod(typeof(Runner), nameof(AfterContextTick)));
        }
        if (Opt("menu") != null)
            PatchMenu(h);
        if (Opt("howtoplay") != null)
            h.Patch(AccessTools.Method(typeof(Paris.Game.HUD.HowToPlay), "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(BeforeHtpTick)),
                postfix: new HarmonyMethod(typeof(Runner), nameof(AfterHtpTick)));
        // --debug-sound <first frame>-<last frame>: every sound an animation asks for, and every SFX.Play, in those frames
        if (Opt("debug-sound") is string ds)
        {
            var parts = ds.Split('-');
            _debugFrom = int.Parse(parts[0]);
            _debugTo = int.Parse(parts[parts.Length - 1]);
            h.Patch(AccessTools.Method(typeof(Paris.Engine.Graphics.Animations.AnimatedObject2d), "ProcessAnimationMessages"),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugAnimMessages)));
            h.Patch(AccessTools.Method(typeof(Paris.Engine.Audio.SFX), "Play"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugSfxPlay)));
            foreach (var name in new[] { "ShouldAttack", "CheckHeavyAttack", "TryStartAttack", "ShouldJump" })
                h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Player), name), postfix: new HarmonyMethod(typeof(Runner), nameof(DebugPlayerCall)));
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Player), "BaseStateAttack"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugBaseStateAttack)));
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Character), "ApplyAttack"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugApplyAttack)),
                    postfix: new HarmonyMethod(typeof(Runner), nameof(DebugApplyAttackResult)));
            if (Opt("watch-anim") is string wa)
            {
                _watchAnim = wa;
                h.Patch(AccessTools.Method(typeof(Paris.Engine.Graphics.Animations.AnimatedObject2d), "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugAnimTick)));
                h.Patch(AccessTools.PropertySetter(typeof(Paris.Engine.Graphics.Animations.AnimatedObject2d), "Paused"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugAnimPaused)));
                h.Patch(AccessTools.Method(typeof(Paris.Engine.GameObject2d), "UpdateScreenVisibility"), postfix: new HarmonyMethod(typeof(Runner), nameof(DebugVisibility)));
                h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Player), "TeleportToClimbOutPosition"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugClimbOut)));
            }
        }
        // --debug-shadow <first frame>-<last frame> [--watch-shadow <set path part>]: every ShadowRenderer.Render in those
        // frames (its source, position, floor height, override animation), and the owner's state
        if (Opt("debug-shadow") is string dsh)
        {
            var parts = dsh.Split('-');
            _debugFrom = int.Parse(parts[0]);
            _debugTo = int.Parse(parts[parts.Length - 1]);
            _watchShadow = Opt("watch-shadow", "");
            h.Patch(AccessTools.Method(typeof(Paris.Game.Effects.ShadowRenderer), "Render"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugShadow)));
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Character), "RenderShadow"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugCharShadow)));
        }
        // --debug-player <first frame>-<last frame>: each player's Render in those frames (state, animation, palette, its
        // tinted flash and the shader parameters it gives, status effects, the animator's color)
        if (Opt("debug-player") is string dpl)
        {
            var parts = dpl.Split('-');
            _debugFrom = int.Parse(parts[0]);
            _debugTo = int.Parse(parts[parts.Length - 1]);
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Player), "Render"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugPlayerRender)));
        }
        // --debug-combo: every change of a player's combo points (GamePlayerInfo.ComboPoints), with its hit tally after
        if (Opt("debug-combo") != null)
            h.Patch(AccessTools.PropertySetter(typeof(Paris.Game.System.GamePlayerInfo), "ComboPoints"),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugComboBefore)), postfix: new HarmonyMethod(typeof(Runner), nameof(DebugComboAfter)));
        // --debug-powerlevel: every story power level up (Player.UpdatePowerLevel: the score, power level, HP and max HP
        // before and after)
        if (Opt("debug-powerlevel") != null)
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.Player), "UpdatePowerLevel"),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugPowerBefore)), postfix: new HarmonyMethod(typeof(Runner), nameof(DebugPowerAfter)));
        // --debug-deactivate <name part>:<first>-<last>: an object of that name made inactive then, with the call stack
        if (Opt("debug-deactivate") is string dda)
        {
            var dp = dda.Split(':');
            _deactivateWatch = dp[0];
            var dr = dp[1].Split('-');
            _deactivateFrom = int.Parse(dr[0]);
            _deactivateTo = int.Parse(dr[dr.Length - 1]);
            h.Patch(AccessTools.PropertySetter(typeof(Paris.Engine.GameObject2d), "Active"),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugDeactivate)));
        }
        // --debug-spawn <template part>: every pool spawn of a template with that part, with the call stack
        if (Opt("debug-spawn") is string dsp)
        {
            _spawnWatch = dsp;
            h.Patch(AccessTools.Method(typeof(Paris.Engine.Scene.GameObjectPoolManager), "SpawnObject",
                    new[] { typeof(string), typeof(Vector3), typeof(Guid), typeof(bool), typeof(bool), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(Runner), nameof(DebugSpawn)));
        }
        // --debug-rawdraw <first>-<last>: the draws the rng log can't see (DoSampleInteger(), NextBytes), with the stack
        if (Opt("debug-rawdraw") is string drd)
        {
            var dr = drd.Split('-');
            _rawFrom = int.Parse(dr[0]);
            _rawTo = int.Parse(dr[dr.Length - 1]);
            h.Patch(AccessTools.Method(typeof(Paris.MersenneTwister), "DoSampleInteger", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugRawDraw)));
            h.Patch(AccessTools.Method(typeof(Paris.RandomInternals.RandomSource), "NextBytes", new[] { typeof(byte[]) }),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugRawDraw)));
            h.Patch(AccessTools.Method(typeof(Paris.MersenneTwister), "genrand_int32"),
                prefix: new HarmonyMethod(typeof(Runner), nameof(DebugGenrand)));
        }
        // --debug-shield <first frame>-<last frame>: each EnforcerShield.Render in those frames (its animation, palette,
        // damage, the owner's palette and flash)
        if (Opt("debug-shield") is string dsd)
        {
            var parts = dsd.Split('-');
            _debugFrom = int.Parse(parts[0]);
            _debugTo = int.Parse(parts[parts.Length - 1]);
            h.Patch(AccessTools.Method(typeof(Paris.Game.Actor.EnforcerShield), "Render"), prefix: new HarmonyMethod(typeof(Runner), nameof(DebugShieldRender)));
        }
        // --trace-resets: every object's Reset during the stage's load, with the random draws it made (its own body's)
        if (Opt("trace-resets") != null)
            foreach (var t in typeof(Paris.Game.Actor.Enemy).Assembly.GetTypes().Concat(typeof(Paris.Engine.GameObject2d).Assembly.GetTypes()))
            {
                if (!typeof(Paris.Engine.GameObject2d).IsAssignableFrom(t))
                    continue;
                var m = t.GetMethod("Reset", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m != null && !m.IsAbstract)
                    h.Patch(m, prefix: new HarmonyMethod(typeof(Runner), nameof(ResetBefore)), postfix: new HarmonyMethod(typeof(Runner), nameof(ResetAfter)));
            }
        if (Opt("audio-clock") != "wall") // (--audio-clock wall: FNA's own, as the stage oracle runs)
            GameTimeAudio.Install(h);
    }

    static bool Skip() => false;

    // (--trace-resets: a Reset's own draws, its overrides' calls nested inside counted apart)
    static readonly Stack<(object, int, long)> _resets = new Stack<(object, int, long)>();
    static long _resetDraws;
    static int _resetDepth;

    static void ResetBefore(Paris.Engine.GameObject2d __instance, MethodBase __originalMethod)
    {
        if (_twister == null || !_stageLoading)
            return;
        _resets.Push((__instance, _resetDepth++, Twister.Count));
    }

    static void ResetAfter(Paris.Engine.GameObject2d __instance, MethodBase __originalMethod)
    {
        if (_twister == null || !_stageLoading || _resets.Count == 0)
            return;
        var (o, depth, start) = _resets.Pop();
        _resetDepth--;
        long n = Twister.Count - start;
        if (depth == 0 && n > 0)
        {
            int index = Scene2d.Active?.GameObject2dList.FindIndex(g => ReferenceEquals(g.GameObject, o)) ?? -2;
            Console.WriteLine($"  reset {__originalMethod.DeclaringType.Name} {__instance.GetType().Name} '{__instance.Name}' list {index} active {__instance.Active}: {n} draws");
            if (Opt("trace-resets") == __instance.Name)
                Console.WriteLine("    from " + string.Join(" < ", new StackTrace(1).GetFrames().Select(fr => fr.GetMethod()).Where(m => m?.DeclaringType?.Namespace?.StartsWith("Paris") == true)
                    .Take(9).Select(m => m.DeclaringType.Name + "." + m.Name)));
        }
    }

    static bool OSPath(ref string __result)
    {
        __result = Environment.GetFolderPath(Environment.SpecialFolder.Personal); // (SaveSystem.GetOSPath's, on Windows)
        return false;
    }

    static int _debugFrom = -1, _debugTo = -2;
    static bool Debugging => _stageFrame >= _debugFrom && _stageFrame <= _debugTo;
    static string _watchShadow = "";

    static void DebugShadow(Paris.Game.Effects.ShadowRenderer __instance, float priority)
    {
        var src = __instance.ShadowSource;
        if (!Debugging || src == null || (src.AnimationSetPath ?? "").IndexOf(_watchShadow, StringComparison.OrdinalIgnoreCase) < 0)
            return;
        var p = __instance.ObjectPosition;
        var sp = __instance.ShadowPosition;
        Console.WriteLine($"  f{_stageFrame} shadow {src.AnimationSetPath} #{__instance.GetHashCode() % 10000} type {__instance.ShadowType} vis {__instance.Visible} " +
                          $"obj {p.X:F2},{p.Y:F2},{p.Z:F2} floor {__instance.FloorHeight:F2} at {sp.X:F1},{sp.Y:F1} over {__instance.OverrideAnimationID} " +
                          $"src {src.CurrentAnimationName}#{src.CurrentAnimationID} frame {src.CurrentFrameID} srcvis {src.Visible} prio {priority:F6} rot {__instance.Rotation} " +
                          $"rt {Renderer.Singleton.GraphicsDevice.GetRenderTargets().Length}");
    }

    static void DebugPlayerRender(Paris.Game.Actor.Player __instance)
    {
        if (!Debugging)
            return;
        var fsm = Traverse.Create(__instance).Field("_fsm").GetValue<Paris.System.FSM.FSM>();
        var fx = __instance.TintedFlashEffect;
        string flash = "none";
        if (fx != null && fx.Active)
        {
            fx.GetCurrentShaderParameters(out var col, out var mode);
            var an = fx.Animation;
            string which = an == null ? "color " + fx.FlashColor : an == Paris.Game.Effects.TintedFlashAnimation.HURT ? "HURT" : "anim#" + an.GetHashCode() % 10000;
            flash = $"{which} loop {fx.LoopSetting} t {fx.Timer:F3}/{fx.Duration:F3} -> {(col.HasValue ? col.Value.ToString() : "null")} {mode}";
        }
        var effects = Traverse.Create(__instance).Field("_currentStatusEffects").GetValue<System.Collections.IList>();
        var names = new List<string>();
        if (effects != null)
            foreach (var e in effects)
                names.Add(Traverse.Create(e).Field("Type").GetValue()?.ToString() + ":" + Traverse.Create(e).Field("TimeRemaining").GetValue());
        var a = __instance.Animator;
        var v = Traverse.Create(__instance).Field("_vfxLayerAnimator").GetValue<Paris.Engine.Graphics.Animations.AnimatedObject2d>();
        Console.WriteLine($"  f{_stageFrame} player {__instance.Name} state {fsm?.CurrentState} anim {a.CurrentAnimationName}:{a.CurrentFrameID} delay {a.Delay:F4} paused {a.Paused} " +
                          $"vfx {(v != null && v.Visible ? v.CurrentAnimationName + ":" + v.CurrentFrameID + " delay " + v.Delay.ToString("F4") + " paused " + v.Paused : "hidden")} tex {a.CurrentAnimationTextureID} color {a.AnimColor} " +
                          $"hp {__instance.HP} flash {flash} effects [{string.Join(",", names)}] forcedTint {Renderer.Singleton.ForcedTint}");
    }

    static string _powerBefore;

    static string PowerState(Paris.Game.Actor.Player p) =>
        $"score {p.Score} level {p.GamePInfo.PowerLevel} hp {p.GamePInfo.HP}/{p.GamePInfo.MaxHP} char hp {p.HP}";

    static void DebugPowerBefore(Paris.Game.Actor.Player __instance) => _powerBefore = PowerState(__instance);

    static void DebugPowerAfter(Paris.Game.Actor.Player __instance)
    {
        string now = PowerState(__instance);
        if (now != _powerBefore)
            Console.WriteLine($"  f{_stageFrame} power level: {_powerBefore} -> {now}");
    }

    static int _rawFrom = -1, _rawTo = -2;

    static void DebugGenrand(object __instance)
    {
        if (!ReferenceEquals(__instance, _twister) || _stageFrame < _rawFrom || _stageFrame > _rawTo)
            return;
        var ms = new StackTrace(1).GetFrames().Select(fr => fr.GetMethod()).Where(m => m != null).ToList();
        if (ms.Any(m => m.DeclaringType == typeof(Twister)))
            return;
        Console.WriteLine($"  f{_stageFrame} unlogged draw: " + string.Join(" < ", ms.Take(12).Select(m => m.DeclaringType?.Name + "." + m.Name)));
    }

    static void DebugRawDraw(object __instance, MethodBase __originalMethod)
    {
        if (!ReferenceEquals(__instance, _twister) || _stageFrame < _rawFrom || _stageFrame > _rawTo)
            return;
        Console.WriteLine($"  f{_stageFrame} raw draw {__originalMethod.Name}: " +
                          string.Join(" < ", new StackTrace(1).GetFrames().Select(fr => fr.GetMethod())
                              .Where(m => m?.DeclaringType?.Namespace?.StartsWith("Paris") == true).Take(10)
                              .Select(m => m.DeclaringType.Name + "." + m.Name)));
    }

    static string _spawnWatch = "";

    static void DebugSpawn(string actorTemplate, Vector3 position, Paris.Engine.GameObject2d __result)
    {
        if (actorTemplate == null || !actorTemplate.Contains(_spawnWatch))
            return;
        Console.WriteLine($"  f{_stageFrame} spawn {actorTemplate} -> {__result?.Name} at {position}: " +
                          string.Join(" < ", new StackTrace(1).GetFrames().Select(fr => fr.GetMethod())
                              .Where(m => m?.DeclaringType?.Namespace?.StartsWith("Paris") == true).Take(10)
                              .Select(m => m.DeclaringType.Name + "." + m.Name)));
    }

    static string _deactivateWatch = "";
    static int _deactivateFrom, _deactivateTo;

    static void DebugDeactivate(Paris.Engine.GameObject2d __instance, bool value)
    {
        if (value || !__instance.Active || _stageFrame < _deactivateFrom || _stageFrame > _deactivateTo ||
            __instance.Name == null || !__instance.Name.Contains(_deactivateWatch))
            return;
        Console.WriteLine($"  f{_stageFrame} {__instance.Name} made inactive at {__instance.Position}: " +
                          string.Join(" < ", new StackTrace(1).GetFrames().Select(fr => fr.GetMethod())
                              .Where(m => m?.DeclaringType?.Namespace?.StartsWith("Paris") == true).Take(10)
                              .Select(m => m.DeclaringType.Name + "." + m.Name)));
    }

    static int _comboBefore;

    static void DebugComboBefore(Paris.Game.System.GamePlayerInfo __instance) => _comboBefore = __instance.ComboPoints;

    static void DebugComboAfter(Paris.Game.System.GamePlayerInfo __instance)
    {
        if (__instance.ComboPoints != _comboBefore)
            Console.WriteLine($"  f{_stageFrame} combo {_comboBefore} -> {__instance.ComboPoints} hits {__instance.TotalHitCount}");
    }

    static void DebugShieldRender(Paris.Game.Actor.EnforcerShield __instance)
    {
        if (!Debugging || __instance.Owner == null)
            return;
        var a = __instance.ShieldAnimator;
        var o = __instance.Owner;
        var fx = o.TintedFlashEffect;
        string flash = "none";
        if (fx != null && fx.Active)
        {
            fx.GetCurrentShaderParameters(out var col, out var mode);
            flash = $"{(col.HasValue ? col.Value.ToString() : "null")} {mode}";
        }
        Console.WriteLine($"  f{_stageFrame} shield {o.Name} anim {a.CurrentAnimationName}:{a.CurrentFrameID} tex {a.CurrentAnimationTextureID} vis {a.Visible} " +
                          $"hpRatio {__instance.ShieldDamageTaker.HPRatio:F3} hp {__instance.HP} color {a.AnimColor} ownerTex {o.Animator.CurrentAnimationTextureID} ownerFlash {flash} " +
                          $"set {a.AnimationSetPath}");
    }

    static void DebugCharShadow(Paris.Game.Actor.Character __instance)
    {
        if (!Debugging || (__instance.Animator?.AnimationSetPath ?? "").IndexOf(_watchShadow, StringComparison.OrdinalIgnoreCase) < 0)
            return;
        var fsm = Traverse.Create(__instance).Field("_fsm").GetValue<Paris.System.FSM.FSM>();
        var p = __instance.Position;
        Console.WriteLine($"  f{_stageFrame} RenderShadow {__instance.Name} state {fsm?.CurrentState} " +
                          $"pos {p.X:F2},{p.Y:F2},{p.Z:F2} bodyFloor {__instance.BodyComponent.FloorHeight:F2} visOnScreen {__instance.IsVisibleOnScreen} " +
                          $"shouldRenderShadow {__instance.ShouldRenderShadow} primary {__instance.ShouldRenderPrimaryShadow} animVis {__instance.Animator.Visible}");
    }

    static void DebugAnimMessages(Paris.Engine.Graphics.Animations.AnimatedObject2d __instance, object frame)
    {
        if (!Debugging || frame == null)
            return;
        var messages = (IList)frame.GetType().GetProperty("Messages").GetValue(frame);
        foreach (var m in messages)
            if (m is AnimationAudioMessage am)
                Console.WriteLine($"  f{_stageFrame} anim sound {am.SoundFilename} on {__instance.AnimationSetPath}: enabled {__instance.EnableAnimationMessages}/{__instance.AudioMessageEnabled} visible {__instance.Visible} audible {__instance.IsAudibleOnScreen} loading {ContextManager.Singleton.Loading}");
    }

    static string _watchAnim;
    static void DebugClimbOut(Paris.Game.Actor.Player __instance)
    {
        if (!Debugging)
            return;
        var cams = Paris.Engine.Scene.Scene2d.Active?.GameCameras;
        var cam = __instance.Scene?.CurrentCamera;
        var r = __instance.BodyComponent.CollisionRect;
        Console.WriteLine($"  f{_stageFrame} climb out from {__instance.ClimbOutPosition.X:F3},{__instance.ClimbOutPosition.Y:F3},{__instance.ClimbOutPosition.Z:F3} cam {cam?.Position.X:F3},{cam?.Position.Y:F3} size {cam?.Size.X},{cam?.Size.Y} box {r.X},{r.Y} {r.Width}x{r.Height}");
    }
    static void DebugVisibility(Paris.Engine.GameObject2d __instance)
    {
        if (!Debugging || __instance.Name == null || !__instance.Name.Contains(_watchAnim))
            return;
        var cams = Paris.Engine.Scene.Scene2d.Active?.GameCameras;
        var sz = cams != null && cams.Count > 0 ? cams[0].GetScreenZone() : default(Microsoft.Xna.Framework.Rectangle);
        var z = __instance.GetVisibilityZone();
        var ago = __instance as Paris.Engine.GameObject.AnimatedGameObject;
        Console.WriteLine($"  f{_stageFrame} vis {__instance.Name} zone {z.X},{z.Y} {z.Width}x{z.Height} screen {sz.X},{sz.Y} {sz.Width}x{sz.Height} -> {__instance.IsVisibleOnScreen} audible {__instance.IsAudibleOnScreen} anim {ago?.Animator.CurrentAnimationName} frame {ago?.Animator.CurrentFrameID}");
    }
    static void DebugAnimPaused(Paris.Engine.Graphics.Animations.AnimatedObject2d __instance, bool value)
    {
        if (!Debugging || __instance.CurrentAnimationID < 0 || !__instance.CurrentAnimationName.Contains(_watchAnim) || __instance.Paused == value)
            return;
        var st = new System.Diagnostics.StackTrace(2, false);
        Console.WriteLine($"  f{_stageFrame} anim {__instance.CurrentAnimationName} #{__instance.GetHashCode() % 10000} paused -> {value} from " +
                          string.Join(" < ", st.GetFrames().Take(9).Select(f => f.GetMethod()?.DeclaringType?.Name + "." + f.GetMethod()?.Name)));
    }
    static void DebugAnimTick(Paris.Engine.Graphics.Animations.AnimatedObject2d __instance, float deltaTime)
    {
        if (Debugging && __instance.CurrentAnimationID >= 0 && __instance.CurrentAnimationName.Contains(_watchAnim))
            Console.WriteLine($"  f{_stageFrame} anim {__instance.CurrentAnimationName} #{__instance.GetHashCode() % 10000} vis {__instance.Visible} at {__instance.Position2D.X:F0},{__instance.Position2D.Y:F0} frame {__instance.CurrentFrameID} delay {__instance.Delay:F6} speed {__instance.PlaySpeed:F3} paused {__instance.Paused} finished {__instance.Finished} dt {deltaTime:F6}");
    }

    static void DebugApplyAttack(Paris.Game.Actor.Character __instance, Paris.Engine.GameObject2d attacker, int attackBoxIndex, Paris.Engine.Damage.DamageInfo dmg, int vulnerabilityBoxIndex)
    {
        if (Debugging)
            Console.WriteLine($"  f{_stageFrame} apply {__instance.Name} <- {attacker?.Name} box {attackBoxIndex} vuln {vulnerabilityBoxIndex} ({__instance.GetVulnerabilityBoxName(vulnerabilityBoxIndex)}) owner {dmg?.Owner?.Name} ({dmg?.Owner?.GetType().Name}) blockable {(dmg as Paris.Game.Damage.DamageInfoEx)?.CanBeBlocked} at {__instance.Position.X:F1},{__instance.Position.Y:F1}");
        if (Debugging && attacker != null)
            Console.WriteLine($"    attack box {attacker.GetAttackBox(attackBoxIndex)} attacker y {attacker.Position.Y:R} vuln box {__instance.GetVulnerabilityBox(vulnerabilityBoxIndex)} victim y {__instance.Position.Y:R}");
    }

    static void DebugApplyAttackResult(Paris.Game.Actor.Character __instance, Paris.Engine.Damage.AttackResult __result)
    {
        if (!Debugging || __result == null)
            return;
        var ex = __result as Paris.Game.Combat.AttackResultEx;
        Console.WriteLine($"    -> {__instance.Name} result {__result.Result} overlap {__result.Overlap} normal {__result.Normal} justDied {ex?.VictimHasJustDied} didDamage {__result.DidDamage}");
    }

    static void DebugPlayerCall(MethodBase __originalMethod, object __result)
    {
        if (Debugging)
            Console.WriteLine($"  f{_stageFrame} Player.{__originalMethod.Name} -> {__result}");
    }

    static void DebugBaseStateAttack(Paris.Game.Actor.Player __instance, Paris.System.FSM.FSM.StateStep stateStep)
    {
        if (!Debugging || stateStep != Paris.System.FSM.FSM.StateStep.Tick)
            return;
        var atk = AccessTools.Property(typeof(Paris.Game.Actor.Player), "CurrentPlayerAttack").GetValue(__instance);
        var next = atk?.GetType().GetProperty("NextStationaryAttack")?.GetValue(atk);
        Console.WriteLine($"  f{_stageFrame} BaseStateAttack tick: authority {__instance.HasAuthority} frozen {__instance.IsFrozen} attack {atk?.GetType().GetProperty("Name")?.GetValue(atk)} next stationary {next?.GetType().GetProperty("Name")?.GetValue(next)}");
    }

    static void DebugSfxPlay(Paris.Engine.Audio.SFX __instance, bool forcePlay)
    {
        if (!Debugging)
            return;
        var t = typeof(Paris.Engine.Audio.SFX);
        var effect = t.GetField("_soundEffect", All).GetValue(__instance);
        var insts = (SoundEffectInstance[])t.GetField("_soundEffectInstance", All).GetValue(__instance);
        bool canPlay = false;
        try { canPlay = (bool)t.GetMethod("CanPlay", All).Invoke(__instance, null); } catch (Exception) { }
        bool cooldown = (bool)t.GetProperty("OnCooldown", All).GetValue(__instance);
        Console.WriteLine($"  f{_stageFrame} SFX.Play {__instance.SoundID}: loaded {effect != null} cooldown {cooldown} canPlay {canPlay} force {forcePlay} " +
                          $"instances [{string.Join(", ", (insts ?? new SoundEffectInstance[0]).Select(i => i == null ? "-" : i.State.ToString() + " (" + GameTimeAudio.Describe(i) + ")"))}]");
        var st = new System.Diagnostics.StackTrace(2, false);
        Console.WriteLine("      from " + string.Join(" < ", st.GetFrames().Take(8).Select(f => f.GetMethod()?.DeclaringType?.Name + "." + f.GetMethod()?.Name)));
    }

    static bool TitlePath(ref string __result)
    {
        __result = Program.GameDir;
        return false;
    }

    static void TitleFile(ref string name)
    {
        if (!Path.IsPathRooted(name))
            name = Path.Combine(Program.GameDir, name);
    }

    static bool NoSave(SaveSystemBase __instance)
    {
        foreach (SaveBase s in (IList)AccessTools.Field(typeof(SaveSystemBase), "_saves").GetValue(__instance))
            s.RequestSave = false;
        return false;
    }

    static bool NoDelete(SaveSystemBase __instance)
    {
        foreach (SaveBase s in (IList)AccessTools.Field(typeof(SaveSystemBase), "_saves").GetValue(__instance))
            s.RequestDelete = false;
        return false;
    }

    static void FixedStep(ref float deltaTime) => deltaTime = global::Paris.Paris.FrameStep;

    // Before the stage's context loads (the game's startup done): the game and player character select leaves, as
    // TMNTExtract's oracle sets them up
    static void AddPlayer()
    {
        var info0 = GameInfo.Singleton;
        info0.GameMode = _take != null && _take.Survival ? GameMode.Survival : GameMode.Arcade;
        if (_difficulty.HasValue)
            info0.DifficultySetting = (Paris.Engine.Game.Data.Difficulty)_difficulty.Value;
        _controller = new ScriptedController();
        _controller.Reset();
        var info = new Paris.Game.System.GamePlayerInfo(ParisInputType.Controller1, 0, _controller, null);
        info.Reset();
        var characters = Paris.Game.System.CharacterManager.Singleton.Characters;
        int index = characters.FindIndex(c => string.Equals(c.ActorTemplate, @"Player\" + _character, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new ArgumentException("no character " + _character);
        info.SelectedCharacter = (byte)index;
        // (a save, as the player who joined at the title screen has one: the score only counts with one; a new one, never
        // the player's, and nothing is ever written)
        info.Save = MenuMode ? MenuSave() : new SaveGame(0); // (--menu's entry past the title: the options' save)
        if (_worldMap != null)
        {
            info0.GameMode = GameMode.Story;
            if (Paris.Game.System.Progression.PowerLevelList.Singleton == null)
                Paris.Game.System.Progression.PowerLevelList.Load();
            var save = new SaveGame(0);
            Paris.Engine.StatsManagerBase.Singleton.CanUpdateStats = false;
            var stats = new List<Paris.Engine.Stat>();
            for (int i = 0; i < 64; i++)
                stats.Add(new Paris.Engine.Stat("stat" + i, Paris.Engine.StatType.Int));
            typeof(Paris.Engine.Save.StatsAchievementsSave).GetField("_stats", All).SetValue(save, stats);
            foreach (var st in _worldMap.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                save.LevelsInfo.Add(new SaveGameLevelInfo { StageName = st, CompletionCount = 1, BestTime = 300f });
                save.LastStagePlayed = st;
            }
            // (--map-cameos Stage01:<guid>:Burne,...: cameos picked up there, not yet revealed; --map-revealed <guid>:Burne,...:
            // revealed; --map-waypoint <guid>: the last waypoint visited)
            foreach (var spec in (Opt("map-cameos") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var q = spec.Split(':');
                var id = new Guid(q[1]);
                var type = (Paris.Game.Actor.CameoPickup.CameoType)Enum.Parse(typeof(Paris.Game.Actor.CameoPickup.CameoType), q[2]);
                save.LevelsInfo.First(l => l.StageName == q[0]).CameosPickedUp.Add(id);
                if ((Opt("map-revealed") ?? "").Contains(q[1])) // (revealed already: not to reveal)
                    continue;
                if (!save.UnlockedSideMissionNPCsToReveal.ContainsKey(type))
                    save.UnlockedSideMissionNPCsToReveal[type] = new List<Guid>();
                save.UnlockedSideMissionNPCsToReveal[type].Add(id);
            }
            foreach (var spec in (Opt("map-revealed") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var q = spec.Split(':');
                var type = (Paris.Game.Actor.CameoPickup.CameoType)Enum.Parse(typeof(Paris.Game.Actor.CameoPickup.CameoType), q[1]);
                if (!save.UnlockedSideMissionNPCs.ContainsKey(type))
                    save.UnlockedSideMissionNPCs[type] = new List<Guid>();
                save.UnlockedSideMissionNPCs[type].Add(new Guid(q[0]));
            }
            if (Opt("map-waypoint") is string wp)
                save.LastVisitedWaypoint = new Guid(wp);
            // (--map-redeemable <guid>,...: side missions whose items are all found, their reveal still to show)
            foreach (var g in (Opt("map-redeemable") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                save.RedeemableSideMissionsToReveal.Add(new Guid(g));
            save.Heroes[index].PowerLevel = int.Parse(Opt("map-pl", "1"));
            save.Heroes[index].Score = int.Parse(Opt("map-score", "400"));
            info.Save = save;
        }
        else if (_take != null && (_take.Story || _take.Survival))
        {
            // Story mode (as TMNTExtract's SCNSTORY): a fresh save whose hero has the take's power level and score.
            // Survival: a fresh save (its hero without crystals)
            if (_take.Story)
                info0.GameMode = GameMode.Story;
            if (Paris.Game.System.Progression.PowerLevelList.Singleton == null) // (the game's startup loads it)
                Paris.Game.System.Progression.PowerLevelList.Load();
            var save = new SaveGame(0);
            // (the stats and achievements a save keeps: their lists aren't loaded here, and they're bookkeeping only;
            // achievement updates read a few, so the save has blank ones)
            Paris.Engine.StatsManagerBase.Singleton.CanUpdateStats = false;
            var stats = new List<Paris.Engine.Stat>();
            for (int i = 0; i < 64; i++)
                stats.Add(new Paris.Engine.Stat("stat" + i, Paris.Engine.StatType.Int));
            typeof(Paris.Engine.Save.StatsAchievementsSave).GetField("_stats", All).SetValue(save, stats);
            var hero = save.Heroes[index];
            hero.PowerLevel = _take.StoryPowerLevel;
            hero.Score = _take.StoryScore;
            info.Save = save;
            Console.WriteLine($"story mode: power level {hero.PowerLevel}, score {hero.Score}");
        }
        info.StartGame();
        if (_take != null && _take.Carry) // (a continued game's, as the port's: the demo bot's lives)
        {
            info.Lives = _take.Lives;
            if (_take.Score != 0)
                Console.WriteLine($"the take carries a score of {_take.Score}: not applied");
        }
        Paris.Engine.System.PlayerManager.Singleton.Players.Add(info);
        Console.WriteLine($"player added: {_character} (character {index}), mode {info0.GameMode}, difficulty {info0.DifficultySetting}");
    }

    static bool _survivalStarted;

    // A survival take's run, at its first context's Init: the player (a fresh save's hero: no crystals), the generator as
    // the port's was before its SurvivalInfo started, the wave randomizer seeded with its seed, GameInfo.StartSurvival
    // (the first dimension picked), the take's lives. The next dimensions' contexts: nothing (the take's events set the
    // generator at their first frames).
    static void BeforeSwitchToContext(string __0)
    {
        MenuBeforeSwitch(__0);
        if (_worldMap != null && __0 == Paris.Game.Data.GameSettings.Singleton.GameContextWorldMap && _controller == null)
        {
            AddPlayer();
            ApplySettings();
            _twister = new Twister(_seed, Opt("rng-log"));
            Twister.Frame = 0;
            _randomField.SetValue(null, _twister);
            // (--map-just Stage01: that stage just completed, as GameInfo has it coming back from it: what it unlocks revealed)
            if (Opt("map-just") is string just)
            {
                GameInfo.Singleton.CurrentStageData = Paris.Game.System.StageList.Singleton.GetStageDataByName(just);
                GameInfo.Singleton.HasJustCompletedCurrentLevel = true;
            }
            Console.WriteLine($"world map: stages completed {_worldMap}");
        }
        if (_howToPlay && __0 == Paris.Game.Data.GameSettings.Singleton.GameContextHowToPlay && _controller == null)
        {
            AddPlayer(); // (the main menu's player)
            if (Opt("htp-story") != null)
                GameInfo.Singleton.GameMode = GameMode.Story;
            ApplySettings();
            _twister = new Twister(_seed, Opt("rng-log"));
            Twister.Frame = 0;
            _randomField.SetValue(null, _twister);
            Console.WriteLine($"how to play: {GameInfo.Singleton.GameMode}, seed {_seed}");
        }
        if (__0 == typeof(Paris.Game.System.SurvivalContext).AssemblyQualifiedName)
            BeforeSurvivalInit();
    }

    static void BeforeHtpTick()
    {
        _stageFrame++;
        _stageTicks++;
    }

    // --debug-htp: after each How To Play tick (the scene's objects and its HUD's), its active players' positions and
    // states, the sequence
    static readonly FieldInfo _htpSequence = AccessTools.Field(typeof(Paris.Game.HUD.HowToPlay), "_sequenceIndex");
    static void AfterHtpTick(Paris.Game.HUD.HowToPlay __instance)
    {
        if (Opt("debug-htp") == null)
            return;
        var parts = Scene2d.Active.GetGameObjectsOfType<Paris.Game.Actor.Player>().Cast<Paris.Game.Actor.Player>()
            .Where(p => p.Active).OrderBy(p => p.Name)
            .Select(p => $"{p.Name} {p.Position.X:F3} {p.Position.Y:F3} {p.Position.Z:F3}");
        Console.WriteLine($"dhtp {_stageFrame} seq {_htpSequence.GetValue(__instance)} | {string.Join(" | ", parts)}");
    }

    static void BeforeSurvivalInit()
    {
        if (_take == null || !_take.Survival || _survivalStarted)
            return;
        _survivalStarted = true;
        if (Paris.Game.System.Progression.PowerLevelList.Singleton == null) Paris.Game.System.Progression.PowerLevelList.Load();
        if (Paris.Game.System.SurvivalDimensionList.Singleton == null) Paris.Game.System.SurvivalDimensionList.Load();
        if (Paris.Game.System.SurvivalWaveList.Singleton == null) Paris.Game.System.SurvivalWaveList.Load();
        if (Paris.Game.System.Progression.SurvivalPowerLevelList.Singleton == null) Paris.Game.System.Progression.SurvivalPowerLevelList.Load();
        if (_controller == null)
            AddPlayer();
        ApplySettings();
        Twister.SiteDepth = int.Parse(Opt("site-depth", "4"));
        _twister = new Twister(_seed, Opt("rng-log"));
        Twister.Frame = -2;
        _randomField.SetValue(null, _twister);
        SetGenerator(_take.RngAtLoad);
        var gameInfo = GameInfo.Singleton;
        gameInfo.SurvivalInfo.WaveRandomizer = new Paris.MersenneTwister(_take.SurvivalSeed);
        gameInfo.StartSurvival();
        if (_take.Carry)
            foreach (var p in Paris.Engine.System.PlayerManager.Singleton.Players)
                if (p is Paris.Game.System.GamePlayerInfo gp)
                    gp.Lives = _take.Lives;
        _stageLoading = true;
        Console.WriteLine($"survival: dimension {gameInfo.SurvivalInfo.CurrentDimension?.Name}, level {gameInfo.SurvivalInfo.Level}, seed {_take.SurvivalSeed}");
    }

    static void BeforeStageInit()
    {
        if (_away)
            return;
        if (_controller == null && !(MenuMode && _menu == "MainMenu")) // (from the title: the game's own player, its mode)
            AddPlayer();
        ApplySettings();
        Twister.SiteDepth = int.Parse(Opt("site-depth", "4"));
        _twister = new Twister(_seed, Opt("rng-log"));
        Twister.Frame = -2; // (the load's draws: -1 ends the log)
        _randomField.SetValue(null, _twister);
        if (_take != null)
            SetGenerator(_take.RngAtLoad); // (as the port's load started)
        _stageLoading = true;
        Console.WriteLine($"stage loading at update {_update}: random generator " + (_take != null ? "as the take's load started" : "seeded " + _seed));
    }

    // The settings that reach gameplay, as the port has them (the player's own Settings.cfg is loaded by the game):
    // camera shake (the take's), the rest the game's defaults
    static void ApplySettings()
    {
        SettingsSaveGame.StaticShakingEnabled = _take == null || !_take.DisableShake;
        SettingsSaveGame.StaticAutoBackAttack = false;
        SettingsSaveGame.StaticSprintOnAnalogFlick = false;
        SettingsSaveGame.StaticGrabEscapeType = true;
        SettingsSaveGame.StaticForceClassicPalette = _take != null && _take.ForceClassicPalette;
    }

    static void SetGenerator(Take.Generator g)
    {
        Array.Copy(g.Mt, (uint[])_mtField.GetValue(_twister), 624);
        _mtiField.SetValue(_twister, g.Mti);
    }

    static bool SameGenerator(Take.Generator g)
    {
        var mt = (uint[])_mtField.GetValue(_twister);
        if ((int)_mtiField.GetValue(_twister) != g.Mti)
            return false;
        for (int i = 0; i < 624; i++)
            if (mt[i] != g.Mt[i])
                return false;
        return true;
    }

    static bool _stageLoading;
    static uint[] _loadedMt; // (the generator as the stage's load left it)
    static int _loadedMti;
    static readonly FieldInfo _mtField = AccessTools.Field(typeof(Paris.MersenneTwister), "_mt");
    static readonly FieldInfo _loadingThreadField = AccessTools.Field(typeof(ContextManager), "_loadingThread");

    // A context's load: its thread waited for at once (nothing else draws from the random generator meanwhile); the
    // stage's leaves the generator as its first frame should find it (the oracle's frame 0: its title card and fade-in
    // came between, which the oracle doesn't have)
    static void WaitForLoad(ContextManager __instance)
    {
        (_loadingThreadField.GetValue(__instance) as System.Threading.Thread)?.Join();
        if (!_stageLoading)
            return;
        _stageLoading = false;
        _loadedMt = (uint[])((uint[])_mtField.GetValue(_twister)).Clone();
        _loadedMti = (int)_mtiField.GetValue(_twister);
        _twister.Muted = true;
        Console.WriteLine($"stage loaded at update {_update}");
    }

    static readonly FieldInfo _wmFsm = AccessTools.Field(typeof(Paris.Engine.Scene.HUD.GameHUD), "_fsm");
    static readonly FieldInfo _wmTimer = AccessTools.Field(typeof(Paris.Game.HUD.WorldMap), "_timer");
    static readonly FieldInfo _wmCamera = AccessTools.Field(typeof(Paris.Game.HUD.WorldMap), "_camera");
    static readonly FieldInfo _wmVehicle = AccessTools.Field(typeof(Paris.Game.HUD.WorldMap), "_vehicle");

    // --debug-map: before each map tick, the state the last one left (its FSM state, timer, camera, vehicle) and the fade
    // --map-keys A@150,X@300,D@400,...: menu buttons pressed in the update whose map tick is that frame, for that update
    // alone (set as ContextManager.Tick starts: its popup, ticked before the map, sees them too, as the game's input is
    // refreshed each update); D/U/>/<: the D-pad (MenuMove, the digital direction)
    static void BeforeContextTick()
    {
        if (_controller == null || !(Opt("map-keys") is string mk))
            return;
        int frame = _stageFrame + 1, bits = 0;
        var dir = Vector2.Zero;
        foreach (var k in mk.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = k.Split('@');
            if (int.Parse(kv[1]) != frame)
                continue;
            bits |= kv[0] == "A" ? ScriptedController.MenuA : kv[0] == "B" ? ScriptedController.MenuB : kv[0] == "X" ? ScriptedController.MenuX
                  : kv[0] == "R" ? ScriptedController.MenuR : kv[0] == "L" ? ScriptedController.MenuL : 0;
            if (kv[0] == "D") dir = new Vector2(0, -1);
            if (kv[0] == "U") dir = new Vector2(0, 1);
            if (kv[0] == ">") dir = new Vector2(1, 0);
            if (kv[0] == "<") dir = new Vector2(-1, 0);
        }
        _controller.Held = bits;
        _controller.Pressed = bits;
        _controller.Digital = dir;
        _controller.DigitalPressed = dir;
    }

    static void AfterContextTick()
    {
        if (_controller == null || Opt("map-keys") == null)
            return;
        _controller.Held = 0;
        _controller.Pressed = 0;
        _controller.Digital = Vector2.Zero;
        _controller.DigitalPressed = Vector2.Zero;
    }

    static void BeforeMapTick(Paris.Game.HUD.WorldMap __instance)
    {
        if (Opt("debug-map") != null && _stageFrame < 1000)
        {
            var fsm = (Paris.System.FSM.FSM)_wmFsm.GetValue(__instance);
            var cam = (Paris.Engine.Scene.GameCamera2d)_wmCamera.GetValue(__instance);
            var veh = (Paris.Game.Menu.WorldMapVehicle)_wmVehicle.GetValue(__instance);
            var fade = (Paris.Engine.Graphics.FadeFX)_fadeFXField.GetValue(ContextManager.Singleton);
            Console.WriteLine($"dmap {_stageFrame} st {fsm.CurrentState} t {(float)_wmTimer.GetValue(__instance):F4} cam {cam.Position.X:F3} {cam.Position.Y:F3} " +
                              $"veh {veh.Position.X:F3} {veh.Position.Y:F3} fade {fade.Fadestate} {fade.CurrentFadeIntensity:F4}");
        }
        _stageFrame++;
        _stageTicks++;
        // (the --map-keys press: set as this update's ContextManager.Tick began)
        if (_controller != null)
        {
            int bits = _controller.Pressed;
            // (--debug-leave: on a frame with B pressed, WorldMap.Tick's leave check's parts)
            if (Opt("debug-leave") != null && (bits & ScriptedController.MenuB) != 0)
            {
                var fsm = (Paris.System.FSM.FSM)_wmFsm.GetValue(__instance);
                var host = Paris.Engine.System.PlayerManager.Singleton.GetLocalHost();
                bool canLeave = (bool)AccessTools.Property(typeof(Paris.Game.HUD.WorldMap), "CanLeave").GetValue(__instance);
                Console.WriteLine($"leave check f{_stageFrame}: state {fsm.CurrentState} hasChanged {fsm.HasChanged} canLeave {canLeave} " +
                                  $"dashFocus {GameContextManager.Singleton.MultiDash.HasFocus} popup {ContextManager.Singleton.Popup.Visible} " +
                                  $"host {(host == null ? "none" : host.PlayerID.ToString())} ours {ReferenceEquals(host?.Controller, _controller)} " +
                                  $"cancel {host?.Controller.IsJustTriggered(host.Controller.MenuCancel)} isHost {Paris.Engine.System.Networking.NetworkManagerBase.Singleton.IsHost} " +
                                  $"players {Paris.Engine.System.PlayerManager.Singleton.Players.Count}");
            }
        }
    }

    static void BeforeStageTick()
    {
        if (MenuMode)
            return;
        if (_away)
        {
            _awayTicks++;
            _controller.Held = _awayTicks % 30 < 4 ? ScriptedController.ButtonAttack : 0;
            _controller.Pressed = _awayTicks % 30 == 0 ? ScriptedController.ButtonAttack : 0;
            _controller.Analog = _controller.AnalogPressed = Vector2.Zero;
            _controller.Digital = new Vector2(1, 0);
            _controller.DigitalPressed = Vector2.Zero;
            return;
        }
        _stageFrame++;
        _stageTicks++;
        if (_stageFrame == 0)
        {
            int mti = (int)_mtiField.GetValue(_twister);
            _frame0Wall = _wall.Elapsed.TotalSeconds;
            Console.WriteLine($"first stage frame at update {_update} ({((mti - _loadedMti) % 624 + 624) % 624} draws (mod 624) since the load's end)");
            if (_take != null)
            {
                // (the port's generator after its title card: the same as the game's here if the loads drew the same)
                Console.WriteLine(SameGenerator(_take.RngAtStart) ? "the stage's load drew what the port's did"
                    : $"the stage's load drew otherwise than the port's (the game's generator at {mti}, the port's at {_take.RngAtStart.Mti}): set to the port's");
                SetGenerator(_take.RngAtStart);
            }
            else if (Opt("rng-start", "load") == "load")
            {
                Array.Copy(_loadedMt, (uint[])_mtField.GetValue(_twister), 624);
                _mtiField.SetValue(_twister, _loadedMti);
            }
            _twister.Muted = false;
            Twister.Frame = 0;
        }
        var c = _controller;
        if (_take != null && _stageFrame < _take.Frames.Count)
        {
            // What came before the frame in the take (its pauses): the sounds' clock ticked on, the camera shake option,
            // the generator as the pause menu's sounds left it
            foreach (var e in _take.Events)
                if (e.Frame == _stageFrame)
                {
                    _audioOffset += e.IdleTicks;
                    GameTimeAudio.Frame = _update + _audioOffset;
                    if (e.Shake >= 0)
                        SettingsSaveGame.StaticShakingEnabled = e.Shake == 0;
                    if (e.Rng >= 0)
                        SetGenerator(_take.Rngs[e.Rng]);
                }
            // (the demo bot's health cuts at this frame, before the stage ticks: Character.HurtDirect, as the port made them)
            foreach (var hurt in _take.Hurts)
                if (hurt.Frame == _stageFrame)
                {
                    // (the bot stuck: its player moved to "WARP x y z" (the floats' bits in hex), by the Position setter as the
                    // port's charSetPosition did it)
                    if (hurt.Amount == -2 && hurt.Name.StartsWith("WARP "))
                    {
                        var hex = hurt.Name.Substring(5).Split(' ');
                        var to = new Vector3(BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToUInt32(hex[0], 16)), 0),
                                             BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToUInt32(hex[1], 16)), 0),
                                             BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToUInt32(hex[2], 16)), 0));
                        var player = Scene2d.Active?.GetGameObjectsOfType<Paris.Game.Actor.Player>().Cast<Paris.Game.Actor.Player>().FirstOrDefault();
                        if (player == null)
                            Console.WriteLine($"f{_stageFrame}: warp to {to}: no player");
                        else
                        {
                            Console.WriteLine($"f{_stageFrame}: warp {player.Position} -> {to}");
                            player.Position = to;
                        }
                        continue;
                    }
                    // (survival's pools: the game names their objects without the port's "SceneInstance:")
                    string alt = hurt.Name.Replace("POOLED_SceneInstance:", "POOLED_");
                    // (same-named ones: the one on screen with the port's health before first, as the bot picks them)
                    var named = (Scene2d.Active?.GameObject2dList.Select(g => g.GameObject).OfType<Paris.Game.Actor.Character>()
                        .Where(ch => ch.Active && (ch.Name == hurt.Name || ch.Name == alt)) ?? Enumerable.Empty<Paris.Game.Actor.Character>()).ToList();
                    var target = named.FirstOrDefault(ch => ch.HP == hurt.HpBefore && ch.IsVisibleOnScreen)
                                 ?? named.FirstOrDefault(ch => ch.HP == hurt.HpBefore) ?? named.FirstOrDefault();
                    if (target == null)
                        Console.WriteLine($"f{_stageFrame}: health cut on {hurt.Name}: no such active character (scene {Scene2d.Active?.GetType().Name}: " +
                                          string.Join(", ", Scene2d.Active?.GameObject2dList.Select(g => g.GameObject).OfType<Paris.Game.Actor.Enemy>()
                                              .Where(e => e.Active).Select(e => e.Name).Take(8) ?? Enumerable.Empty<string>()) + ")");
                    else
                    {
                        if (target.HP != hurt.HpBefore)
                            Console.WriteLine($"f{_stageFrame}: health cut on {hurt.Name}: health {target.HP}, the port's {hurt.HpBefore}");
                        if (hurt.Amount < 0) // (the bot still stuck by it at its last point: Enemy.Kill, its health 0 first)
                        {
                            target.HurtDirect(target.HP);
                            target.Kill();
                        }
                        else
                            target.HurtDirect(hurt.Amount);
                    }
                }
            var f = _take.Frames[_stageFrame];
            c.Analog = new Vector2(f.AnalogX, f.AnalogY);
            c.Digital = new Vector2(f.DigitalX, f.DigitalY);
            c.AnalogPressed = new Vector2(f.AnalogPressedX, f.AnalogPressedY);
            c.DigitalPressed = new Vector2(f.DigitalPressedX, f.DigitalPressedY);
            c.Held = f.InHeld;
            c.Pressed = f.InPressed;
        }
        else if (_scn != null && _stageFrame < _scn.Frames.Count)
        {
            var f = _scn.Frames[_stageFrame];
            c.Analog = new Vector2(f.AnalogX, f.AnalogY);
            c.Digital = new Vector2(f.DigitalX, f.DigitalY);
            c.AnalogPressed = new Vector2(f.AnalogPressedX, f.AnalogPressedY);
            c.DigitalPressed = new Vector2(f.DigitalPressedX, f.DigitalPressedY);
            c.Held = f.Held;
            c.Pressed = f.Pressed;
        }
        else
        {
            c.Analog = c.Digital = c.AnalogPressed = c.DigitalPressed = Vector2.Zero;
            c.Held = c.Pressed = 0;
            // (--tail-accept n: past the take's end, Accept pressed every n updates: on through the clear screen to the
            // stage's end, its fade and what follows)
            if (Opt("tail-accept") is string ta && _update % int.Parse(ta) == 0)
                c.Held = c.Pressed = ScriptedController.MenuA;
        }
    }

    // ---- The check against the port's take (after each frame: the generator's place, the player) ----

    static bool _carriedLivesSet;

    static void CheckTake(int f)
    {
        if (f >= _take.Frames.Count)
            return;
        var t = _take.Frames[f];
        var diffs = new List<string>();
        int mti = (int)_mtiField.GetValue(_twister);
        if (mti != t.Mti)
            diffs.Add($"random generator at {mti}, the port's at {t.Mti}");
        // (--debug-count <first>-<last>: the draws logged so far and the generator's place, each of those frames)
        if (Opt("debug-count") is string dco && f >= int.Parse(dco.Split('-')[0]) && f <= int.Parse(dco.Split('-').Last()))
            Console.WriteLine($"  f{f} logged draws {Twister.Count} mti {mti} label {Twister.Frame}");
        var pl = Scene2d.Active.GetGameObjectsOfType<Paris.Game.Actor.Player>().Cast<Paris.Game.Actor.Player>().FirstOrDefault();
        if (pl == null || !pl.Active)
        {
            // (not spawned yet: its cutscene brings it in)
        }
        else
        {
            var fsm = (Paris.System.FSM.FSM)AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(pl);
            if (pl.Position.X != t.X || pl.Position.Y != t.Y || pl.Position.Z != t.Z)
                diffs.Add($"player at ({pl.Position.X:R}, {pl.Position.Y:R}, {pl.Position.Z:R}), the port's at ({t.X:R}, {t.Y:R}, {t.Z:R})");
            if (fsm.CurrentState != t.State)
                diffs.Add($"player state {fsm.CurrentState}, the port's {t.State}");
            if ((int)pl.HP != t.Hp)
                diffs.Add($"player hp {pl.HP}, the port's {t.Hp}");
            // (story: the game's Score is the hero's, the save's from before the stage on, as the port's is)
            int portScore = t.Score;
            if (pl.Score != portScore)
                diffs.Add($"score {pl.Score}, the port's {portScore}");
            // (the take's carried lives: story mode works them out again as the stage starts, so they're set at its first
            // frame, as the port has them by then)
            if (_take.Carry && !_carriedLivesSet && pl.GamePInfo != null)
            {
                pl.GamePInfo.Lives = _take.Lives;
                _carriedLivesSet = true;
            }
            if (pl.GamePInfo != null && pl.GamePInfo.Lives != t.Lives)
                diffs.Add($"lives {pl.GamePInfo.Lives}, the port's {t.Lives}");
        }
        if (diffs.Count > 0)
        {
            _mismatches++;
            if (_mismatches == 1)
                _firstMismatch = f;
            if (_mismatches <= int.Parse(Opt("show", "5")))
                Console.WriteLine($"frame {f} differs from the port's: " + string.Join("; ", diffs));
        }
    }

    static int _firstMismatch = -1;

    // ---- The check against the oracle's recording (its Recorder's values, after the frame) ----

    static void Check(int f)
    {
        if (Opt("debug-camera") is string dcam) // (a-b: the current camera's position after each of those frames)
        {
            var dr = dcam.Split('-');
            if (f >= int.Parse(dr[0]) && f <= int.Parse(dr[dr.Length - 1]) && Scene2d.Active?.CurrentCamera != null)
            {
                var dcamCam = Scene2d.Active.CurrentCamera;
                Console.WriteLine($"  f{f} camera {dcamCam.Position.X:R},{dcamCam.Position.Y:R} fader {dcamCam.Fader.Fadestate} {dcamCam.Fader.CurrentFadeIntensity:R} " +
                                  $"cameras {Scene2d.Active.GameCameras.Count} ambient bg {Scene2d.Active.BackgroundAmbientColor} fg {Scene2d.Active.ForegroundAmbientColor}");
            }
        }
        if (Opt("debug-type") is string dty)
        {
            var dp = dty.Split(':');
            var dr = dp[1].Split('-');
            if (f >= int.Parse(dr[0]) && f <= int.Parse(dr[dr.Length - 1]))
                foreach (var g in Scene2d.Active.GameObject2dList)
                    if (g.GameObject.GetType().Name.Contains(dp[0]))
                    {
                        var o = g.GameObject;
                        string st = "", sp = "", gr = "", vis = "";
                        if (o is Paris.Engine.Actor2d a2)
                            st = ((Paris.System.FSM.FSM)AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(a2))?.CurrentState.ToString();
                        if (o is Paris.Game.Actor.Character ch)
                        {
                            sp = ch.BodyComponent?.Displacement.Speed.ToString();
                            gr = ch.IsOnGround.ToString();
                        }
                        if (o is Paris.Engine.GameObject2d g2)
                            vis = g2.IsVisibleOnScreen.ToString();
                        Console.WriteLine($"  f{f} {o.GetType().Name} '{o.Name}' active {o.Active} state {st} pos {o.Position} speed {sp} onScreen {vis} onGround {gr} list {Scene2d.Active.GameObject2dList.IndexOf(g)}");
                        if (o is Paris.Game.Actor.Player pl0) // (its sprint detection)
                        {
                            object P(string n) => AccessTools.Field(typeof(Paris.Game.Actor.Player), n)?.GetValue(pl0);
                            Console.WriteLine($"  sprint f{f} '{o.Name}' an {((float)P("_sprintAnalogDoubleTapTimer")).ToString("R")} {P("_sprintAnalogCheckDoubleTap")} " +
                                              $"dig {((float)P("_sprintDigitalDoubleTapTimer")).ToString("R")} {P("_sprintDigitalCheckDoubleTap")} dir {P("_sprintDir")} " +
                                              $"flick {((float)P("_sprintAnalogFlickTimer")).ToString("R")}");
                        }
                        if (o is Paris.Game.Actor.EnemySpawn es) // (its seeking: destination, the direction kept and its timer)
                        {
                            var dest = (Vector2?)AccessTools.Field(typeof(Paris.Game.Actor.EnemySpawn), "_seekDestination").GetValue(es);
                            var last = (Vector2?)AccessTools.Field(typeof(Paris.Game.Actor.EnemySpawn), "_lastMovementDir").GetValue(es);
                            var lt = AccessTools.Field(es.GetType(), "_localTimer");
                            object F(string n) => AccessTools.Field(typeof(Paris.Game.Actor.EnemySpawn), n)?.GetValue(es);
                            Console.WriteLine($"  seek f{f} '{o.Name}' dest {(dest.HasValue ? dest.Value.X.ToString("R") + "," + dest.Value.Y.ToString("R") : "none")} " +
                                              $"lastdir {(last.HasValue ? last.Value.X.ToString("R") + "," + last.Value.Y.ToString("R") : "none")} timer {(lt != null ? ((float)lt.GetValue(es)).ToString("R") : "?")} " +
                                              $"buzz {F("_isSeekingBuzzPosition")} buzzatk {F("_isSeekingBuzzPositionToAttack")} local {F("_clientGetLocalSeekPosition")} " +
                                              $"slot {es.CombatRingSlot?.Type} over {F("_seekDestinationDirOverrideX")},{F("_seekDestinationDirOverrideY")}");
                        }
                    }
        }
        if (_take != null)
        {
            CheckTake(f);
            return;
        }
        // (--debug-sound's frames: the particle effects, as the oracle's SCNFX prints them)
        if (Debugging)
            foreach (var g in Scene2d.Active.GameObject2dList)
                if (g.GameObject is ParticleFX pfx && pfx.Active)
                {
                    var insts = (IList)AccessTools.Field(typeof(ParticleFX), "_particleSystemInstances").GetValue(pfx);
                    var parts = new List<string>();
                    foreach (var inst in insts)
                    {
                        var ps = (ParticleSystem)inst.GetType().GetField("ParticleSystem").GetValue(inst);
                        var em = (IList)AccessTools.Field(typeof(ParticleSystem), "_emitters").GetValue(ps);
                        var pt = (IList)AccessTools.Field(typeof(ParticleSystem), "_particles").GetValue(ps);
                        parts.Add($"em {em.Count} pt {pt.Count}");
                    }
                    string alive = string.Join(",", insts.Cast<object>().Select(i => ((float)(i.GetType().GetProperty("TimeAlive")?.GetValue(i) ?? i.GetType().GetField("TimeAlive").GetValue(i))).ToString("R")));
                    Console.WriteLine($"  f{f} PFX {pfx.Name} active {pfx.Active} {string.Join("; ", parts)} pos {pfx.Position} time alive {alive} limit {pfx.TimeLimit:R} list {Scene2d.Active.GameObject2dList.FindIndex(x => ReferenceEquals(x.GameObject, pfx))}");
                }
        // (--debug-sound's frames: the player's attack input state after each)
        if (Debugging)
            foreach (Paris.Game.Actor.Player pl in Scene2d.Active.GetGameObjectsOfType<Paris.Game.Actor.Player>())
            {
                var pt = typeof(Paris.Game.Actor.Player);
                var buffers = (float[])AccessTools.Field(pt, "_actionBackBuffers").GetValue(pl);
                var dmg = AccessTools.Field(pt, "_currentAttackDamageInfo").GetValue(pl);
                var hud = Scene2d.Active.HUD;
                Console.WriteLine($"  f{f} player buffers [{string.Join(", ", buffers.Select(b => b.ToString("F3")))}] attack state {AccessTools.Field(typeof(Paris.Game.Actor.Character), "_currentAttackState").GetValue(pl)} " +
                                  $"hit {(dmg == null ? "-" : dmg.GetType().GetProperty("HasHit").GetValue(dmg))} frozen {pl.IsFrozen} hud {hud?.GetType().Name} paused {hud?.GetType().GetProperty("Paused")?.GetValue(hud)}");
            }
        var mt = _randomField.GetValue(null);
        int mti = (int)_mtiField.GetValue(mt);
        if (_lastMti >= 0)
            _draws += ((mti - _lastMti) % 624 + 624) % 624;
        _lastMti = mti;
        if (_scn == null || f >= _scn.Frames.Count)
            return;
        var row = _scn.Frames[f];
        var scene = Scene2d.Active;
        var diffs = new List<string>();
        if (_draws != row.Draws)
            diffs.Add($"random draws {_draws}, recorded {row.Draws}");
        var cam = scene.CurrentCamera.Position;
        if (cam.X != row.CamX || cam.Y != row.CamY)
            diffs.Add($"camera ({cam.X:R}, {cam.Y:R}), recorded ({row.CamX:R}, {row.CamY:R})");
        var chars = scene.GetGameObjectsOfType<Paris.Game.Actor.Character>();
        if (chars.Count != row.CharCount)
            diffs.Add($"{chars.Count} characters, recorded {row.CharCount}");
        for (int k = 0; k < Math.Min(chars.Count, row.CharCount) && diffs.Count < 8; k++)
        {
            var ch = (Paris.Game.Actor.Character)chars[k];
            int p = row.CharStart + k * Scn.CharFloats;
            float[] r = row.Row;
            string label = _scn.Types[(int)r[p]];
            string name = $"{ch.GetType().Name}|{ch.Name}";
            if (name != label)
            {
                diffs.Add($"character {k} is {name}, recorded {label}");
                continue;
            }
            // (the oracle's Recorder's fields, but the ids: its row's [1..25], [28], [29])
            var fsm = (Paris.System.FSM.FSM)AccessTools.Field(typeof(Paris.Engine.Actor2d), "_fsm").GetValue(ch);
            var body = ch.BodyComponent;
            var dsp = body?.Displacement;
            int spawnState = ch is Paris.Game.Actor.EnemySpawn
                ? ((Paris.System.FSM.FSM)AccessTools.Field(typeof(Paris.Game.Actor.EnemySpawn), "_fsmSpawn").GetValue(ch)).CurrentState : -1;
            var freezable = AccessTools.Field(typeof(Paris.Game.Actor.Character), "_freezable")?.GetValue(ch) as Paris.Combat.Freezable;
            var got = new float[] { ch.Active ? 1 : 0, ch.Position.X, ch.Position.Y, ch.Position.Z,
                dsp?.Speed.X ?? 0, dsp?.Speed.Y ?? 0, dsp?.Speed.Z ?? 0, dsp?.MaxSpeed.X ?? 0, dsp?.MaxSpeed.Y ?? 0, dsp?.MaxSpeed.Z ?? 0,
                dsp?.Acceleration.X ?? 0, dsp?.Acceleration.Y ?? 0, dsp?.Acceleration.Z ?? 0,
                fsm.CurrentState, spawnState, Convert.ToSingle(ch.Animator.CurrentAnimationID), Convert.ToSingle(ch.Animator.CurrentFrameID),
                ch.HorizontalFlipped ? 1 : 0, ch.HP, Convert.ToInt32(AccessTools.Field(typeof(Paris.Game.Actor.Character), "_currentAttackState").GetValue(ch)),
                ch.Paused ? 1 : 0, freezable != null && freezable.IsFrozen ? 1 : 0, body != null && body.Enabled ? 1 : 0,
                body != null ? (int)body.CollisionMask : 0, (float)AccessTools.Field(typeof(Paris.Engine.Actor2d), "_localTimer").GetValue(ch),
                ch.IsVisibleOnScreen ? 1 : 0, ch.Animator.Delay, scene.GameObject2dList.FindIndex(g => ReferenceEquals(g.GameObject, ch)) };
            var want = new float[got.Length];
            for (int i = 0; i < 25; i++)
                want[i] = r[p + 1 + i];
            want[25] = r[p + 28];
            want[26] = r[p + 29];
            want[27] = r[p + 30];
            string[] what = { "active", "x", "y", "z", "speed x", "speed y", "speed z", "max speed x", "max speed y", "max speed z",
                "accel x", "accel y", "accel z", "state", "spawn state", "anim", "anim frame", "flipped", "hp", "attack state",
                "paused", "frozen", "body", "collision mask", "local timer", "on screen", "anim delay", "scene list index" };
            for (int i = 0; i < got.Length; i++)
                if (got[i] != want[i])
                    diffs.Add($"{name} {what[i]} {got[i]:R}, recorded {want[i]:R}");
        }
        if (diffs.Count > 0)
        {
            _mismatches++;
            if (_mismatches <= 5)
                Console.WriteLine($"frame {f} differs: " + string.Join("; ", diffs.Take(8)));
        }
    }
}

// The player as character select would leave it, its input set straight in (TMNTExtract's oracle's controller)
class ScriptedController : GamePlayerController
{
    public Vector2 Analog, Digital, AnalogPressed, DigitalPressed;
    public int Held, Pressed; // (Button* bits)
    public const int ButtonJump = 1, ButtonAttack = 2, ButtonBackflip = 4, ButtonSpecial = 8, ButtonTaunt = 16;
    public const int MenuA = 32, MenuB = 64, MenuX = 128, MenuR = 256, MenuL = 512; // (--map-keys)
    public const int MenuStartBit = 1024; // (--ctx-keys S: MenuPause, MenuStart)
    public static readonly List<ScriptedController> All = new List<ScriptedController>(); // (--menu: the title's player's too)
    public ScriptedController() { All.Add(this); }

    public override Vector2 GetDirection(bool justPressed) =>
        justPressed ? AnalogPressed + DigitalPressed : Analog + Digital;

    public override Vector2 GetDirection(InputDirectionActionID inputId, bool justPressed, bool shouldGetMouseDelta = false)
    {
        bool analog = ReferenceEquals(inputId, MovementAnalog);
        return analog ? (justPressed ? AnalogPressed : Analog) : (justPressed ? DigitalPressed : Digital);
    }

    // (the player passes this controller's own action objects: compared by identity)
    int Bit(InputActionID action) =>
        ReferenceEquals(action, JumpAction) ? ButtonJump : ReferenceEquals(action, AttackAction) ? ButtonAttack :
        ReferenceEquals(action, BackflipAction) ? ButtonBackflip : ReferenceEquals(action, SpecialAttackAction) ? ButtonSpecial :
        ReferenceEquals(action, TauntAction) ? ButtonTaunt : ReferenceEquals(action, MenuAccept) ? MenuA :
        ReferenceEquals(action, MenuCancel) ? MenuB : ReferenceEquals(action, MenuActionX) ? MenuX :
        ReferenceEquals(action, MenuActionRB) ? MenuR : ReferenceEquals(action, MenuActionLB) ? MenuL :
        // (START: the game's pause in its Game action set, the menus' in the Menu set, as a pad's button is bound)
        // (the set active as the update's input was read: a set switched to later in the update sees nothing new)
        (ReferenceEquals(action, MenuPause) || ReferenceEquals(action, MenuStart)) && PolledSet == "Menu" ? ScriptedController.MenuStartBit :
        ReferenceEquals(action, GamePause) && PolledSet != "Menu" ? ScriptedController.MenuStartBit : 0;
    public string PolledSet = "";

    public override bool IsTriggered(InputActionID action) => (Held & Bit(action)) != 0;
    public override bool IsJustTriggered(InputActionID action) => (Pressed & Bit(action)) != 0;
    // (the game ticks controllers to poll their devices; this one's input is set directly)
    public override void Tick(float deltaTime) { }
}

// The game's random generator (the same Mersenne twister, seeded the same), optionally logging each draw like the
// oracle's TracingTwister: "TRNG" v1, (frame, call site, value) records, -1, the call sites' names
sealed class Twister : Paris.MersenneTwister
{
    public static int Frame;
    public bool Muted; // (draws not logged)
    public static int SiteDepth = 4; // (--site-depth: the call site's methods kept; the oracle's keeps 4)
    readonly BinaryWriter _log;
    readonly Dictionary<string, int> _sites = new Dictionary<string, int>();
    readonly List<string> _siteNames = new List<string>();

    public Twister(int seed, string logPath) : base(seed)
    {
        if (logPath == null)
            return;
        _log = new BinaryWriter(File.Create(logPath));
        _log.Write(0x474E5254u);
        _log.Write(1);
    }

    public void Close()
    {
        if (_log == null)
            return;
        _log.Write(-1);
        _log.Write(_siteNames.Count);
        foreach (var n in _siteNames)
            _log.Write(n);
        _log.Dispose();
    }

    int Site()
    {
        var frames = new StackTrace(2).GetFrames() ?? new StackFrame[0];
        string name = string.Join(" < ", frames.Select(f => f.GetMethod()).Where(m => m != null &&
            m.DeclaringType?.Namespace?.StartsWith("Paris") == true && m.DeclaringType != typeof(Paris.ParisMath) &&
            !m.DeclaringType.Name.Contains("RandomSource") && !m.DeclaringType.Name.StartsWith("Range"))
            .Take(SiteDepth).Select(m => $"{m.DeclaringType.Name}.{m.Name}"));
        if (!_sites.TryGetValue(name, out int id))
        {
            id = _siteNames.Count;
            _sites[name] = id;
            _siteNames.Add(name);
        }
        return id;
    }

    public static long Count;

    void Record(double d)
    {
        Count++;
        if (_log == null || Muted)
            return;
        _log.Write(Frame);
        _log.Write(Site());
        _log.Write((uint)(d * 4294967296.0));
    }

    public override double NextDouble()
    {
        double d = DoSample();
        Record(d);
        return d;
    }

    protected override int DoSampleInteger(int minInclusive, int maxExclusive)
    {
        double d = DoSample();
        Record(d);
        return (int)(d * (double)(maxExclusive - minInclusive)) + minInclusive;
    }
}
