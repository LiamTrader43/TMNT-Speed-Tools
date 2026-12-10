using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Paris.Engine;
using Paris.Engine.Context;

namespace TmntSavestates
{
    /// <summary>The game at one moment, between two of its updates: every object of its own, each with a copy of its
    /// contents. Loading puts the contents back into the very same objects, so everything that refers to them still does.
    /// Made and loaded on the game's main thread, when nothing is loading.
    /// Nearly all of it is the same from one moment to the next: the first state of a place has everything, the others of that
    /// place only what's different from it.</summary>
    sealed partial class Savestate
    {
        /// <summary>Objects and their copies.</summary>
        sealed class Part
        {
            public readonly List<object> Objects = new List<object>(), Copies = new List<object>();
            public readonly List<TypePlan> Plans = new List<TypePlan>();

            public void Add(object o, TypePlan plan)
            {
                Objects.Add(o);
                Plans.Add(plan);
                Copies.Add(plan.Copy(o));
            }

            public void Trim()
            {
                Objects.TrimExcess();
                Copies.TrimExcess();
                Plans.TrimExcess();
            }
        }

        /// <summary>A first state's everything.</summary>
        sealed class Whole
        {
            public readonly Part All = new Part();
            public List<object> Contexts; // (the place: the very stage or menu, this visit to it)
        }

        static readonly List<WeakReference<Whole>> _wholes = new List<WeakReference<Whole>>(); // (the latest last)

        static Policy _policy;
        static readonly Dictionary<Type, TypePlan> _plans = new Dictionary<Type, TypePlan>();
        static FieldInfo[] _statics;

        readonly Whole _whole;
        readonly int[] _not; // (the ones of the whole this state doesn't have, or has otherwise; in order)
        readonly Part _own = new Part(); // (those it has otherwise, and more)
        readonly KeyValuePair<FieldInfo, object>[] _staticValues;
        readonly object[] _resources;
        readonly List<Content> _contents;
        readonly List<object> _contexts;
        readonly Sound _sound;

        public int Objects => _whole.All.Objects.Count - _not.Length + _own.Objects.Count;
        public int OwnObjects => _own.Objects.Count;
        public string Music => _sound.Music;
        public int SoundsPlaying => _sound.Playing;
        public int Textures => _resources.Length;

        public static void Init(Policy policy)
        {
            _policy = policy;
            _plans.Clear();
            _statics = null;
        }

        static readonly FieldInfo _loadingThread = HarmonyLib.AccessTools.Field(typeof(ContextManager), "_loadingThread");

        /// <summary>None of the game's threads is loading or saving: a state can be loaded.</summary>
        public static bool CanLoad
        {
            get
            {
                var cm = ContextManager.Singleton;
                var saves = Paris.Engine.Save.SaveSystemBase.Singleton;
                return cm != null && cm.PreloadState == ContextManager.PreloadingState.Finished &&
                       !((_loadingThread.GetValue(cm) as System.Threading.Thread)?.IsAlive ?? false) && !saves.Saving && !saves.Loading && !saves.Deleting;
            }
        }

        /// <summary>And the game isn't on its way from one place to another: a state can be made.</summary>
        public static bool CanSave
        {
            get
            {
                var cm = ContextManager.Singleton;
                return CanLoad && cm.State == ContextManager.LoadingState.None && !cm.Loading && cm.ContextLoaded && cm.CurrentContext != null &&
                       !(cm.CurrentContext is Paris.Engine.Cutscenes.VideoContext);
            }
        }

        // The scenes that want to know when the window changes: they sign up as they're made and sign off as they go
        static readonly HarmonyLib.AccessTools.FieldRef<GraphicsDevice, EventHandler<EventArgs>> _deviceReset =
            HarmonyLib.AccessTools.FieldRefAccess<GraphicsDevice, EventHandler<EventArgs>>("DeviceReset");
        readonly EventHandler<EventArgs> _onDeviceReset;
        readonly Microsoft.Xna.Framework.Point _window;

        static GraphicsDevice Device => Paris.Engine.Graphics.Renderer.Singleton.GraphicsDevice;
        static Microsoft.Xna.Framework.Point Window =>
            new Microsoft.Xna.Framework.Point(Device.PresentationParameters.BackBufferWidth, Device.PresentationParameters.BackBufferHeight);

        static Walker Walk(List<ParisContentManager> managers, out KeyValuePair<FieldInfo, object>[] values)
        {
            if (_statics == null)
                _statics = _policy.Statics().ToArray();
            var w = new Walker(_policy, _plans);
            var v = new List<KeyValuePair<FieldInfo, object>>(_statics.Length);
            foreach (var f in _statics)
            {
                var value = f.GetValue(null);
                if (!f.IsInitOnly)
                    v.Add(new KeyValuePair<FieldInfo, object>(f, value));
                w.Add(value);
            }
            foreach (var m in managers)
                Content.Follow(m, w);
            foreach (var d in _deviceReset(Device)?.GetInvocationList() ?? new Delegate[0])
                w.Add(d.Target);
            w.Run();
            values = v.ToArray();
            return w;
        }

        // (the achievements' and the saves' threads look at the player's save now and then)
        static void Alone(Action action)
        {
            lock (Paris.Engine.Save.SaveSystemBase.Singleton.ThreadLock)
                lock (Paris.Engine.System.Achievements.AchievementManagerBase.Singleton.ThreadLock)
                    action();
        }

        public static Savestate Make()
        {
            Savestate s = null;
            Alone(() => s = new Savestate());
            return s;
        }

        public void Load() => Alone(Restore);

        /// <summary>The code for everything there is now made ready, so the first state takes no longer than the next.</summary>
        public static void Prepare() => Alone(() =>
        {
            var w = Walk(Content.Managers().Concat(new[] { ContextManager.Singleton.GlobalContentManager }).ToList(), out _);
            var done = new HashSet<TypePlan>();
            for (int i = 0; i < w.Count; i++)
                if (w.Plans[i].Saved && done.Add(w.Plans[i]))
                {
                    var copy = w.Plans[i].Copy(w.Objects[i]);
                    w.Plans[i].Same(w.Objects[i], copy);
                    w.Plans[i].Restore(w.Objects[i], copy);
                }
        });

        Savestate()
        {
            var managers = Content.Managers();
            managers.Add(ContextManager.Singleton.GlobalContentManager);
            var w = Walk(managers, out _staticValues);
            _contexts = Content.Contexts();
            _whole = Find(_contexts);
            if (_whole != null)
                _not = Compare(w, _whole, _own);
            if (_whole == null || _own.Objects.Count > _whole.All.Objects.Count / 4) // (too little left in common)
            {
                _whole = new Whole { Contexts = _contexts };
                for (int i = 0; i < w.Count; i++)
                    if (w.Plans[i].Saved)
                        _whole.All.Add(w.Objects[i], w.Plans[i]);
                _whole.All.Trim();
                _not = new int[0];
                _own = new Part();
                _wholes.RemoveAll(r => !r.TryGetTarget(out _));
                _wholes.Add(new WeakReference<Whole>(_whole));
            }
            _own.Trim();
            var resources = new List<object>();
            for (int i = 0; i < w.Count; i++)
                if (w.Plans[i].Resource)
                    resources.Add(w.Objects[i]);
            _resources = resources.ToArray();
            Resources.Keep(_resources);
            _contents = managers.ConvertAll(m => new Content(m));
            _onDeviceReset = _deviceReset(Device);
            _window = Window;
            _sound = new Sound();
        }

        // The latest whole made in the same place
        static Whole Find(List<object> contexts)
        {
            for (int i = _wholes.Count - 1; i >= 0; i--)
                if (_wholes[i].TryGetTarget(out var whole) && whole.Contexts.Count == contexts.Count &&
                    whole.Contexts.Zip(contexts, ReferenceEquals).All(same => same))
                    return whole;
            return null;
        }

        // What there is now that isn't in the whole as it is now goes to own; which of the whole's don't count
        static int[] Compare(Walker now, Whole whole, Part own)
        {
            var not = new List<int>();
            var met = new bool[now.Count];
            var all = whole.All;
            for (int k = 0; k < all.Objects.Count; k++)
            {
                var o = all.Objects[k];
                int i = now.IndexOf(o);
                if (i >= 0)
                {
                    met[i] = true;
                    if (all.Plans[k].Same(o, all.Copies[k]))
                        continue;
                    own.Add(o, all.Plans[k]);
                }
                not.Add(k);
            }
            for (int i = 0; i < now.Count; i++)
                if (!met[i] && now.Plans[i].Saved)
                    own.Add(now.Objects[i], now.Plans[i]);
            return not.ToArray();
        }

        void Restore()
        {
            var before = Content.Managers();
            var targets = LeftBehind();
            _sound.RestoreEffects();
            var all = _whole.All;
            for (int k = 0, n = 0; k < all.Objects.Count; k++)
                if (n < _not.Length && _not[n] == k)
                    n++;
                else
                    all.Plans[k].Restore(all.Objects[k], all.Copies[k]);
            for (int k = 0; k < _own.Objects.Count; k++)
                _own.Plans[k].Restore(_own.Objects[k], _own.Copies[k]);
            foreach (var s in _staticValues)
                s.Key.SetValue(null, s.Value);
            foreach (var c in _contents)
                c.Restore();
            _deviceReset(Device) = _onDeviceReset;
            if (_window != Window) // (another size since: the scenes fit their cameras to it)
                foreach (var d in _onDeviceReset?.GetInvocationList() ?? new Delegate[0])
                    if (d.Target is Paris.Engine.Scene.Scene2d)
                        ((EventHandler<EventArgs>)d)(Device, EventArgs.Empty);
            _sound.RestoreMusic();
            Resources.InUse(_resources);
            // A context left behind (the state is from another): its textures go once no other state needs them
            var now = Content.Managers();
            foreach (var m in before)
                if (!now.Contains(m))
                    Content.Abandon(m);
            foreach (var t in targets)
                t.Dispose();
        }

        // The pictures to draw on that belong to the contexts the state doesn't have (a stage's cameras'): the game frees
        // them itself when it leaves one, and nothing else would
        List<RenderTarget2D> LeftBehind()
        {
            var w = new Walker(_policy, _plans);
            foreach (var c in Content.Contexts())
                if (!_contexts.Contains(c))
                    w.Add(c);
            var found = new List<RenderTarget2D>();
            if (w.Count == 0)
                return found;
            w.Run();
            for (int i = 0; i < w.Count; i++)
                if (w.Objects[i] is RenderTarget2D t && !Resources.Kept(t))
                    found.Add(t);
            return found;
        }

        /// <summary>The state isn't needed any more.</summary>
        public void Drop() => Resources.Release(_resources);
    }
}
