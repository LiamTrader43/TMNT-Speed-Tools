using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using Paris.Engine.Audio;

namespace TmntSavestates
{
    /// <summary>What was playing, and where it had got to: the sound effects' voices and the music live in the sound
    /// device, so they're started again from there.</summary>
    sealed partial class Sound
    {
        // ---- Sound effects ----

        static readonly FieldInfo _instances = AccessTools.Field(typeof(SFX), "_soundEffectInstance");
        static readonly AccessTools.FieldRef<SoundEffectInstance, IntPtr> _voice = AccessTools.FieldRefAccess<SoundEffectInstance, IntPtr>("handle");
        static readonly AccessTools.FieldRef<SoundEffectInstance, SoundEffect> _effect = AccessTools.FieldRefAccess<SoundEffectInstance, SoundEffect>("parentEffect");
        static readonly AccessTools.FieldRef<SoundEffect, FAudio.FAudioBuffer> _buffer = AccessTools.FieldRefAccess<SoundEffect, FAudio.FAudioBuffer>("handle");
        static readonly AccessTools.FieldRef<SoundEffect, uint> _loopStart = AccessTools.FieldRefAccess<SoundEffect, uint>("loopStart");
        static readonly AccessTools.FieldRef<SoundEffect, uint> _loopLength = AccessTools.FieldRefAccess<SoundEffect, uint>("loopLength");
        static readonly AccessTools.FieldRef<AudioManager, List<SFX>> _sounds = AccessTools.FieldRefAccess<AudioManager, List<SFX>>("_sounds");
        static readonly AccessTools.FieldRef<AudioManager, List<SFX>> _base = AccessTools.FieldRefAccess<AudioManager, List<SFX>>("_baseSounds");
        static readonly AccessTools.FieldRef<AudioManager, List<SFX>> _extra = AccessTools.FieldRefAccess<AudioManager, List<SFX>>("_extraSounds");

        struct Voice
        {
            public SoundEffectInstance Instance;
            public SoundState State;
            public float Volume, Pitch;
            public ulong Played; // (samples since it started)
        }

        const int Run = 64;
        readonly List<Voice[]> _voices = new List<Voice[]>(); // (in runs: one that's as it was in the last state is the same run)
        static readonly WeakReference<List<Voice[]>> _last = new WeakReference<List<Voice[]>>(null);

        void Keep(List<Voice> all)
        {
            _last.TryGetTarget(out var last);
            for (int at = 0; at < all.Count; at += Run)
            {
                var run = all.GetRange(at, Math.Min(Run, all.Count - at)).ToArray();
                int n = _voices.Count;
                _voices.Add(last != null && n < last.Count && Alike(run, last[n]) ? last[n] : run);
            }
            _last.SetTarget(_voices);
        }

        static bool Alike(Voice[] a, Voice[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].Instance != b[i].Instance || a[i].State != b[i].State || a[i].Volume != b[i].Volume || a[i].Pitch != b[i].Pitch || a[i].Played != b[i].Played)
                    return false;
            return true;
        }

        readonly float _sfxVolume, _voVolume;

        static IEnumerable<SoundEffectInstance> Instances()
        {
            var am = AudioManager.Singleton;
            var seen = new HashSet<object>(ByReference.Comparer);
            foreach (var list in new[] { _base(am), _extra(am), _sounds(am) })
                foreach (var s in list)
                    if (s != null && seen.Add(s) && _instances.GetValue(s) is SoundEffectInstance[] all)
                        foreach (var i in all)
                            if (i != null && !i.IsDisposed)
                                yield return i;
        }

        public Sound()
        {
            var am = AudioManager.Singleton;
            var voices = new List<Voice>(4096);
            foreach (var i in Instances())
            {
                var v = new Voice { Instance = i, State = _hushed.Contains(i) ? SoundState.Playing : i.State, Volume = i.Volume, Pitch = i.Pitch };
                if (v.State != SoundState.Stopped && _voice(i) != IntPtr.Zero)
                {
                    FAudio.FAudioSourceVoice_GetState(_voice(i), out var s, 0);
                    v.Played = s.SamplesPlayed + (_resumed.TryGetValue(i, out var r) && r.Voice == _voice(i) ? r.From : 0);
                }
                voices.Add(v);
            }
            Keep(voices);
            _sfxVolume = am.FinalSoundVolume;
            _voVolume = am.FinalVoiceOverVolume;
            _music = Song.Of(_currentSong(am), true);
            _preload = Song.Of(_preloadedSong(am), false);
        }

        // ---- Quiet while the game is held still ----

        static readonly HashSet<object> _hushed = new HashSet<object>(ByReference.Comparer);

        /// <summary>Whatever's playing waits where it is, until Unhush. (A state made meanwhile has it playing.)</summary>
        public static void Hush()
        {
            var all = new List<SoundEffectInstance>(Instances());
            if (_currentSong(AudioManager.Singleton) is Paris.Engine.Audio.Song song && Song.EffectOf(song) is SoundEffectInstance music && !music.IsDisposed)
                all.Add(music);
            foreach (var i in all)
                if (i.State == SoundState.Playing)
                {
                    i.Pause();
                    _hushed.Add(i);
                }
        }

        public static void Unhush()
        {
            foreach (SoundEffectInstance i in _hushed)
                if (!i.IsDisposed && i.State == SoundState.Paused)
                    i.Resume();
            _hushed.Clear();
        }

        /// <summary>The voices as they were (before the game's objects are: the game's own bookkeeping comes after).</summary>
        public void RestoreEffects()
        {
            _hushed.Clear();
            var known = new HashSet<object>(ByReference.Comparer);
            foreach (var v in _voices.SelectMany(r => r))
            {
                known.Add(v.Instance);
                if (v.Instance.IsDisposed)
                    continue;
                v.Instance.Stop(true);
                v.Instance.Volume = v.Volume;
                v.Instance.Pitch = v.Pitch;
                if (v.State == SoundState.Stopped)
                    continue;
                PlayFrom(v.Instance, v.Played);
                if (v.State == SoundState.Paused)
                    v.Instance.Pause();
            }
            foreach (var i in Instances())
                if (!known.Contains(i))
                    i.Stop(true);
        }

        // (a voice started part of the way in counts from there)
        sealed class Resumed
        {
            public IntPtr Voice;
            public uint From;
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SoundEffectInstance, Resumed> _resumed =
            new System.Runtime.CompilerServices.ConditionalWeakTable<SoundEffectInstance, Resumed>();

        static void PlayFrom(SoundEffectInstance i, ulong played)
        {
            var effect = _effect(i);
            ref var buffer = ref _buffer(effect);
            uint length = buffer.PlayLength, begin = 0;
            if (i.IsLooped)
            {
                // (the first time through, then the loop over and over)
                uint from = _loopStart(effect), loop = _loopLength(effect) != 0 ? _loopLength(effect) : length - from;
                begin = played < from + loop || loop == 0 ? (uint)Math.Min(played, length) : from + (uint)((played - from) % loop);
            }
            else if (played < length)
                begin = (uint)played;
            if (begin >= length)
                begin = 0;
            var was = buffer;
            buffer.PlayBegin += begin;
            buffer.PlayLength -= begin;
            try { i.Play(); }
            finally { buffer = was; }
            var r = _resumed.GetOrCreateValue(i);
            r.Voice = _voice(i);
            r.From = begin;
        }

        // ---- Music ----

        static readonly AccessTools.FieldRef<AudioManager, Paris.Engine.Audio.Song> _currentSong =
            AccessTools.FieldRefAccess<AudioManager, Paris.Engine.Audio.Song>("_currentSong");
        static readonly AccessTools.FieldRef<AudioManager, Paris.Engine.Audio.Song> _preloadedSong =
            AccessTools.FieldRefAccess<AudioManager, Paris.Engine.Audio.Song>("_preloadedSong");
        static readonly AccessTools.FieldRef<AudioManager, bool> _muted = AccessTools.FieldRefAccess<AudioManager, bool>("_muteMusic");

        readonly Song _music, _preload;

        public void RestoreMusic()
        {
            var am = AudioManager.Singleton;
            Replace(ref _currentSong(am), _music);
            Replace(ref _preloadedSong(am), _preload);
            // (the volumes as the options have them now)
            if (am.FinalSoundVolume != _sfxVolume)
                am.SoundVolume = am.SoundVolume;
            if (am.FinalVoiceOverVolume != _voVolume)
                am.VoiceOverVolume = am.VoiceOverVolume;
        }

        static void Replace(ref Paris.Engine.Audio.Song song, Song saved)
        {
            var old = song;
            song = null;
            if (old != null)
            {
                Song.Loading(old)?.Wait();
                old.Dispose();
            }
            song = saved?.Start();
        }

        /// <summary>A song at a point: its files opened anew and played from there.</summary>
        sealed partial class Song
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            static readonly Type T = typeof(Paris.Engine.Audio.Song);
            static readonly FieldInfo _load = T.GetField("loadSong", Any), _state = T.GetField("songState", Any), _loop = T.GetField("loop", Any),
                _effect = T.GetField("soundEffect", Any), _streams = T.GetField("streams", Any);
            static readonly PropertyInfo _position = _streams.FieldType.GetGenericArguments()[0].GetProperty("Position");
            static readonly FieldInfo _ogg = _streams.FieldType.GetGenericArguments()[0].GetField("oggReader", Any);
            static readonly AccessTools.FieldRef<SoundEffectInstance, IntPtr> _songVoice = AccessTools.FieldRefAccess<SoundEffectInstance, IntPtr>("handle");
            // (its fades, dimming, volume and play time)
            static readonly FieldInfo[] _copied = Array.ConvertAll(new[]
            {
                "fadeTimer", "fadeOutDuration", "fadeInDuration", "dimTimer", "dimDuration", "targetDimVolume", "startDimVolume", "previousTargetDimVolume",
                "<FadeVolumeScale>k__BackingField", "<PlayTime>k__BackingField", "<RequestedStreamIndex>k__BackingField",
                "<RequestedPositionInStream>k__BackingField", "songState",
            }, n => T.GetField(n, Any) ?? throw new MissingFieldException(T.Name, n));

            string _main, _intro;
            bool _looped, _started, _paused;
            int _stream;
            long _at;
            float _volume = 1; // (of the options' music volume)
            object[] _values;

            public static SoundEffectInstance EffectOf(Paris.Engine.Audio.Song s) => (SoundEffectInstance)_effect.GetValue(s);

            public static Task Loading(Paris.Engine.Audio.Song s) => (Task)_load.GetValue(s);

            public static Song Of(Paris.Engine.Audio.Song s, bool playing)
            {
                if (s == null || s.IsStopped)
                    return null;
                Loading(s)?.Wait();
                for (int i = 0; playing && s.IsLoading && i < 200; i++) // (it starts as soon as it's loaded, on a thread)
                    System.Threading.Thread.Sleep(1);
                var r = new Song { _main = s.MainFilePath, _intro = s.IntroFilePath, _looped = (bool)_loop.GetValue(s), _values = Array.ConvertAll(_copied, f => f.GetValue(s)) };
                var am = AudioManager.Singleton;
                if (playing && !_muted(am) && am.FinalMusicVolume * am.AppVolume > 0)
                    r._volume = s.Volume / (am.FinalMusicVolume * am.AppVolume);
                var effect = (DynamicSoundEffectInstance)_effect.GetValue(s);
                if (effect == null || effect.State == SoundState.Stopped)
                    return r;
                r._started = true;
                r._paused = effect.State == SoundState.Paused && !_hushed.Contains(effect);
                // Where it's heard: the files are read ahead by the buffers (a second each) still to play
                var streams = (System.Collections.IList)_streams.GetValue(s);
                r._stream = Math.Min(s.StreamIndex, streams.Count - 1);
                r._at = (long)_position.GetValue(streams[r._stream]);
                FAudio.FAudioSourceVoice_GetState(_songVoice(effect), out var v, 0);
                uint rate = (uint)effect.GetSampleSizeInBytes(TimeSpan.FromSeconds(1)) / 4;
                if (v.BuffersQueued != 0 && rate != 0)
                    r._at -= (long)((v.BuffersQueued - v.SamplesPlayed % rate / (double)rate) * TimeSpan.TicksPerSecond);
                if (r._at < 0)
                {
                    if (r._stream > 0)
                        r._stream--; // (still in the intro)
                    r._at = Math.Max(0, r._at + Length(streams[r._stream]));
                }
                return r;
            }

            static long Length(object stream) => ((NVorbis.VorbisReader)_ogg.GetValue(stream))?.TotalTime.Ticks ?? 0;

            public Paris.Engine.Audio.Song Start()
            {
                var am = AudioManager.Singleton;
                var s = string.IsNullOrEmpty(_intro) ? new Paris.Engine.Audio.Song(_main) : new Paris.Engine.Audio.Song(_main, _intro);
                Loading(s).Wait();
                s.Volume = _muted(am) ? 0 : am.FinalMusicVolume * am.AppVolume * _volume;
                if (_started)
                {
                    s.RequestedStreamIndex = _stream;
                    s.RequestedPositionInStream = _at;
                    s.Play(_looped);
                }
                else
                    _loop.SetValue(s, _looped);
                var effect = (DynamicSoundEffectInstance)_effect.GetValue(s);
                if (effect == null)
                    return s; // (no sound device)
                for (int i = 0; i < _copied.Length; i++)
                    _copied[i].SetValue(s, _values[i]);
                s.UpdateVolume(0);
                if (_paused)
                    effect.Pause();
                return s;
            }

            public override string ToString() => $"{_main} stream {_stream} at {_at / 1e7:F2} s{(_started ? "" : " (not started)")}{(_paused ? " (paused)" : "")}";
        }

        public string Music => _music?.ToString() ?? "none";
        public int Playing => _voices.Sum(r => r.Count(v => v.State != SoundState.Stopped));
    }
}
