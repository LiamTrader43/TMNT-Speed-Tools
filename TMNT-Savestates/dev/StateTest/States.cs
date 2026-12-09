using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using TmntSavestates;

// --survey n --survey-file f: what a state at that frame holds
// --states 600,2000:900,...: at each frame a state; <frames> later (300 unless :n), it's loaded and that stretch played
// again (--repeat n: n times): every frame checked against the recording again, and at its end the whole game compared, object by object, with
// how it was the first time
// --library 600:300,900:300,...: a state at each of those frames, all kept; at the run's end they're loaded in a mixed-up order
// (--rounds n: n times each), each stretch played again and compared with the first time
// --state-shots dir: pictures of both times compared too
static partial class Runner
{
    class TestPolicy : GamePolicy
    {
        protected override bool IsGame(Assembly a) => base.IsGame(a) || a == typeof(Runner).Assembly;
        protected override bool StaticsOf(Type t) => base.StaticsOf(t) && t.Assembly != typeof(Runner).Assembly || t == typeof(GameTimeAudio);
    }

    static Policy _statePolicy;
    static List<(int at, int length)> _plan;
    static Savestate _state;
    static int _stateEnd, _savedUpdate, _statePass;
    static Dictionary<string, object> _savedRunner;
    static Fingerprint _first;
    static readonly Dictionary<int, byte[]> _pictures = new Dictionary<int, byte[]>();
    static int _pictureDiffs, _stateFailures;

    // (the test's own counters, as they were at the state)
    static readonly string[] _counters = { "_stageFrame", "_update", "_draws", "_lastMti", "_carriedLivesSet" };
    static FieldInfo F(string n) => typeof(Runner).GetField(n, All);

    static void StatesAfterUpdate()
    {
        if (_statePolicy == null)
        {
            _statePolicy = new TestPolicy();
            foreach (var m in ((GamePolicy)_statePolicy).Missing)
                Console.WriteLine("MISSING " + m);
            Savestate.Init(_statePolicy);
            Survey.PathPolicy = _statePolicy;
            if (Opt("bindings") != null)
                ListBindings();
            _plan = (Opt("states") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(':')).Select(s => (int.Parse(s[0]), s.Length > 1 ? int.Parse(s[1]) : 300)).ToList();
        }
        if (Opt("library") != null)
        {
            if (_stageTicks == 1)
                Library();
            return;
        }
        if (_away)
        {
            if (_awayTicks >= 300 && Savestate.CanLoad)
            {
                _away = false;
                LoadState();
            }
            return;
        }
        if (_stageTicks != 1)
            return;
        if (Opt("survey") is string sv && _stageFrame == int.Parse(sv))
            Survey.Run(Opt("survey-file"), _statePolicy);
        if (_state == null)
        {
            int i = _plan.FindIndex(p => p.at == _stageFrame);
            if (i < 0)
                return;
            if (!Savestate.CanSave)
            {
                Console.WriteLine($"f{_stageFrame}: no state possible now");
                _plan[i] = (_plan[i].at + 1, _plan[i].length);
                return;
            }
            var w = Stopwatch.StartNew();
            _state = Savestate.Make();
            Console.WriteLine($"f{_stageFrame}: state made in {w.ElapsedMilliseconds} ms: {_state.Objects} objects, {_state.Textures} textures, {_state.SoundsPlaying} sounds, music {_state.Music}");
            _savedRunner = _counters.ToDictionary(c => c, c => F(c).GetValue(null));
            _savedRunner["twister"] = Twister.Frame;
            _savedRunner["count"] = Twister.Count;
            _savedRunner["audio"] = GameTimeAudio.Frame;
            _stateEnd = _stageFrame + _plan[i].length;
            _statePass = 1;
            _plan.RemoveAt(i);
            _pictures.Clear();
            return;
        }
        if (Opt("state-shots") != null && _stageFrame % 10 == 0)
        {
            var display = (Microsoft.Xna.Framework.Graphics.RenderTarget2D)HarmonyLib.AccessTools.Field(typeof(Paris.Engine.Context.ContextManager), "_displayRenderTarget").GetValue(null);
            var px = new byte[display.Width * display.Height * 4];
            display.GetData(px);
            if (_statePass == 1)
                _pictures[_stageFrame] = px;
            else if (_pictures.TryGetValue(_stageFrame, out var was) && !was.SequenceEqual(px))
            {
                int n = 0;
                for (int k = 0; k < px.Length; k += 4)
                    if (px[k] != was[k] || px[k + 1] != was[k + 1] || px[k + 2] != was[k + 2]) n++;
                if (_pictureDiffs++ < 6)
                {
                    Console.WriteLine($"f{_stageFrame}: the picture differs after loading ({n} pixels)");
                    Directory.CreateDirectory(Opt("state-shots"));
                    Capture.SavePng(was, display.Width, display.Height, Path.Combine(Opt("state-shots"), $"f{_stageFrame}_first.png"));
                    Capture.SavePng(px, display.Width, display.Height, Path.Combine(Opt("state-shots"), $"f{_stageFrame}_again.png"));
                }
            }
        }
        if (_stageFrame < _stateEnd)
            return;
        if (_statePass > 1)
            Compare();
        if (_statePass <= int.Parse(Opt("repeat", "1")))
        {
            if (_statePass == 1)
                _first = new Fingerprint(_statePolicy);
            if (Opt("away") is string away) // (off to another stage first, as the game goes to one, and 300 frames played there)
            {
                var stages = away.Split(',');
                Paris.Game.GameInfo.Singleton.CurrentStageData = Paris.Game.System.StageList.Singleton.GetStageDataByName(stages[_awayNext++ % stages.Length]);
                Paris.Engine.Context.ContextManager.Singleton.SwitchToContext(typeof(Paris.Game.System.Stage).AssemblyQualifiedName, 1f, Microsoft.Xna.Framework.Color.Black);
                _away = true;
                _awayTicks = 0;
                return;
            }
            LoadState();
            return;
        }
        _state.Drop();
        _state = null;
        _first = null;
    }

    sealed class Kept
    {
        public int At, End;
        public Savestate State;
        public Fingerprint After;
        public Dictionary<string, object> Counters;
        public readonly Dictionary<int, byte[]> Pictures = new Dictionary<int, byte[]>();
    }

    static List<Kept> _library;
    static List<Kept> _order;
    static int _playing = -1;

    static Dictionary<string, object> Counters()
    {
        var c = _counters.ToDictionary(n => n, n => F(n).GetValue(null));
        c["twister"] = Twister.Frame;
        c["count"] = Twister.Count;
        c["audio"] = GameTimeAudio.Frame;
        return c;
    }

    static void SetCounters(Dictionary<string, object> c)
    {
        foreach (var n in _counters)
            F(n).SetValue(null, c[n]);
        Twister.Frame = (int)c["twister"];
        Twister.Count = (long)c["count"];
        GameTimeAudio.Frame = (int)c["audio"];
    }

    static byte[] Picture()
    {
        var display = (Microsoft.Xna.Framework.Graphics.RenderTarget2D)HarmonyLib.AccessTools.Field(typeof(Paris.Engine.Context.ContextManager), "_displayRenderTarget").GetValue(null);
        var px = new byte[display.Width * display.Height * 4];
        display.GetData(px);
        return px;
    }

    static void Library()
    {
        if (_library == null)
            _library = Opt("library").Split(',').Select(s => s.Split(':')).Select(s => new Kept { At = int.Parse(s[0]), End = int.Parse(s[0]) + int.Parse(s[1]) }).ToList();
        if (_playing < 0)
        {
            long before = GC.GetTotalMemory(false);
            foreach (var k in _library)
            {
                if (_stageFrame > k.At && _stageFrame <= k.End && _stageFrame % 50 == 0)
                    k.Pictures[_stageFrame] = Picture();
                if (k.State != null && k.End == _stageFrame)
                    k.After = new Fingerprint(_statePolicy);
                if (k.State == null && _stageFrame >= k.At && Savestate.CanSave)
                {
                    var w = Stopwatch.StartNew();
                    k.End += _stageFrame - k.At;
                    k.At = _stageFrame;
                    k.State = Savestate.Make();
                    k.Counters = Counters();
                    Console.WriteLine($"f{_stageFrame}: state {_library.IndexOf(k) + 1} made in {w.ElapsedMilliseconds} ms: {k.State.Objects} objects, {k.State.OwnObjects} of them its own");
                }
            }
            if (!_library.TrueForAll(k => k.After != null))
                return;
            var random = new Random(7);
            _order = Enumerable.Range(0, int.Parse(Opt("rounds", "2"))).SelectMany(r => _library.OrderBy(k => random.Next())).ToList();
        }
        else
        {
            var k = _order[_playing];
            if (k.Pictures.TryGetValue(_stageFrame, out var was) && !was.SequenceEqual(Picture()))
                _pictureDiffs++;
            if (_stageFrame < k.End)
                return;
            int differences = k.After.Compare(new Fingerprint(_statePolicy), 12);
            Console.WriteLine($"f{_stageFrame}: state {_library.IndexOf(k) + 1} played again: {(differences == 0 ? "the whole game is the same as the first time" : differences + " objects differ")}, {_pictureDiffs} pictures differ, {_mismatches} frames off the recording");
            _pictureDiffs = 0;
        }
        if (++_playing == _order.Count)
        {
            Console.WriteLine("library: done");
            Environment.Exit(0);
        }
        var next = _order[_playing];
        var t = Stopwatch.StartNew();
        next.State.Load();
        Console.WriteLine($"f{_stageFrame}: loaded in {t.ElapsedMilliseconds} ms");
        SetCounters(next.Counters);
    }

    static bool _away;
    static int _awayTicks, _awayNext;

    static void LoadState()
    {
        var w = Stopwatch.StartNew();
        _state.Load();
        Console.WriteLine($"f{_stageFrame}: loaded in {w.ElapsedMilliseconds} ms");
        foreach (var c in _counters)
            F(c).SetValue(null, _savedRunner[c]);
        Twister.Frame = (int)_savedRunner["twister"];
        Twister.Count = (long)_savedRunner["count"];
        GameTimeAudio.Frame = (int)_savedRunner["audio"];
        _statePass++;
    }

    static void Compare()
    {
        var again = new Fingerprint(_statePolicy);
        int differences = _first.Compare(again, 12);
        Console.WriteLine($"f{_stageFrame}: played again: {(differences == 0 ? "the whole game is the same as the first time" : differences + " objects differ")}, {_pictureDiffs} pictures differ, {_mismatches} frames off the recording");
        if (differences != 0 || _mismatches != 0)
            _stateFailures++;
        _pictureDiffs = 0;
    }
}

// The whole game at a moment as a list, object by object in the order they're reached, each with its type and a hash of
// its plain values and of which objects it refers to: two of them are the same only if the games are
sealed class Fingerprint
{
    readonly Walker _w;
    readonly Type[] _types;
    readonly int[] _hashes;
    readonly string[][] _values; // (kept for the comparison's report)
    readonly Policy _policy;
    static readonly Dictionary<Type, TypePlan> _plans = new Dictionary<Type, TypePlan>();

    public Fingerprint(Policy policy)
    {
        _policy = policy;
        _w = new Walker(policy, _plans);
        foreach (var f in policy.Statics())
            _w.Add(f.GetValue(null));
        _w.Run();
        _types = new Type[_w.Count];
        _hashes = new int[_w.Count];
        _snap = new object[_w.Count];
        for (int i = 0; i < _w.Count; i++)
        {
            _types[i] = _w.Objects[i].GetType();
            if (_w.Plans[i].Saved)
                _snap[i] = _w.Plans[i].Copy(_w.Objects[i]);
        }
    }

    readonly object[] _snap;

    string Describe(int i, object value, Type t)
    {
        if (value == null) return "null";
        if (value is string || t.IsPrimitive || t.IsEnum) return value is float x ? x.ToString("R") : value is double d ? d.ToString("R") : value.ToString();
        int k = _w.IndexOf(value);
        return k >= 0 ? "#" + k : value.GetType().Name;
    }

    static bool Skip(FieldInfo f) =>
        // (how hash tables are arranged inside depends on objects' addresses, not on the game)
        f.DeclaringType.IsGenericType && (f.DeclaringType.Namespace ?? "").StartsWith("System.Collections") &&
        (f.Name == "hashCode" || f.Name == "next" || f.Name == "buckets" || f.Name == "m_hashcode" || f.Name == "m_buckets" || f.Name == "_version" || f.Name == "version");

    void Values(int i, object o, Type t, string prefix, List<KeyValuePair<string, string>> into)
    {
        if (o.GetType().Name == "PackedArray") // (tiles)
        {
            t = typeof(int[]);
            o = o.GetType().GetField("Values").GetValue(o);
        }
        if (o is Array a && t.IsArray)
        {
            var e = t.GetElementType();
            int n = 0;
            into.Add(new KeyValuePair<string, string>(prefix + ".Length", a.Length.ToString()));
            foreach (var x in a)
            {
                if (e.IsValueType && !e.IsPrimitive && !e.IsEnum && x != null) Values(i, x, x.GetType(), prefix + "[" + n + "]", into);
                else into.Add(new KeyValuePair<string, string>(prefix + "[" + n + "]", Describe(i, x, e)));
                if (++n > 4096) break;
            }
            return;
        }
        for (var b = t; b != null && b != typeof(object) && b != typeof(ValueType); b = b.BaseType)
            foreach (var f in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!_policy.FieldVisited(f) || Skip(f)) continue;
                var v = f.GetValue(o);
                if (f.FieldType.IsValueType && !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && v != null && !f.FieldType.IsPointer)
                    Values(i, v, v.GetType(), prefix + "." + f.Name, into);
                else
                    into.Add(new KeyValuePair<string, string>(prefix + "." + f.Name, f.FieldType.IsPointer ? "*" : Describe(i, v, f.FieldType)));
            }
    }

    public int Compare(Fingerprint other, int show)
    {
        int differ = 0;
        var kinds = new Dictionary<string, int>();
        int count = Math.Min(_w.Count, other._w.Count);
        if (_w.Count != other._w.Count)
            Console.WriteLine($"  {_w.Count} objects the first time, {other._w.Count} now");
        for (int i = 0; i < count; i++)
        {
            if (_types[i] != other._types[i])
            {
                Console.WriteLine($"  object {i}: {Survey.Name(_types[i])} the first time, {Survey.Name(other._types[i])} now; now at {Survey.From(other._w, i)}");
                return differ + 1; // (the lists are out of step from here)
            }
            if (_snap[i] == null || other._snap[i] == null)
                continue;
            var t = _types[i];
            if (t.IsArray && t.GetElementType().IsPrimitive && Same((Array)_snap[i], (Array)other._snap[i]))
                continue;
            if (Alike(_snap[i], other._snap[i], t, other))
                continue;
            var a = new List<KeyValuePair<string, string>>();
            var b = new List<KeyValuePair<string, string>>();
            Values(i, _snap[i], t, "", a);
            other.Values(i, other._snap[i], t, "", b);
            bool bad = false;
            for (int k = 0; k < Math.Min(a.Count, b.Count); k++)
                if (a[k].Value != b[k].Value)
                {
                    if (Expected(t, a[k].Key)) continue;
                    bad = true;
                    string kind = Survey.Name(t) + a[k].Key;
                    kinds[kind] = kinds.TryGetValue(kind, out int c) ? c + 1 : 1;
                    if (kinds.Count <= show && kinds[kind] == 1)
                        Console.WriteLine($"  {Survey.Name(t)}{a[k].Key}: {a[k].Value} the first time, {b[k].Value} now; at {Survey.From(other._w, i)}");
                }
            if (bad) differ++;
        }
        return differ;
    }

    static readonly Dictionary<Type, FieldInfo[]> _fields = new Dictionary<Type, FieldInfo[]>();

    FieldInfo[] FieldsOf(Type t)
    {
        if (_fields.TryGetValue(t, out var all)) return all;
        var list = new List<FieldInfo>();
        for (var b = t; b != null && b != typeof(object) && b != typeof(ValueType); b = b.BaseType)
            foreach (var f in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (_policy.FieldVisited(f) && !Skip(f) && !f.FieldType.IsPointer)
                    list.Add(f);
        return _fields[t] = list.ToArray();
    }

    // (the quick look: the same values, and references to the same places in the two lists)
    bool Alike(object a, object b, Type t, Fingerprint other)
    {
        if (a == null || b == null) return a == b;
        if (a.GetType() != b.GetType()) return false;
        if (a is string || t.IsPrimitive || t.IsEnum) return a.Equals(b);
        if (a.GetType().Name == "PackedArray")
            return Same((Array)a.GetType().GetField("Values").GetValue(a), (Array)b.GetType().GetField("Values").GetValue(b));
        if (t.IsArray)
        {
            var x = (Array)a; var y = (Array)b;
            if (x.Length != y.Length) return false;
            var e = t.GetElementType();
            if (e.IsPrimitive) return Same(x, y);
            if (!e.IsValueType && x is object[] p && y is object[] q)
            {
                for (int k = 0; k < p.Length; k++)
                    if (!SameReference(p[k], q[k], other)) return false;
                return true;
            }
            var i = x.GetEnumerator(); var j = y.GetEnumerator();
            while (i.MoveNext() && j.MoveNext())
                if (e.IsValueType ? !Alike(i.Current, j.Current, i.Current?.GetType() ?? e, other) : !SameReference(i.Current, j.Current, other)) return false;
            return true;
        }
        foreach (var f in FieldsOf(t))
        {
            var v = f.GetValue(a); var u = f.GetValue(b);
            if (f.FieldType.IsValueType ? !Alike(v, u, v?.GetType() ?? f.FieldType, other) : !SameReference(v, u, other)) return false;
        }
        return true;
    }

    bool SameReference(object a, object b, Fingerprint other)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        if (a is string s) return s.Equals(b as string);
        int i = _w.IndexOf(a), j = other._w.IndexOf(b);
        return i == j && (i >= 0 || a.GetType() == b.GetType());
    }

    static bool Same(Array a, Array b)
    {
        if (a.Length != b.Length) return false;
        int n = Buffer.ByteLength(a);
        for (int k = 0; k < n; k++)
            if (Buffer.GetByte(a, k) != Buffer.GetByte(b, k)) return false;
        return true;
    }

    // (the time of day)
    static bool Expected(Type t, string field) => field.Contains("dateData") || field.Contains("_lastPing") || field.Contains("ollisionTime") || field.Contains("CollisionPeakTime"); // (and a stopwatch)
}
