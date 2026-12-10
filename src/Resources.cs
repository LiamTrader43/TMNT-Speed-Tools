using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using Paris.Engine;
using Paris.Engine.Context;

namespace TmntSavestates
{
    sealed class ByReference : IEqualityComparer<object>
    {
        public static readonly ByReference Comparer = new ByReference();
        bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
        int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
    }

    /// <summary>The textures states refer to: the game lets go of a stage's when it leaves it, and they're only freed once
    /// no state needs them.</summary>
    static class Resources
    {
        static readonly Dictionary<object, int> _users = new Dictionary<object, int>(ByReference.Comparer); // (states)
        static readonly HashSet<object> _waiting = new HashSet<object>(ByReference.Comparer); // (disposed of by the game)

        public static void Install(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(GraphicsResource), "Dispose", Type.EmptyTypes), prefix: new HarmonyMethod(typeof(Resources), nameof(BeforeDispose)));
            // A scene or a player that's just forgotten (by loading a state) still says its goodbyes when .NET cleans it up,
            // some time later and on another thread: the whole of leaving a stage, done to whichever stage there is by then.
            // The game itself always closes them first, so that only ever happens here.
            h.Patch(AccessTools.Method(typeof(Paris.Engine.Scene.Scene2d), "Dispose", new[] { typeof(bool) }),
                prefix: new HarmonyMethod(typeof(Resources), nameof(NotWhenForgotten)));
            h.Patch(AccessTools.Method(typeof(Paris.Engine.System.PlayerInfo), "Dispose", new[] { typeof(bool) }),
                prefix: new HarmonyMethod(typeof(Resources), nameof(NotWhenForgotten)));
        }

        static bool NotWhenForgotten(bool __0) => __0;

        static bool BeforeDispose(GraphicsResource __instance)
        {
            lock (_users)
            {
                if (!_users.ContainsKey(__instance))
                    return true;
                _waiting.Add(__instance);
                return false;
            }
        }

        public static void Keep(IEnumerable<object> resources)
        {
            lock (_users)
                foreach (var r in resources)
                    _users[r] = _users.TryGetValue(r, out int n) ? n + 1 : 1;
        }

        public static void Release(IEnumerable<object> resources)
        {
            var free = new List<GraphicsResource>();
            lock (_users)
                foreach (var r in resources)
                    if (--_users[r] == 0)
                    {
                        _users.Remove(r);
                        if (_waiting.Remove(r))
                            free.Add((GraphicsResource)r);
                    }
            foreach (var r in free)
                r.Dispose();
        }

        /// <summary>The game is back where these are in use.</summary>
        public static void InUse(IEnumerable<object> resources)
        {
            lock (_users)
                foreach (var r in resources)
                    _waiting.Remove(r);
        }

        public static int Count => _users.Count;
        public static int Waiting => _waiting.Count;
        public static bool Kept(object r) { lock (_users) return _users.ContainsKey(r); }
    }

    /// <summary>What a content manager had loaded: the game's own one, for what's used everywhere, or a stage's or a
    /// menu's, which the game empties when it leaves.</summary>
    sealed partial class Content
    {
        static readonly FieldInfo _items = AccessTools.Field(typeof(ParisContentManager), "mloadedAssets");
        static readonly Type _itemType = _items.FieldType.GetGenericArguments()[1];
        static readonly FieldInfo _itemObject = AccessTools.Field(_itemType, "Obj");
        static readonly FieldInfo _stack = AccessTools.Field(typeof(ParisContentManager), "mLoadingStack");
        static readonly FieldInfo _assets = AccessTools.Field(typeof(ContentManager), "loadedAssets");
        static readonly FieldInfo _disposables = AccessTools.Field(typeof(ContentManager), "disposableAssets");
        static readonly FieldInfo _disposed = AccessTools.Field(typeof(ContentManager), "disposed");
        static readonly FieldInfo _contexts = AccessTools.Field(typeof(ContextManager), "_contextInfo");
        static readonly FieldInfo _preloaded = AccessTools.Field(typeof(ContextManager), "preloadedContext");
        static readonly FieldInfo _contextContent = AccessTools.Field(_contexts.FieldType.GetGenericArguments()[0], "Content");

        readonly ParisContentManager _manager;
        readonly List<KeyValuePair<object, object>> _loaded = new List<KeyValuePair<object, object>>();
        readonly object[] _loading;
        readonly KeyValuePair<string, object>[] _xna;
        readonly IDisposable[] _owned;
        readonly bool _wasDisposed;

        static readonly FieldInfo _context = AccessTools.Field(_contexts.FieldType.GetGenericArguments()[0], "Context");

        /// <summary>The contexts (the stage, a menu) there are now.</summary>
        public static List<object> Contexts()
        {
            var all = new List<object>();
            foreach (var c in (System.Collections.IEnumerable)_contexts.GetValue(ContextManager.Singleton))
                if (_context.GetValue(c) is object o)
                    all.Add(o);
            return all;
        }

        /// <summary>The managers of the contexts there are now.</summary>
        public static List<ParisContentManager> Managers()
        {
            var all = new List<ParisContentManager>();
            var cm = ContextManager.Singleton;
            foreach (var c in (System.Collections.IEnumerable)_contexts.GetValue(cm))
                if (_contextContent.GetValue(c) is ParisContentManager m)
                    all.Add(m);
            foreach (var c in ((System.Collections.IDictionary)_preloaded.GetValue(cm)).Values)
                if (_contextContent.GetValue(c) is ParisContentManager m)
                    all.Add(m);
            return all;
        }

        /// <summary>Everything a manager has loaded (for a state to follow).</summary>
        public static void Follow(ParisContentManager m, Walker w)
        {
            foreach (System.Collections.DictionaryEntry e in (System.Collections.IDictionary)_items.GetValue(m))
                w.Add(_itemObject.GetValue(e.Value));
            foreach (var a in ((Dictionary<string, object>)_assets.GetValue(m)).Values)
                w.Add(a);
            foreach (var d in (List<IDisposable>)_disposables.GetValue(m))
                w.Add(d);
        }

        public Content(ParisContentManager m)
        {
            _manager = m;
            foreach (System.Collections.DictionaryEntry e in (System.Collections.IDictionary)_items.GetValue(m))
                _loaded.Add(new KeyValuePair<object, object>(e.Key, e.Value));
            var stack = (System.Collections.IList)_stack.GetValue(m);
            _loading = new object[stack.Count];
            stack.CopyTo(_loading, 0);
            _xna = ((Dictionary<string, object>)_assets.GetValue(m)).ToArray();
            _owned = ((List<IDisposable>)_disposables.GetValue(m)).ToArray();
            _wasDisposed = (bool)_disposed.GetValue(m);
        }

        /// <summary>A manager of a context that's no longer there: as the game empties one, without its objects' goodbyes
        /// (they'd change the game as it is now).</summary>
        public static void Abandon(ParisContentManager m)
        {
            var owned = (List<IDisposable>)_disposables.GetValue(m);
            foreach (var d in owned.ToArray())
                d?.Dispose();
            owned.Clear();
            ((Dictionary<string, object>)_assets.GetValue(m)).Clear();
            ((System.Collections.IDictionary)_items.GetValue(m)).Clear();
            ((System.Collections.IList)_stack.GetValue(m)).Clear();
            _disposed.SetValue(m, true);
        }

        // A picture or a sound never changes: one loaded since the state can stay loaded (and things that aren't in states,
        // like the fonts' icons, may be using it)
        static bool Unchanging(object asset) => asset is GraphicsResource || asset is Microsoft.Xna.Framework.Audio.SoundEffect;

        /// <summary>Loaded is what was loaded then. What's been loaded since isn't any more: the game uses many of the objects
        /// it loads directly, and one that's been used already isn't what it expects from a file.</summary>
        public void Restore()
        {
            var items = (System.Collections.IDictionary)_items.GetValue(_manager);
            var then = new HashSet<object>(_loaded.Select(i => i.Key));
            var since = new List<object>();
            foreach (System.Collections.DictionaryEntry e in items)
                if (!then.Contains(e.Key) && !Unchanging(_itemObject.GetValue(e.Value)))
                    since.Add(e.Key);
            foreach (var key in since)
                items.Remove(key);
            foreach (var i in _loaded)
                if (!items.Contains(i.Key) || items[i.Key] != i.Value)
                    items[i.Key] = i.Value;
            var stack = (System.Collections.IList)_stack.GetValue(_manager);
            stack.Clear();
            foreach (var l in _loading)
                stack.Add(l);
            var assets = (Dictionary<string, object>)_assets.GetValue(_manager);
            foreach (var a in assets.Where(a => !Unchanging(a.Value)).ToList())
                assets.Remove(a.Key);
            foreach (var a in _xna)
                assets[a.Key] = a.Value;
            var owned = (List<IDisposable>)_disposables.GetValue(_manager);
            var have = new HashSet<object>(owned, ByReference.Comparer);
            owned.AddRange(_owned.Where(o => !have.Contains(o)));
            _disposed.SetValue(_manager, _wasDisposed);
        }
    }
}
