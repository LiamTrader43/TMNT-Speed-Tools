using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;

// Sounds play out in game time (as TMNTExtract's oracle does it): a SoundEffectInstance is Playing for its sound's
// duration (at its pitch) from the frame Play started it, as the game hears it at a steady 60 frames a second. Left to
// the audio thread, whether a sound is still playing when it's played again (SFX.Play then draws its pitch from the
// game's random generator, or doesn't) depends on the wall clock; the port decides it in game time.
static class GameTimeAudio
{
    public static int Frame; // (the game's frame: every update)

    internal sealed class Info
    {
        public int Start;
        public bool Playing;
    }

    internal static readonly System.Collections.Generic.Dictionary<SoundEffectInstance, Info> _infos = new System.Collections.Generic.Dictionary<SoundEffectInstance, Info>();
    static readonly FieldInfo _parent = AccessTools.Field(typeof(SoundEffectInstance), "parentEffect");
    static readonly FieldInfo _state = AccessTools.Field(typeof(SoundEffectInstance), "INTERNAL_state");
    static readonly FieldInfo _dynamic = AccessTools.Field(typeof(SoundEffectInstance), "isDynamic");

    public static void Install(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(SoundEffectInstance), "Play"),
            postfix: new HarmonyMethod(typeof(GameTimeAudio), nameof(PlayPostfix)));
        h.Patch(AccessTools.PropertyGetter(typeof(SoundEffectInstance), "State"),
            prefix: new HarmonyMethod(typeof(GameTimeAudio), nameof(StatePrefix)));
        foreach (var m in typeof(SoundEffectInstance).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            if (m.Name == "Stop" && m.DeclaringType == typeof(SoundEffectInstance))
                h.Patch(m, postfix: new HarmonyMethod(typeof(GameTimeAudio), nameof(StopPostfix)));
    }

    // (--debug-sound: an instance as game time sees it)
    public static string Describe(SoundEffectInstance inst)
    {
        var se = (SoundEffect)_parent.GetValue(inst);
        string s = $"pitch {inst.Pitch:R} dur {se?.Duration.Ticks} ticks";
        if (_infos.TryGetValue(inst, out var i))
            s += $" start {i.Start} now {Frame} playing {i.Playing} elapsed*rate {(Frame - i.Start) / 60.0 * Math.Pow(2.0, inst.Pitch):R}";
        return s;
    }

    static void PlayPostfix(SoundEffectInstance __instance)
    {
        if ((bool)_dynamic.GetValue(__instance) || (SoundState)_state.GetValue(__instance) != SoundState.Playing)
            return;
        if (!_infos.TryGetValue(__instance, out var i))
            _infos[__instance] = i = new Info();
        i.Start = Frame;
        i.Playing = true;
    }

    static void StopPostfix(SoundEffectInstance __instance)
    {
        if (_infos.TryGetValue(__instance, out var i))
            i.Playing = false;
    }

    static bool StatePrefix(SoundEffectInstance __instance, ref SoundState __result)
    {
        if ((bool)_dynamic.GetValue(__instance) || !_infos.TryGetValue(__instance, out var i) || !i.Playing ||
            (SoundState)_state.GetValue(__instance) != SoundState.Playing)
            return true; // (paused, stopped, streamed: FNA's own)
        if (!__instance.IsLooped)
        {
            var se = (SoundEffect)_parent.GetValue(__instance);
            double rate = Math.Pow(2.0, __instance.Pitch); // (pitch in octaves: it plays that much faster)
            if ((Frame - i.Start) / 60.0 * rate >= se.Duration.TotalSeconds)
            {
                i.Playing = false;
                __instance.Stop(true);
                __result = SoundState.Stopped;
                return false;
            }
        }
        __result = SoundState.Playing;
        return false;
    }
}
