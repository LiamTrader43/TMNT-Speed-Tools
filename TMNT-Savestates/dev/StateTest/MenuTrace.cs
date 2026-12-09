using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Paris.Engine.Context;
using Paris.Engine.Scene;

// --menu <entry>: the game from one of its menus or contexts on (the front end, a game over, the credits...), each
// update a frame: what ContextManager does with it (its fade, its loading state, whether the context ticked), the
// context's own state, the music and sounds asked for. Keys by the context's ticks, so the PC's and the port's line up
// on what the screens do and not on their loads.
//
//   --menu MainMenu | CharacterSelect | Stage (--stage) | GameOverMenu | CreditsMenu | SurvivalResultsMenu | ...
//          | Cutscene:<path>;<path>><next context>
//   --mode arcade|story|survival (the player's game mode, for entries past the title)
//   --ctx-keys A@MainMenu:120,ANY@MainMenu:30,D@CharacterSelect:200,S@Stage:600,...
//          (the context's n-th tick, from 0; A/B/X/R/L/S(start, MenuPause)/D/U/>/< (MenuMove); ANY: A, and the
//          title's "someone pressed something")
//   --ctx-kill Stage:600 (the player down with no lives left, before that tick: HurtDirect + Kill, lives 1)
//   --debug-ctx: the per-update lines (dctx) and the audio events (devt)
//   --shot-updates 100,120-200:5 (pictures of those updates: u000123.png in --shots)
static partial class Runner
{
    static string _menu;
    static object _ctxObj;
    static string _ctxName = "-";
    static int _ctxTick;  // (the current context's ticks so far)
    static bool _ctxTicked;
    static bool _anyPressed, _menuEntered, _endStageCalled, _finalBossSet, _survStateSet, _crystalsAdded;
    static bool _localTypeSet;
    static Harmony _harmony;
    static readonly HashSet<MethodBase> _tickPatched = new HashSet<MethodBase>();
    static readonly HashSet<int> _shotUpdates = new HashSet<int>();

    sealed class CtxKey
    {
        public string Key, Ctx;
        public int Tick, Until = -1; // (Until: held from Tick to Until, pressed at Tick)
        public bool Fired, Applied;
    }

    static readonly List<CtxKey> _ctxKeys = new List<CtxKey>();
    static readonly List<CtxKey> _ctxKills = new List<CtxKey>();

    static bool MenuMode => _menu != null;

    static string MenuEntry()
    {
        var gs = Paris.Game.Data.GameSettings.Singleton;
        if (_menu == "MainMenu")
            return gs.GameContextMainMenu;
        if (_menu == "CharacterSelect")
            return gs.GameContextCharacterSelect;
        if (_menu == "Stage")
            return "Stage:" + _stageName;
        if (_menu.StartsWith("Cutscene:"))
        {
            var spec = _menu.Substring("Cutscene:".Length).Split('>');
            Paris.Engine.Cutscenes.CutsceneContext.CutscenesToLoad = spec[0].Split(';');
            Paris.Engine.Cutscenes.CutsceneContext.NextContext = spec.Length > 1 ? ContextType(spec[1]) : "";
            return typeof(Paris.Engine.Cutscenes.CutsceneContext).AssemblyQualifiedName;
        }
        return ContextType(_menu);
    }

    static string ContextType(string name)
    {
        var t = typeof(Paris.Game.Menu.MainMenu).Assembly.GetTypes().FirstOrDefault(x => x.Name == name)
                ?? typeof(ContextManager).Assembly.GetTypes().FirstOrDefault(x => x.Name == name);
        if (t == null)
            throw new ArgumentException("no context type " + name);
        return t.AssemblyQualifiedName;
    }

    static void ParseCtxList(string spec, List<CtxKey> into)
    {
        foreach (var k in (spec ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = k.Split('@');
            var ct = kv[1].Split(':');
            var range = ct[1].Split('-');
            into.Add(new CtxKey { Key = kv[0], Ctx = ct[0], Tick = int.Parse(range[0]), Until = range.Length > 1 ? int.Parse(range[1]) : -1 });
        }
    }

    static void PatchMenu(Harmony h)
    {
        _harmony = h;
        ParseCtxList(Opt("ctx-keys"), _ctxKeys);
        foreach (var k in (Opt("ctx-kill") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var ct = k.Split(':');
            _ctxKills.Add(new CtxKey { Key = "KILL", Ctx = ct[0], Tick = int.Parse(ct[1]) });
        }
        foreach (var part in (Opt("shot-updates") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var step = part.Split(':');
            var range = step[0].Split('-');
            int a = int.Parse(range[0]), b = int.Parse(range[range.Length - 1]), s = step.Length > 1 ? int.Parse(step[1]) : 1;
            for (int u = a; u <= b; u += s)
                _shotUpdates.Add(u);
        }
        h.Patch(AccessTools.Method(typeof(ContextManager), "Tick"), prefix: new HarmonyMethod(typeof(Runner), nameof(MenuBeforeContextManagerTick)),
            postfix: new HarmonyMethod(typeof(Runner), nameof(MenuAfterContextManagerTick)));
        var audio = typeof(Paris.Engine.Audio.AudioManager);
        h.Patch(audio.GetMethod("PlayMusic", new[] { typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(float) }),
            prefix: new HarmonyMethod(typeof(Runner), nameof(EvtPlayMusic)));
        h.Patch(audio.GetMethod("StopMusic", new[] { typeof(float) }), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtStopMusic)));
        h.Patch(audio.GetMethod("PlaySound", new[] { typeof(int), typeof(int) }), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtPlaySound)));
        h.Patch(audio.GetMethod("StopSound", new[] { typeof(int), typeof(bool) }), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtStopSound)));
        // (the title's "press any button": raw input, here the scripted ANY)
        h.Patch(AccessTools.Method(typeof(Paris.System.Input.InputManager), "SomeonePressedSomething"),
            postfix: new HarmonyMethod(typeof(Runner), nameof(MenuSomeonePressed)));
        // (the title's player: a fresh save, How To Play seen with --seen-htp)
        h.Patch(AccessTools.Method(typeof(Paris.Engine.System.PlayerManager), "AddPlayer", new[] { typeof(Paris.System.Input.ParisInputType), typeof(ulong), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(Runner), nameof(MenuAfterAddPlayer)));
        h.Patch(AccessTools.Method(typeof(ContextManager), "RequestFadeOut"), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtFadeOut)));
        h.Patch(AccessTools.Method(typeof(ContextManager), "PauseCurrentContext"), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtPause)));
        // (the DLC owned, as the port has it: no Steam here)
        h.Patch(AccessTools.Method(typeof(Paris.Engine.System.DLC.DLCManager), "IsUnlocked"), prefix: new HarmonyMethod(typeof(Runner), nameof(DlcUnlocked)));
        // (an action reset, as the popup does to the button it used: the press gone for the rest of the update)
        h.Patch(AccessTools.Method(typeof(Paris.System.Input.InputAction), "Reset", Type.EmptyTypes), postfix: new HarmonyMethod(typeof(Runner), nameof(ActionReset)));
        h.Patch(AccessTools.Method(typeof(ContextManager), "RequestFadeIn"), prefix: new HarmonyMethod(typeof(Runner), nameof(EvtFadeIn)));
        h.Patch(typeof(ContextManager).GetMethod("SwitchToContext", new[] { typeof(string), typeof(float), typeof(Color), typeof(bool), typeof(bool), typeof(Paris.Engine.Controller.BaseController), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Runner), nameof(EvtSwitch)));
    }

    static bool Dbg => Opt("debug-ctx") != null;

    static int _shotAnchor = -1;

    static void Evt(string what)
    {
        if (_shotAnchor < 0 && Opt("shot-anchor") is string anchor && what.Contains(anchor))
            _shotAnchor = _update;
        if (Dbg)
            Console.WriteLine($"devt u{_update} {_ctxName} t{_ctxTick} {what}");
    }

    static void EvtPlayMusic(string songName, string introName, bool loop, bool allowResume) => Evt($"music {songName} intro '{introName}' loop {loop} resume {allowResume}");
    static void EvtPause() => Evt("PauseCurrentContext");

    static bool DlcUnlocked(ref bool __result)
    {
        __result = true;
        return false;
    }

    static void ActionReset(Paris.System.Input.InputAction __instance)
    {
        foreach (var c in ScriptedController.All)
        {
            int bit = ReferenceEquals(c.MenuAccept?.Action, __instance) ? ScriptedController.MenuA
                    : ReferenceEquals(c.MenuCancel?.Action, __instance) ? ScriptedController.MenuB
                    : ReferenceEquals(c.MenuActionX?.Action, __instance) ? ScriptedController.MenuX
                    : ReferenceEquals(c.MenuActionRB?.Action, __instance) ? ScriptedController.MenuR
                    : ReferenceEquals(c.MenuActionLB?.Action, __instance) ? ScriptedController.MenuL
                    : ReferenceEquals(c.MenuPause?.Action, __instance) || ReferenceEquals(c.MenuStart?.Action, __instance) ? ScriptedController.MenuStartBit : 0;
            if (bit != 0 && (c.Pressed & bit) != 0)
            {
                c.Pressed &= ~bit;
                c.Held &= ~bit;
                Evt("action reset: " + bit);
            }
        }
    }
    static void EvtStopMusic(float duration) => Evt($"stopmusic {duration:F3}");
    static void EvtFadeOut(float fadeDuration) => Evt($"requestfadeout {fadeDuration:F3}");
    static void EvtFadeIn(float fadeDuration) => Evt($"requestfadein {fadeDuration:F3}");
    static void EvtSwitch(string newContext, float fadeDuration) => Evt($"switch {newContext?.Split(',')[0]} {fadeDuration:F3}");

    static readonly FieldInfo _soundsField = AccessTools.Field(typeof(Paris.Engine.Audio.AudioManager), "_sounds");

    static string SfxName(int i)
    {
        var list = _soundsField.GetValue(Paris.Engine.Audio.AudioManager.Singleton) as System.Collections.IList;
        if (list == null || i < 0 || i >= list.Count || list[i] == null)
            return "#" + i;
        return ((Paris.Engine.Audio.SFX)list[i]).SoundID;
    }

    static void EvtPlaySound(int soundID) => Evt("sound " + SfxName(soundID));
    static void EvtStopSound(int soundID) => Evt("stopsound " + SfxName(soundID));

    static void MenuSomeonePressed(ref Paris.System.Input.ParisInputType __result, ref ulong handle)
    {
        if (_anyPressed)
        {
            __result = Paris.System.Input.ParisInputType.Controller1;
            handle = 0;
        }
    }

    // The menu player's save: a fresh one, with the options' progress
    //   --seen-htp, --crystals n (Leo's crystals in each dimension), --highest n (highest survival level),
    //   --save-stages Stage01,Stage02 (completed once, the last one the last played), --save-side <guid>,... (side missions
    //   completed), --save-pl n / --save-score n (Leo's power level and score), --save-difficulty n (the story's)
    static Paris.Game.SaveGame MenuSave()
    {
        if (Paris.Game.System.Progression.PowerLevelList.Singleton == null)
            Paris.Game.System.Progression.PowerLevelList.Load();
        var save = new Paris.Game.SaveGame(0);
        var stats = new List<Paris.Engine.Stat>();
        for (int i = 0; i < 64; i++)
            stats.Add(new Paris.Engine.Stat("stat" + i, Paris.Engine.StatType.Int));
        typeof(Paris.Engine.Save.StatsAchievementsSave).GetField("_stats", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(save, stats);
        save.HasSeenHowToPlayArcade = save.HasSeenHowToPlayStory = Opt("seen-htp") != null;
        if (int.TryParse(Opt("crystals", ""), out int crystals))
            for (int d = 0; d < 6; d++)
                save.Heroes[0].SurvivalCrystals[d] = (byte)crystals;
        if (int.TryParse(Opt("highest", ""), out int highest))
            save.HighestSurvivalLevel = highest;
        foreach (var st in (Opt("save-stages") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            save.LevelsInfo.Add(new Paris.Game.SaveGameLevelInfo { StageName = st, CompletionCount = 1, BestTime = 300f });
            save.LastStagePlayed = st;
        }
        foreach (var g in (Opt("save-side") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            save.CompletedSideMissions.Add(new Guid(g));
        int leo = Paris.Game.System.CharacterManager.Singleton.Characters.FindIndex(c => string.Equals(c.ActorTemplate, @"Player\Leonardo", StringComparison.OrdinalIgnoreCase));
        if (int.TryParse(Opt("save-pl", ""), out int pl))
            save.Heroes[leo].PowerLevel = pl;
        if (int.TryParse(Opt("save-score", ""), out int score))
            save.Heroes[leo].Score = score;
        if (int.TryParse(Opt("save-difficulty", ""), out int sd))
            save.StoryDifficulty = (Paris.Engine.Game.Data.Difficulty)sd;
        if (Opt("seen-survival-intro") != null) // (GameInfo.HasSeenSurvivalIntro: the session's)
            Paris.Game.GameInfo.Singleton.HasSeenSurvivalIntro = true;
        return save;
    }

    static void MenuAfterAddPlayer(Paris.Engine.System.PlayerInfo __result)
    {
        if (!(__result is Paris.Game.System.GamePlayerInfo gp) || ReferenceEquals(gp.Controller, _controller))
            return;
        var save = MenuSave();
        gp.Save = save;
        Evt($"player added: fresh save, how to play seen {save.HasSeenHowToPlayArcade}, stages {save.LevelsInfo.Count}, side {save.CompletedSideMissions.Count}");
    }

    // (a context's spec: its name, or name#n, its n-th time (from 1) in this run)
    static readonly Dictionary<string, int> _ctxCount = new Dictionary<string, int>();
    static int _ctxInstance;

    static bool CtxIs(string spec) => spec == _ctxName || spec == _ctxName + "#" + _ctxInstance;

    static void CtxTickPrefix(object __instance)
    {
        if (ReferenceEquals(__instance, ContextManager.Singleton.CurrentContext))
            _ctxTicked = true;
    }

    static void SetKeys(int bits, Vector2 dir)
    {
        foreach (var c in ScriptedController.All)
        {
            c.PolledSet = c.ActiveSet;
            c.Held = bits;
            c.Pressed = bits;
            c.Digital = dir;
            c.DigitalPressed = dir;
        }
    }

    static void MenuBeforeContextManagerTick()
    {
        if (!_localTypeSet)
        {
            _localTypeSet = true;
            Paris.Engine.System.PlayerManager.LocalControllerType = typeof(ScriptedController);
        }
        _stageFrame = _update;
        _stageTicks = 1;
        var cm = ContextManager.Singleton;
        var ctx = cm.CurrentContext;
        if (!ReferenceEquals(ctx, _ctxObj))
        {
            _ctxObj = ctx;
            _ctxTick = 0;
            _ctxName = ctx?.GetType().Name ?? "-";
            _ctxCount.TryGetValue(_ctxName, out int seen);
            _ctxCount[_ctxName] = _ctxInstance = seen + 1;
            if (ctx != null)
            {
                // (the most derived Tick that's declared: a type without its own patches its base's)
                for (var ty = ctx.GetType(); ty != null; ty = ty.BaseType)
                {
                    var m = ty.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, new[] { typeof(float) }, null);
                    if (m == null)
                        continue;
                    if (_tickPatched.Add(m))
                        _harmony.Patch(m, prefix: new HarmonyMethod(typeof(Runner), nameof(CtxTickPrefix)));
                    break;
                }
            }
        }
        _ctxTicked = false;
        int bits = 0;
        var dir = Vector2.Zero;
        _anyPressed = false;
        int held = 0;
        foreach (var k in _ctxKeys) // (held ranges: A, or S (START: MenuPause, a hold to skip's))
            if (k.Until >= 0 && CtxIs(k.Ctx) && _ctxTick >= k.Tick && _ctxTick <= k.Until)
                held |= k.Key == "A" ? ScriptedController.MenuA : k.Key == "S" ? ScriptedController.MenuStartBit : 0;
        foreach (var k in _ctxKeys)
        {
            k.Applied = false;
            if (k.Fired || !CtxIs(k.Ctx) || k.Tick != _ctxTick)
                continue;
            k.Applied = true;
            switch (k.Key)
            {
                case "A": bits |= ScriptedController.MenuA; break;
                case "ANY": bits |= ScriptedController.MenuA; _anyPressed = true; break;
                case "B": bits |= ScriptedController.MenuB; break;
                case "X": bits |= ScriptedController.MenuX; break;
                case "R": bits |= ScriptedController.MenuR; break;
                case "L": bits |= ScriptedController.MenuL; break;
                case "S":
                    bits |= ScriptedController.MenuStartBit;
                    Evt($"S: hud {Scene2d.Active?.HUD?.GetType().Name} canPause {Scene2d.Active?.HUD?.CanMenuPause} players {Paris.Engine.System.PlayerManager.Singleton.Players.Count} scripted {ScriptedController.All.Count} " +
                        $"ours {Paris.Engine.System.PlayerManager.Singleton.Players.Select(pl => pl.Controller?.GetType().Name).FirstOrDefault()}");
                    break;
                case "D": dir = new Vector2(0, -1); break;
                case "U": dir = new Vector2(0, 1); break;
                case ">": dir = new Vector2(1, 0); break;
                case "<": dir = new Vector2(-1, 0); break;
            }
        }
        SetKeys(bits, dir);
        if (held != 0)
            foreach (var c in ScriptedController.All)
                c.Held |= held;
        // (--surv-state ctx:tick:state: the SurvivalManager's FSM changed to that state before that tick (25 ReturnHome))
        if (Opt("surv-state") is string ss && ss.Split(':') is var sss && CtxIs(sss[0]) && int.Parse(sss[1]) == _ctxTick && !_survStateSet)
        {
            _survStateSet = true;
            var mgr = (ContextManager.Singleton.CurrentContext as Paris.Game.System.SurvivalContext)?.Manager;
            if (mgr != null)
            {
                Traverse.Create(mgr).Field("_fsm").GetValue<Paris.System.FSM.FSM>().ChangeState((byte)int.Parse(sss[2]));
                Evt($"survival manager state {sss[2]} (forced)");
            }
            else
                Evt("survival manager not found");
        }
        // (--surv-add-crystals ctx:tick:dim:n: the local hero's crystals in that dimension raised by n before that tick, as
        // the run's crystal meter does: the results count them up from the run's starting ones)
        if (Opt("surv-add-crystals") is string ac && ac.Split(':') is var acs && CtxIs(acs[0]) && int.Parse(acs[1]) == _ctxTick && !_crystalsAdded)
        {
            _crystalsAdded = true;
            if (Paris.Engine.System.PlayerManager.Singleton.LocalHostPlayer is Paris.Game.System.GamePlayerInfo hp)
            {
                // (as the manager awards one: SurvivalInfo.SetupCrystalTracker first, then AddSurvivalCrystals)
                Paris.Game.GameInfo.Singleton.SurvivalInfo.SetupCrystalTracker(hp);
                hp.AddSurvivalCrystals((byte)int.Parse(acs[3]), int.Parse(acs[2]));
                Evt($"crystals added: {acs[3]} in dimension {acs[2]}");
            }
        }
        // (--surv-final-boss ctx:tick: SurvivalInfo.HasDefeatedFinalBoss set before that tick, as beating Paradox does)
        if (Opt("surv-final-boss") is string fb && fb.Split(':') is var fbs && CtxIs(fbs[0]) && int.Parse(fbs[1]) == _ctxTick && !_finalBossSet)
        {
            _finalBossSet = true;
            Paris.Game.GameInfo.Singleton.SurvivalInfo.HasDefeatedFinalBoss = true;
            Evt("final boss defeated (forced)");
        }
        foreach (var k in _ctxKills)
            if (!k.Fired && CtxIs(k.Ctx) && k.Tick == _ctxTick)
            {
                k.Fired = true;
                var player = Scene2d.Active?.GetGameObjectsOfType<Paris.Game.Actor.Player>().Cast<Paris.Game.Actor.Player>().FirstOrDefault();
                if (player != null)
                {
                    player.LifeCount = 1;
                    player.HurtDirect(player.HP);
                    player.Kill();
                    Evt($"kill: player HP {player.HP}, lives {player.LifeCount}");
                }
            }
    }

    static readonly FieldInfo _menuFsm = AccessTools.Field(typeof(Paris.Engine.Menu.MenuBase), "_fsm");
    static readonly FieldInfo _hudFsm = AccessTools.Field(typeof(Paris.Engine.Scene.HUD.GameHUD), "_fsm");

    static void MenuAfterContextManagerTick()
    {
        // (--ctx-endstage Stage:N: GameInfo.OnEndStage after that tick, as MainHUD calls it once the stage's done)
        if (_ctxTicked && Opt("ctx-endstage") is string es && es.Split(':') is var ess && CtxIs(ess[0]) && int.Parse(ess[1]) == _ctxTick && !_endStageCalled)
        {
            _endStageCalled = true;
            Evt("OnEndStage");
            Paris.Game.GameInfo.Singleton.OnEndStage();
        }
        foreach (var k in _ctxKeys)
            if (k.Applied && _ctxTicked)
                k.Fired = true;
        SetKeys(0, Vector2.Zero);
        _anyPressed = false;
        if (Dbg)
        {
            var cm = ContextManager.Singleton;
            var fade = (Paris.Engine.Graphics.FadeFX)_fadeFXField.GetValue(cm);
            string state = "";
            if (cm.CurrentContext is Paris.Engine.Menu.MenuBase mb)
                state = " fsm " + ((Paris.System.FSM.FSM)_menuFsm.GetValue(mb)).CurrentState;
            else if (Scene2d.Active?.HUD is Paris.Engine.Scene.HUD.GameHUD hud)
                state = " hud " + ((Paris.System.FSM.FSM)_hudFsm.GetValue(hud)).CurrentState;
            // (--debug-collapse: the survival game over's collapse animators, MainHUD's hole and overlay)
            if (Opt("debug-collapse") != null && Scene2d.Active?.HUD is Paris.Game.HUD.MainHUD mh)
            {
                var hole = Traverse.Create(mh).Field("_survivalPortalCollapseHole").GetValue<Paris.Engine.Menu.Control.AnimatedObjectControl>();
                var over = Traverse.Create(mh).Field("_survivalPortalCollapseOverlay").GetValue<Paris.Engine.Menu.Control.AnimatedObjectControl>();
                if (hole != null && over != null)
                    state += $" collapse hole {hole.Animator.CurrentFrameID} d {hole.Animator.Delay:F4} vis {hole.Animator.Visible} p {hole.Animator.Paused} " +
                             $"over {over.Animator.CurrentFrameID} d {over.Animator.Delay:F4} scale {hole.Scale} {hole.Animator.Scale} pos {hole.Position.X} {hole.Position.Y} off {hole.RenderOffset.X:F2} {hole.RenderOffset.Y:F2}";
            }
            string pos = "";
            if (Opt("debug-pos") != null && Scene2d.Active != null)
            {
                var pl = Scene2d.Active.GetGameObjectsOfType<Paris.Game.Actor.Player>()?.Cast<Paris.Game.Actor.Player>().FirstOrDefault();
                var cam = Scene2d.Active.CurrentCamera;
                if (pl != null && cam != null)
                    pos = $" pl {pl.Position.X:F3} {pl.Position.Y:F3} {pl.Position.Z:F3} cam {cam.Position.X:F3} {cam.Position.Y:F3} " +
                          $"af {pl.Animator.CurrentAnimationName}:{Traverse.Create(pl.Animator).Field("_currentFrame").GetValue<int>()} t {Paris.Game.GameInfo.Singleton.TimeInStage:F4}";
            }
            Console.WriteLine($"dctx u{_update} {_ctxName} {(_ctxTicked ? "t" + _ctxTick : "-")} fade {fade.Fadestate} {fade.CurrentFadeIntensity:F4} " +
                              $"ls {_loadingStateField.GetValue(cm)}{state} music '{Paris.Engine.Audio.AudioManager.Singleton.CurrentMusicName}'{pos}");
        }
        if (_ctxTicked)
            _ctxTick++;
    }

    // (the entry past the title: the player as the title would add it, in --mode's game mode)
    static void MenuBeforeSwitch(string name)
    {
        if (!MenuMode || _menu == "MainMenu" || _menuEntered)
            return;
        _menuEntered = true;
        if (_controller == null)
            AddPlayer();
        ApplySettings();
        var mode = Opt("mode", "arcade");
        var info = Paris.Game.GameInfo.Singleton;
        info.GameMode = mode == "story" ? Paris.Game.GameMode.Story : mode == "survival" ? Paris.Game.GameMode.Survival : Paris.Game.GameMode.Arcade;
        info.ResetArcade();
        if (int.TryParse(Opt("continues", ""), out int cont))
            info.ArcadeContinuesLeft = cont;
        if (_menu == "Stage" && info.CurrentStageData == null)
            info.CurrentStageData = Paris.Game.System.StageList.Singleton.GetStageDataByName(_stageName);
        Console.WriteLine($"menu entry {_menu}: mode {info.GameMode}, continues {info.ArcadeContinuesLeft}");
    }
}
