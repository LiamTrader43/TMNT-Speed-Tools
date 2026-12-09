using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using TmntSavestates;

// --survey <frame> <file>: what a state would hold at that frame: how many objects of each type, how big, where they're
// first reached from
static class Survey
{
    public static void Run(string path, Policy policy)
    {
        var plans = new Dictionary<Type, TypePlan>();
        var w = new Walker(policy, plans);
        var watch = Stopwatch.StartNew();
        var fails = new List<string>();
        int statics = 0;
        foreach (var f in policy.Statics())
        {
            statics++;
            try { w.Add(f.GetValue(null)); }
            catch (Exception e) { fails.Add(f.DeclaringType + "." + f.Name + ": " + (e.InnerException ?? e).Message + " / " + (e.InnerException?.InnerException ?? e.InnerException ?? e).Message); }
        }
        long roots = watch.ElapsedMilliseconds;
        w.Run();
        long first = watch.ElapsedMilliseconds;
        watch.Restart();
        var w2 = new Walker(policy, plans);
        foreach (var f in policy.Statics())
            try { w2.Add(f.GetValue(null)); } catch { }
        long roots2 = watch.ElapsedMilliseconds;
        w2.Run();
        long again = watch.ElapsedMilliseconds;
        watch.Restart();
        var copies = new object[w2.Count];
        for (int i = 0; i < w2.Count; i++)
            if (w2.Plans[i].Saved)
                copies[i] = w2.Plans[i].Copy(w2.Objects[i]);
        long copy = watch.ElapsedMilliseconds;
        watch.Restart();
        for (int i = 0; i < w2.Count; i++)
            if (copies[i] != null)
                w2.Plans[i].Restore(w2.Objects[i], copies[i]);
        long restore = watch.ElapsedMilliseconds;
        using (var o = new StreamWriter(path))
        {
            o.WriteLine($"{statics} statics, {w.Count} objects ({w2.Count} again); first walk {first} ms (roots {roots}), then {again} ms (roots {roots2}), copy {copy} ms, restore {restore} ms");
            foreach (var s in fails)
                o.WriteLine("FAILED " + s);
            var by = new Dictionary<Type, long[]>();
            for (int i = 0; i < w.Count; i++)
            {
                var t = w.Objects[i].GetType();
                if (!by.TryGetValue(t, out var c))
                    by[t] = c = new long[3];
                if (c[0]++ == 0)
                    c[2] = i;
                c[1] += Size(w.Objects[i]);
            }
            o.WriteLine($"{by.Sum(b => b.Value[1]) / 1048576.0:F1} MB");
            foreach (var b in by.OrderByDescending(b => b.Value[1]))
                o.WriteLine($"{b.Value[1],12} {b.Value[0],8} {(plans[b.Key].Saved ? "saved" : plans[b.Key].Resource ? "resource" : "passed")} {Name(b.Key)}  <- {From(w, (int)b.Value[2])}");
        }
        Console.WriteLine($"survey: {w.Count} objects, walk {first} then {again} ms, copy {copy} ms, restore {restore} ms, {fails.Count} failed statics");
    }

    static readonly Dictionary<Type, int> _sizes = new Dictionary<Type, int>();

    static int SizeOf(Type t)
    {
        if (!t.IsValueType) return 8;
        if (_sizes.TryGetValue(t, out int s)) return s;
        if (t.IsEnum) t = Enum.GetUnderlyingType(t);
        s = t == typeof(byte) || t == typeof(sbyte) || t == typeof(bool) ? 1 : t == typeof(short) || t == typeof(ushort) || t == typeof(char) ? 2
            : t == typeof(int) || t == typeof(uint) || t == typeof(float) ? 4 : t.IsPrimitive ? 8
            : t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Sum(f => f.FieldType.IsPointer ? 8 : SizeOf(f.FieldType));
        return _sizes[t] = s;
    }

    static readonly Dictionary<Type, int> _objects = new Dictionary<Type, int>();

    static long Size(object o)
    {
        var t = o.GetType();
        if (o is Array a) return 24 + (long)a.Length * SizeOf(t.GetElementType());
        if (!_objects.TryGetValue(t, out int s))
        {
            s = 16;
            for (var b = t; b != null; b = b.BaseType)
                s += b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Sum(f => f.FieldType.IsPointer ? 8 : SizeOf(f.FieldType));
            _objects[t] = s;
        }
        return s;
    }

    public static string Name(Type t) => t.IsGenericType ? t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(Name)) + ">" : t.IsArray ? Name(t.GetElementType()) + "[]" : t.DeclaringType != null ? t.DeclaringType.Name + "+" + t.Name : t.Name;

    // where an object is first reached from (slow: for the few shown)
    static Dictionary<object, KeyValuePair<object, string>> _parents;
    static Walker _parentsOf;

    sealed class Ref : IEqualityComparer<object>
    {
        bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
        int IEqualityComparer<object>.GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }

    static void Parents(Walker w, Policy policy)
    {
        _parents = new Dictionary<object, KeyValuePair<object, string>>(new Ref());
        foreach (var f in policy.Statics())
            try { var v = f.GetValue(null); if (v != null && !_parents.ContainsKey(v)) _parents[v] = new KeyValuePair<object, string>(null, Name(f.DeclaringType) + "." + f.Name); } catch { }
        for (int i = 0; i < w.Count; i++)
        {
            var o = w.Objects[i];
            foreach (var (name, v) in Refs(o, policy))
                if (v != null && !_parents.ContainsKey(v))
                    _parents[v] = new KeyValuePair<object, string>(o, name);
        }
        _parentsOf = w;
    }

    public static IEnumerable<(string, object)> Refs(object o, Policy policy)
    {
        if (o is Delegate d)
        {
            foreach (var one in d.GetInvocationList()) yield return (".target", one.Target);
            yield break;
        }
        if (o is Array a)
        {
            var e = a.GetType().GetElementType();
            if (e.IsPrimitive) yield break;
            int i = 0;
            foreach (var x in a)
            {
                if (!e.IsValueType) yield return ("[" + i + "]", x);
                else if (x != null) foreach (var (n, v) in Fields(x, x.GetType(), policy)) yield return ("[" + i + "]" + n, v);
                i++;
            }
            yield break;
        }
        for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            foreach (var r in Fields(o, t, policy)) yield return r;
    }

    static IEnumerable<(string, object)> Fields(object o, Type t, Policy policy)
    {
        if (o == null) yield break; // (an empty Nullable)
        foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (!policy.FieldVisited(f) || f.FieldType.IsPrimitive || f.FieldType.IsPointer || f.FieldType.IsEnum) continue;
            if (!f.FieldType.IsValueType) yield return ("." + f.Name, f.GetValue(o));
            else if (f.GetValue(o) is object inner) foreach (var (n, v) in Fields(inner, inner.GetType(), policy)) yield return ("." + f.Name + n, v);
        }
    }

    public static Policy PathPolicy;

    public static string From(Walker w, int i)
    {
        if (_parentsOf != w) Parents(w, PathPolicy);
        var parts = new List<string>();
        var o = w.Objects[i];
        for (int k = 0; k < 14 && o != null && _parents.TryGetValue(o, out var p); k++)
        {
            parts.Insert(0, p.Value + (p.Key != null && k < 13 ? "" : ""));
            o = p.Key;
        }
        return string.Join("", parts);
    }
}
