using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;
using Paris.Engine;
using Paris.Engine.Audio;
using Paris.Engine.Context;

namespace TmntSavestates
{
    // ---- A savestate in a file, loaded in another run of the game ----
    //
    // The file has every object of the state with its contents, and for each thing the state only points to (a picture the
    // game loaded, one of its services, a piece of its code) a way to find that thing again in another run. Loading pairs the
    // file's objects with the game's own as they are now, from the same starting points, makes the ones there aren't, and
    // puts every content back.
    // What a file can ask for is no more than what a state has: only the types states keep are made, only code the game
    // itself points to is pointed to, and only files from the game's folder are read.

    /// <summary>A file that can't be loaded here: says why.</summary>
    sealed class DiskException : Exception
    {
        public DiskException(string message) : base(message) { }
    }

    sealed partial class Savestate
    {
        const uint Magic = 0x5653_4D54; // ("TMSV")
        const int Format = 1;

        // (what a file may hold at most: more is a broken or doctored one)
        const int MostObjects = 4_000_000, MostElements = 64 << 20, MostText = 1 << 20, MostTypes = 100_000, MostExternals = 4_000_000;

        enum Leaf : byte { Value, Ref, Native, Optional }

        /// <summary>One plain value or reference inside an object, down through the structs it's in.</summary>
        sealed class Slot
        {
            public FieldInfo[] Chain;
            public Type Type; // (a value's own type: a primitive, an enum)
            public Leaf Kind;
        }

        static readonly Dictionary<Type, Slot[]> _slots = new Dictionary<Type, Slot[]>();

        // An object's (or an array element's) values in order; fields: its own, or null for a struct's
        static Slot[] SlotsOf(Type t, FieldInfo[] fields)
        {
            lock (_slots)
            {
                if (_slots.TryGetValue(t, out var all))
                    return all;
                var list = new List<Slot>();
                foreach (var f in fields ?? StructFields(t))
                    Expand(list, new[] { f }, f.FieldType);
                return _slots[t] = list.ToArray();
            }
        }

        static FieldInfo[] StructFields(Type t) =>
            t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        static void Expand(List<Slot> into, FieldInfo[] chain, Type t)
        {
            if (t.IsPointer || t == typeof(IntPtr) || t == typeof(UIntPtr))
                into.Add(new Slot { Chain = chain, Type = t, Kind = Leaf.Native });
            else if (Nullable.GetUnderlyingType(t) is Type inner) // (read through reflection, it's either nothing or what's inside)
                into.Add(new Slot { Chain = chain, Type = inner, Kind = Leaf.Optional });
            else if (t.IsPrimitive || t.IsEnum)
                into.Add(new Slot { Chain = chain, Type = t, Kind = Leaf.Value });
            else if (t.IsValueType)
            {
                if (chain[chain.Length - 1].IsDefined(typeof(System.Runtime.CompilerServices.FixedBufferAttribute), false))
                    throw new NotSupportedException("a fixed buffer: " + chain[chain.Length - 1].DeclaringType + "." + chain[chain.Length - 1].Name);
                foreach (var f in StructFields(t))
                    Expand(into, chain.Concat(new[] { f }).ToArray(), f.FieldType);
            }
            else
                into.Add(new Slot { Chain = chain, Type = t, Kind = Leaf.Ref });
        }

        static object Get(object o, Slot s)
        {
            foreach (var f in s.Chain)
                o = f.GetValue(o);
            return o;
        }

        // ---- Plain values ----

        // A struct of plain values only, or a plain value (what a Nullable holds): null, or it
        static void WriteOptional(BinaryWriter w, Type t, object v)
        {
            w.Write(v != null);
            if (v != null)
                WritePlain(w, t, v);
        }

        static void WritePlain(BinaryWriter w, Type t, object v)
        {
            if (t.IsPrimitive || t.IsEnum)
            {
                WriteValue(w, t, v);
                return;
            }
            foreach (var f in StructFields(t))
            {
                var ft = f.FieldType;
                if (ft.IsPointer || ft == typeof(IntPtr) || ft == typeof(UIntPtr))
                    continue;
                if (Nullable.GetUnderlyingType(ft) is Type inner)
                    WriteOptional(w, inner, f.GetValue(v));
                else if (ft.IsValueType)
                    WritePlain(w, ft, f.GetValue(v));
                else
                    throw new NotSupportedException("a reference inside a Nullable: " + t + "." + f.Name);
            }
        }

        static object ReadOptional(BinaryReader r, Type t) => r.ReadBoolean() ? ReadPlain(r, t) : null;

        static object ReadPlain(BinaryReader r, Type t)
        {
            if (t.IsPrimitive || t.IsEnum)
                return ReadValue(r, t);
            var box = Activator.CreateInstance(t);
            foreach (var f in StructFields(t))
            {
                var ft = f.FieldType;
                if (ft.IsPointer || ft == typeof(IntPtr) || ft == typeof(UIntPtr))
                    continue;
                if (Nullable.GetUnderlyingType(ft) is Type inner)
                    f.SetValue(box, ReadOptional(r, inner));
                else if (ft.IsValueType)
                    f.SetValue(box, ReadPlain(r, ft));
                else
                    throw new DiskException("a reference inside a Nullable: " + t + "." + f.Name);
            }
            return box;
        }

        static readonly Dictionary<string, StringComparer> Comparers = new Dictionary<string, StringComparer>
        {
            ["Ordinal"] = StringComparer.Ordinal, ["OrdinalIgnoreCase"] = StringComparer.OrdinalIgnoreCase,
            ["InvariantCulture"] = StringComparer.InvariantCulture, ["InvariantCultureIgnoreCase"] = StringComparer.InvariantCultureIgnoreCase,
            ["CurrentCulture"] = StringComparer.CurrentCulture, ["CurrentCultureIgnoreCase"] = StringComparer.CurrentCultureIgnoreCase,
        };

        static TypeCode Code(Type t) => Type.GetTypeCode(t.IsEnum ? Enum.GetUnderlyingType(t) : t);

        static void WriteValue(BinaryWriter w, Type t, object v)
        {
            switch (Code(t))
            {
                case TypeCode.Boolean: w.Write((bool)v); break;
                case TypeCode.Char: w.Write((ushort)(char)v); break;
                case TypeCode.SByte: w.Write(Convert.ToSByte(v)); break;
                case TypeCode.Byte: w.Write(Convert.ToByte(v)); break;
                case TypeCode.Int16: w.Write(Convert.ToInt16(v)); break;
                case TypeCode.UInt16: w.Write(Convert.ToUInt16(v)); break;
                case TypeCode.Int32: w.Write(Convert.ToInt32(v)); break;
                case TypeCode.UInt32: w.Write(Convert.ToUInt32(v)); break;
                case TypeCode.Int64: w.Write(Convert.ToInt64(v)); break;
                case TypeCode.UInt64: w.Write(Convert.ToUInt64(v)); break;
                case TypeCode.Single: w.Write(BitConverter.ToInt32(BitConverter.GetBytes((float)v), 0)); break;
                case TypeCode.Double: w.Write(BitConverter.DoubleToInt64Bits((double)v)); break;
                default: throw new NotSupportedException("a value of " + t);
            }
        }

        static object ReadValue(BinaryReader r, Type t)
        {
            object v;
            switch (Code(t))
            {
                case TypeCode.Boolean: v = r.ReadBoolean(); break;
                case TypeCode.Char: v = (char)r.ReadUInt16(); break;
                case TypeCode.SByte: v = r.ReadSByte(); break;
                case TypeCode.Byte: v = r.ReadByte(); break;
                case TypeCode.Int16: v = r.ReadInt16(); break;
                case TypeCode.UInt16: v = r.ReadUInt16(); break;
                case TypeCode.Int32: v = r.ReadInt32(); break;
                case TypeCode.UInt32: v = r.ReadUInt32(); break;
                case TypeCode.Int64: v = r.ReadInt64(); break;
                case TypeCode.UInt64: v = r.ReadUInt64(); break;
                case TypeCode.Single: v = BitConverter.ToSingle(BitConverter.GetBytes(r.ReadInt32()), 0); break;
                case TypeCode.Double: v = BitConverter.Int64BitsToDouble(r.ReadInt64()); break;
                default: throw new DiskException("a value of " + t);
            }
            return t.IsEnum ? Enum.ToObject(t, v) : v;
        }

        static int Size(Type t)
        {
            switch (Code(t))
            {
                case TypeCode.Boolean: case TypeCode.SByte: case TypeCode.Byte: return 1;
                case TypeCode.Char: case TypeCode.Int16: case TypeCode.UInt16: return 2;
                case TypeCode.Int32: case TypeCode.UInt32: case TypeCode.Single: return 4;
                default: return 8;
            }
        }

        static string Text(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < -1 || n > MostText)
                throw new DiskException("a text " + n + " long");
            if (n < 0)
                return null;
            var b = r.ReadBytes(n * 2);
            if (b.Length != n * 2)
                throw new EndOfStreamException();
            return System.Text.Encoding.Unicode.GetString(b);
        }

        static void Text(BinaryWriter w, string s)
        {
            if (s == null)
            {
                w.Write(-1);
                return;
            }
            w.Write(s.Length);
            w.Write(System.Text.Encoding.Unicode.GetBytes(s));
        }

        // ---- Types, by what they're made of (never a name handed to .NET to look up: that could load anything) ----

        sealed class TypeTable
        {
            public readonly List<Type> List = new List<Type>();
            readonly Dictionary<Type, int> _ids = new Dictionary<Type, int>();
            readonly MemoryStream _data = new MemoryStream();
            readonly BinaryWriter _w;

            public TypeTable() => _w = new BinaryWriter(_data);

            public int Id(Type t)
            {
                if (_ids.TryGetValue(t, out int id))
                    return id;
                if (t.IsArray)
                {
                    int e = Id(t.GetElementType());
                    _w.Write((byte)1);
                    _w.Write(e);
                    _w.Write(t == t.GetElementType().MakeArrayType() ? 0 : t.GetArrayRank());
                }
                else if (t.IsGenericType && !t.IsGenericTypeDefinition)
                {
                    int d = Id(t.GetGenericTypeDefinition());
                    var args = t.GetGenericArguments().Select(Id).ToArray();
                    _w.Write((byte)2);
                    _w.Write(d);
                    _w.Write(args.Length);
                    foreach (int a in args)
                        _w.Write(a);
                }
                else
                {
                    _w.Write((byte)0);
                    Text(_w, t.Assembly.GetName().Name);
                    Text(_w, t.FullName);
                }
                id = List.Count;
                List.Add(t);
                _ids[t] = id;
                return id;
            }

            public void WriteTo(BinaryWriter w)
            {
                w.Write(List.Count);
                _w.Flush();
                _data.WriteTo(w.BaseStream);
            }

            public static Type[] Read(BinaryReader r, Policy policy)
            {
                int n = r.ReadInt32();
                if (n < 0 || n > MostTypes)
                    throw new DiskException(n + " types");
                var types = new Type[n];
                var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && policy.Known(a))
                    .GroupBy(a => a.GetName().Name).ToDictionary(g => g.Key, g => g.First());
                Type Earlier(int k, int i) => k >= 0 && k < i ? types[k] : throw new DiskException("a type out of order");
                for (int i = 0; i < n; i++)
                {
                    byte kind = r.ReadByte();
                    try
                    {
                        if (kind == 0)
                        {
                            string assembly = Text(r), name = Text(r);
                            if (assembly == null || name == null || !assemblies.TryGetValue(assembly, out var a) || name.IndexOfAny(new[] { ',', '[', ']', '&', '*' }) >= 0)
                                throw new DiskException("a type from elsewhere: " + name + ", " + assembly);
                            types[i] = a.GetType(name, false) ?? throw new DiskException("no type " + name + " in " + assembly);
                        }
                        else if (kind == 1)
                        {
                            var e = Earlier(r.ReadInt32(), i);
                            int rank = r.ReadInt32();
                            if (rank < 0 || rank > 8)
                                throw new DiskException("an array of rank " + rank);
                            types[i] = rank == 0 ? e.MakeArrayType() : e.MakeArrayType(rank);
                        }
                        else if (kind == 2)
                        {
                            var d = Earlier(r.ReadInt32(), i);
                            int count = r.ReadInt32();
                            if (!d.IsGenericTypeDefinition || count != d.GetGenericArguments().Length)
                                throw new DiskException("a generic type that isn't one: " + d);
                            var args = new Type[count];
                            for (int k = 0; k < count; k++)
                                args[k] = Earlier(r.ReadInt32(), i);
                            types[i] = d.MakeGenericType(args);
                        }
                        else
                            throw new DiskException("a type of kind " + kind);
                    }
                    catch (ArgumentException e) { throw new DiskException("a type that can't be: " + e.Message); }
                }
                return types;
            }
        }

        // ---- Writing ----

        /// <summary>The state in a file (made just now: the game is still as it was).</summary>
        public string Write(Stream to, IDictionary<string, long> extra) => ForDisk().Run(to, extra);

        /// <summary>What the file needs of the game as it is now (on the game's thread, right after the state's made); the
        /// writing itself can be done on another thread, any time later.</summary>
        public Writer ForDisk()
        {
            Writer w = null;
            Alone(() => w = new Writer(this));
            return w;
        }

        internal sealed class Writer
        {
            readonly Savestate _s;
            readonly TypeTable _types = new TypeTable();
            readonly Dictionary<object, int> _index = new Dictionary<object, int>(ByReference.Comparer);
            readonly List<object> _objects = new List<object>(), _copies = new List<object>();
            readonly List<TypePlan> _plans = new List<TypePlan>();
            readonly Dictionary<object, int> _external = new Dictionary<object, int>(ByReference.Comparer);
            readonly List<byte[]> _externals = new List<byte[]>();
            readonly Dictionary<object, (int slot, byte which, string key)> _assets = new Dictionary<object, (int, byte, string)>(ByReference.Comparer);
            Dictionary<object, List<FieldInfo>> _paths = new Dictionary<object, List<FieldInfo>>(ByReference.Comparer);
            // (found again only when the place changes: the game's lasting objects stay where they are while it's there)
            static List<object> _pathsPlace;
            static Dictionary<object, List<FieldInfo>> _pathsThere;
            public readonly Dictionary<string, int> Unknown = new Dictionary<string, int>(); // (what couldn't be named: by type, and who has it)
            string _where = "";

            public Writer(Savestate s)
            {
                _s = s;
                if (_pathsPlace != null && _pathsPlace.Count == s._contexts.Count && _pathsPlace.Zip(s._contexts, ReferenceEquals).All(x => x))
                    _paths = _pathsThere;
                else
                {
                    Index();
                    FindPaths();
                    _pathsPlace = s._contexts;
                    _pathsThere = _paths;
                }
                foreach (var f in _statics)
                    if (!(f.IsInitOnly && f.FieldType.IsValueType))
                        _roots.Add((f, f.IsInitOnly ? f.GetValue(null) : null));
                _owners = Sound.Owners();
            }

            readonly List<(FieldInfo field, object value)> _roots = new List<(FieldInfo, object)>(); // (a read-only one's value)
            readonly Dictionary<object, (object sfx, int k)> _owners;

            bool _indexed;

            // The state's objects (they don't change once it's made: this can be done on any thread)
            void Index()
            {
                if (_indexed)
                    return;
                _indexed = true;
                var all = _s._whole.All;
                for (int k = 0, n = 0; k < all.Objects.Count; k++)
                    if (n < _s._not.Length && _s._not[n] == k)
                        n++;
                    else
                        Add(all.Objects[k], all.Plans[k], all.Copies[k]);
                for (int k = 0; k < _s._own.Objects.Count; k++)
                    Add(_s._own.Objects[k], _s._own.Plans[k], _s._own.Copies[k]);
                for (int slot = 0; slot < _s._contents.Count; slot++)
                    foreach (var (key, obj, which) in _s._contents[slot].Assets())
                        if (obj != null && !_assets.ContainsKey(obj))
                            _assets[obj] = (slot, which, key);
            }

            void Add(object o, TypePlan plan, object copy)
            {
                if (!Known(o.GetType()))
                    return; // (made of a type a file can't name, a library's: this run's own, as what it points to is)
                _index[o] = _objects.Count;
                _objects.Add(o);
                _plans.Add(plan);
                _copies.Add(copy);
            }

            // Where the game's own lasting objects are: its static fields, and the fields of what's there (three deep)
            void FindPaths()
            {
                const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var level = new List<(object, List<FieldInfo>)>();
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && _policy.Game(x)))
                {
                    Type[] types;
                    try { types = a.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    foreach (var t in types)
                    {
                        if (t.ContainsGenericParameters)
                            continue;
                        foreach (var f in t.GetFields(statics))
                        {
                            if (f.IsLiteral || f.FieldType.IsValueType || f.FieldType.IsPointer)
                                continue;
                            object v;
                            try { v = f.GetValue(null); }
                            catch (Exception) { continue; }
                            Note(v, new List<FieldInfo> { f }, level);
                        }
                    }
                }
                for (int depth = 1; depth < 3; depth++)
                {
                    var next = new List<(object, List<FieldInfo>)>();
                    foreach (var (o, path) in level)
                        if (!_index.ContainsKey(o) && !(o is Array) && !(o is string) && !(o is Delegate))
                            foreach (var f in AllFields(o.GetType(), fields))
                            {
                                if (f.FieldType.IsValueType || f.FieldType.IsPointer || !_policy.Known(f.DeclaringType.Assembly))
                                    continue;
                                object v;
                                try { v = f.GetValue(o); }
                                catch (Exception) { continue; }
                                Note(v, new List<FieldInfo>(path) { f }, next);
                            }
                    level = next;
                }
            }

            void Note(object v, List<FieldInfo> path, List<(object, List<FieldInfo>)> level)
            {
                if (v == null || _paths.ContainsKey(v))
                    return;
                _paths[v] = path;
                level.Add((v, path));
            }

            static IEnumerable<FieldInfo> AllFields(Type t, BindingFlags flags)
            {
                for (; t != null && t != typeof(object); t = t.BaseType)
                    foreach (var f in t.GetFields(flags | BindingFlags.DeclaredOnly))
                        yield return f;
            }

            // (a type, and what it's made of, from a place a file can name)
            static bool Known(Type t) =>
                _policy.Known(t.Assembly) && (!t.IsArray || Known(t.GetElementType())) && (!t.IsGenericType || t.GetGenericArguments().All(Known));

            int Ref(object v)
            {
                if (v == null)
                    return 0;
                if (_index.TryGetValue(v, out int i))
                    return i + 1;
                if (_external.TryGetValue(v, out int e))
                    return -(e + 1);
                e = _externals.Count;
                _external[v] = e;
                _externals.Add(null);
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                var t = v.GetType();
                if (v is string s)
                {
                    w.Write((byte)1);
                    Text(w, s);
                }
                else if ((t.IsPrimitive || t.IsEnum) && Known(t))
                {
                    w.Write((byte)2);
                    w.Write(_types.Id(t));
                    WriteValue(w, t, v);
                }
                else if (v is Type type && Known(type))
                {
                    w.Write((byte)3);
                    w.Write(_types.Id(type));
                }
                else if (v is Delegate d && Known(t) && d.GetInvocationList().All(c => c.Method.DeclaringType != null && _policy.Game(c.Method.DeclaringType.Assembly)))
                {
                    var calls = d.GetInvocationList();
                    w.Write((byte)4);
                    w.Write(_types.Id(t));
                    w.Write(calls.Length);
                    foreach (var c in calls)
                    {
                        w.Write(_types.Id(c.Method.DeclaringType));
                        w.Write(c.Method.MetadataToken);
                        w.Write(Ref(c.Target));
                    }
                }
                else if (_assets.TryGetValue(v, out var a) && Known(t))
                {
                    w.Write((byte)5);
                    w.Write(_types.Id(t));
                    w.Write(a.slot);
                    w.Write(a.which);
                    Text(w, a.key);
                }
                else if (_paths.TryGetValue(v, out var path))
                {
                    w.Write((byte)6);
                    w.Write(path.Count);
                    foreach (var f in path)
                    {
                        w.Write(_types.Id(f.DeclaringType));
                        Text(w, f.Name);
                    }
                }
                else if (v is StringComparer comparer && Comparers.FirstOrDefault(c => ReferenceEquals(c.Value, comparer)).Key is string which)
                {
                    w.Write((byte)9);
                    Text(w, which);
                }
                else if (v is RenderTarget2D target)
                {
                    w.Write((byte)7);
                    w.Write(target.Width);
                    w.Write(target.Height);
                    w.Write(target.LevelCount > 1);
                    w.Write((int)target.Format);
                    w.Write((int)target.DepthStencilFormat);
                    w.Write(target.MultiSampleCount);
                    w.Write((int)target.RenderTargetUsage);
                }
                else
                {
                    w.Write((byte)8);
                    Text(w, t.FullName);
                    string name = t.Name + " <- " + _where;
                    Unknown[name] = Unknown.TryGetValue(name, out int n) ? n + 1 : 1;
                }
                _externals[e] = m.ToArray();
                return -(e + 1);
            }

            void WriteSlots(BinaryWriter w, object o, Slot[] slots)
            {
                foreach (var s in slots)
                {
                    if (s.Kind == Leaf.Native)
                        continue;
                    object v;
                    _where = o.GetType().Name + "." + s.Chain[s.Chain.Length - 1].Name;
                    try { v = Get(o, s); }
                    catch (TargetException) { throw new NotSupportedException($"{o?.GetType()}: {string.Join(".", s.Chain.Select(f => f.DeclaringType.Name + ":" + f.Name))}"); }
                    if (s.Kind == Leaf.Value)
                        WriteValue(w, s.Type, v);
                    else if (s.Kind == Leaf.Optional)
                        WriteOptional(w, s.Type, v);
                    else
                        w.Write(Ref(v));
                }
            }

            void WriteObject(BinaryWriter w, int i)
            {
                var o = _objects[i];
                var copy = _copies[i];
                var plan = _plans[i];
                var t = o.GetType();
                w.Write(_types.Id(t));
                if (!t.IsArray)
                {
                    WriteSlots(w, copy, SlotsOf(t, plan.Fields));
                    return;
                }
                var e = t.GetElementType();
                if (copy is TypePlan.PackedArray packed)
                {
                    w.Write(packed.Elements.Length);
                    int each = plan.Fields.Length;
                    w.Write(each);
                    for (int k = 0; k < packed.Elements.Length; k++)
                    {
                        bool there = packed.Elements.GetValue(k) != null;
                        w.Write(there);
                        if (there)
                            for (int f = 0; f < each; f++)
                                w.Write(packed.Values[k * each + f]);
                    }
                    return;
                }
                var array = (Array)copy;
                w.Write(array.Rank);
                for (int d = 0; d < array.Rank; d++)
                    w.Write(array.GetLength(d));
                if (e.IsPrimitive)
                {
                    var bytes = new byte[Buffer.ByteLength(array)];
                    Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                    w.Write(bytes);
                }
                else if (e.IsEnum || e.IsPointer || e == typeof(IntPtr) || e == typeof(UIntPtr))
                    foreach (var x in array)
                        WriteValue(w, e.IsEnum ? e : typeof(long), e.IsEnum ? x : 0L);
                else if (Nullable.GetUnderlyingType(e) is Type inner)
                    foreach (var x in array)
                        WriteOptional(w, inner, x);
                else if (e.IsValueType)
                {
                    var slots = SlotsOf(e, null);
                    foreach (var x in array)
                        WriteSlots(w, x, slots);
                }
                else
                {
                    _where = t.Name + "[]";
                    if (array is object[] refs)
                        for (int k = 0; k < refs.Length; k++)
                            w.Write(Ref(refs[k]));
                    else
                        foreach (var x in array)
                            w.Write(Ref(x));
                }
            }

            /// <summary>Writes the file; says what it had no way to name.</summary>
            public string Run(Stream to, IDictionary<string, long> extra)
            {
                Index();
                var body = new MemoryStream();
                var w = new BinaryWriter(body);
                // The objects, each type's fields told once (a file from another version of the game isn't read)
                var schemas = new MemoryStream();
                var sw = new BinaryWriter(schemas);
                var told = new HashSet<Type>();
                int schemaCount = 0;
                w.Write(_objects.Count);
                for (int i = 0; i < _objects.Count; i++)
                {
                    var t = _objects[i].GetType();
                    if (!t.IsArray && told.Add(t))
                    {
                        schemaCount++;
                        sw.Write(_types.Id(t));
                        sw.Write(_plans[i].Fields.Length);
                        foreach (var f in _plans[i].Fields)
                        {
                            sw.Write(_types.Id(f.DeclaringType));
                            Text(sw, f.Name);
                            Text(sw, f.FieldType.FullName);
                        }
                    }
                    WriteObject(w, i);
                }
                // Where it all starts: the static fields
                var values = _s._staticValues.ToDictionary(p => p.Key, p => p.Value);
                w.Write(_roots.Count);
                foreach (var (f, value) in _roots)
                {
                    _where = "static " + f.DeclaringType.Name + "." + f.Name;
                    w.Write(_types.Id(f.DeclaringType));
                    Text(w, f.Name);
                    w.Write(f.IsInitOnly);
                    w.Write(Ref(f.IsInitOnly ? value : values.TryGetValue(f, out var v) ? v : null));
                }
                // The places (a stage, a menu), what was loaded for them, and the scenes that hear of the window's size
                w.Write(_s._contexts.Count);
                foreach (var c in _s._contexts)
                    w.Write(Ref(c));
                w.Write(_s._contents.Count);
                foreach (var c in _s._contents)
                    c.Write(w, Ref);
                w.Write(Ref(_s._onDeviceReset));
                w.Write(_s._window.X);
                w.Write(_s._window.Y);
                _s._sound.Write(w, Ref, _index, _owners);
                w.Write(extra?.Count ?? 0);
                foreach (var p in extra ?? new Dictionary<string, long>())
                {
                    Text(w, p.Key);
                    w.Write(p.Value);
                }
                w.Flush();
                sw.Flush();

                using (var z = new DeflateStream(to, CompressionLevel.Fastest, true))
                {
                    var o = new BinaryWriter(z);
                    o.Write(Magic);
                    o.Write(Format);
                    Text(o, typeof(Paris.Paris).Assembly.GetName().Version.ToString());
                    _types.WriteTo(o);
                    o.Write(schemaCount);
                    schemas.WriteTo(z);
                    o.Write(_externals.Count);
                    foreach (var x in _externals)
                        o.Write(x);
                    body.WriteTo(z);
                    o.Flush();
                }
                return string.Join(", ", Unknown.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}"));
            }
        }

        // ---- Reading ----

        /// <summary>A file's state, read (nothing in the game changed yet).</summary>
        public sealed class FromDisk
        {
            internal Type[] Types;
            internal Rec[] Objects;
            internal byte[][] Externals;
            internal (FieldInfo field, int value)[] Statics;
            internal int[] Contexts;
            internal Content.Saved[] Contents;
            internal int DeviceReset;
            internal Microsoft.Xna.Framework.Point Window;
            internal Sound.Saved Sound;
            public Dictionary<string, long> Extra = new Dictionary<string, long>();
        }

        internal sealed class Rec
        {
            public Type Type;
            public int[] Lengths; // (an array's)
            public object[] Values; // (by slot; an array's: by element and slot)
            public int[] Refs;
            public Array Plain; // (an array of plain values: all of them)
            public bool[] Present; // (a packed array's elements)
            public int[] Packed;
        }

        public static FromDisk Read(Stream from)
        {
            if (_statics == null)
                _statics = _policy.Statics().ToArray();
            return new Reader(from).Run();
        }

        sealed class Reader
        {
            readonly BinaryReader _r;
            readonly FromDisk _d = new FromDisk();

            public Reader(Stream from) => _r = new BinaryReader(new DeflateStream(from, CompressionMode.Decompress));

            int Count(int most, string what)
            {
                int n = _r.ReadInt32();
                if (n < 0 || n > most)
                    throw new DiskException(n + " " + what);
                return n;
            }

            Type TypeAt(int id) => id >= 0 && id < _d.Types.Length ? _d.Types[id] : throw new DiskException("type " + id);

            int Ref()
            {
                int r = _r.ReadInt32();
                if (r > 0 && r > _objectCount || r < 0 && -r > _d.Externals.Length)
                    throw new DiskException("a reference to nothing: " + r);
                return r;
            }

            int _objectCount;

            public FromDisk Run()
            {
                if (_r.ReadUInt32() != Magic)
                    throw new DiskException("not a savestate");
                if (_r.ReadInt32() != Format)
                    throw new DiskException("made by another version of TMNT Speed Tools");
                string game = Text(_r);
                if (game != typeof(Paris.Paris).Assembly.GetName().Version.ToString())
                    throw new DiskException("made with version " + game + " of the game");
                _d.Types = TypeTable.Read(_r, _policy);
                // The types' fields must be this game's
                var fields = new Dictionary<Type, FieldInfo[]>();
                int schemas = Count(MostTypes, "kinds of objects");
                for (int i = 0; i < schemas; i++)
                {
                    var t = TypeAt(_r.ReadInt32());
                    var plan = PlanOf(t);
                    if (!plan.Saved || t.IsArray || plan.Fields == null)
                        throw new DiskException("an object of a kind no state has: " + t);
                    int n = Count(100_000, "fields");
                    if (n != plan.Fields.Length)
                        throw new DiskException("made with another version of the game (" + t + ")");
                    for (int k = 0; k < n; k++)
                    {
                        var declaring = TypeAt(_r.ReadInt32());
                        string name = Text(_r), type = Text(_r);
                        var f = plan.Fields[k];
                        if (f.DeclaringType != declaring || f.Name != name || f.FieldType.FullName != type)
                            throw new DiskException("made with another version of the game (" + t + "." + name + ")");
                    }
                    fields[t] = plan.Fields;
                }
                int externals = Count(MostExternals, "things pointed to");
                _d.Externals = new byte[externals][];
                for (int i = 0; i < externals; i++)
                    _d.Externals[i] = ReadExternal();
                _objectCount = Count(MostObjects, "objects");
                _d.Objects = new Rec[_objectCount];
                long elements = 0;
                for (int i = 0; i < _objectCount; i++)
                    _d.Objects[i] = ReadObject(fields, ref elements);
                int statics = Count(1_000_000, "static fields");
                var list = new List<(FieldInfo, int)>();
                var known = new HashSet<FieldInfo>(_statics);
                for (int i = 0; i < statics; i++)
                {
                    var t = TypeAt(_r.ReadInt32());
                    string name = Text(_r);
                    bool initOnly = _r.ReadBoolean();
                    int v = Ref();
                    var f = t.GetField(name ?? "", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (f != null && f.IsInitOnly == initOnly && known.Contains(f))
                        list.Add((f, v));
                }
                _d.Statics = list.ToArray();
                _d.Contexts = new int[Count(1000, "places")];
                for (int i = 0; i < _d.Contexts.Length; i++)
                    _d.Contexts[i] = Ref();
                _d.Contents = new Content.Saved[Count(1000, "content managers")];
                for (int i = 0; i < _d.Contents.Length; i++)
                    _d.Contents[i] = Content.Saved.Read(_r, Ref, TypeAt);
                _d.DeviceReset = Ref();
                _d.Window = new Microsoft.Xna.Framework.Point(_r.ReadInt32(), _r.ReadInt32());
                _d.Sound = TmntSavestates.Sound.Saved.Read(_r, Ref, TypeAt);
                int extra = Count(1000, "notes");
                for (int i = 0; i < extra; i++)
                    _d.Extra[Text(_r) ?? ""] = _r.ReadInt64();
                return _d;
            }

            byte[] ReadExternal()
            {
                // (kept as they are: each is read again when it's needed; here only how long it is)
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                byte kind = _r.ReadByte();
                w.Write(kind);
                switch (kind)
                {
                    case 1: Text(w, Text(_r)); break;
                    case 2:
                    {
                        int t = _r.ReadInt32();
                        var type = TypeAt(t);
                        if (!type.IsPrimitive && !type.IsEnum)
                            throw new DiskException("a value of " + type);
                        w.Write(t);
                        w.Write(_r.ReadBytes(Size(type)));
                        break;
                    }
                    case 3: w.Write(_r.ReadInt32()); break;
                    case 4:
                    {
                        w.Write(_r.ReadInt32());
                        int n = Count(10_000, "calls");
                        w.Write(n);
                        for (int i = 0; i < n; i++)
                        {
                            w.Write(_r.ReadInt32());
                            w.Write(_r.ReadInt32());
                            w.Write(_r.ReadInt32());
                        }
                        break;
                    }
                    case 5:
                        w.Write(_r.ReadInt32());
                        w.Write(_r.ReadInt32());
                        w.Write(_r.ReadByte());
                        Text(w, Text(_r));
                        break;
                    case 6:
                    {
                        int n = Count(8, "steps");
                        w.Write(n);
                        for (int i = 0; i < n; i++)
                        {
                            w.Write(_r.ReadInt32());
                            Text(w, Text(_r));
                        }
                        break;
                    }
                    case 7:
                        w.Write(_r.ReadBytes(4 + 4 + 1 + 4 + 4 + 4 + 4));
                        break;
                    case 8: Text(w, Text(_r)); break;
                    case 9: Text(w, Text(_r)); break;
                    default: throw new DiskException("a thing of kind " + kind);
                }
                return m.ToArray();
            }

            Rec ReadObject(Dictionary<Type, FieldInfo[]> fields, ref long elements)
            {
                var t = TypeAt(_r.ReadInt32());
                var rec = new Rec { Type = t };
                if (!t.IsArray)
                {
                    if (!fields.TryGetValue(t, out var f))
                        throw new DiskException("an object of a kind no state has: " + t);
                    ReadSlots(rec, SlotsOf(t, f), 0);
                    return rec;
                }
                var plan = PlanOf(t);
                if (!plan.Saved)
                    throw new DiskException("an array no state has: " + t);
                var e = t.GetElementType();
                if (plan.IsPacked)
                {
                    int length = Count(MostElements, "elements");
                    int each = _r.ReadInt32();
                    if (each != plan.Fields.Length)
                        throw new DiskException("made with another version of the game (" + t + ")");
                    elements += length;
                    rec.Lengths = new[] { length };
                    rec.Present = new bool[length];
                    var values = new List<int>();
                    for (int k = 0; k < length; k++)
                        if (rec.Present[k] = _r.ReadBoolean())
                            for (int f = 0; f < each; f++)
                                values.Add(_r.ReadInt32());
                    rec.Packed = values.ToArray();
                    return rec;
                }
                int rank = _r.ReadInt32();
                if (rank != t.GetArrayRank())
                    throw new DiskException("an array of rank " + rank);
                rec.Lengths = new int[rank];
                long total = 1;
                for (int d = 0; d < rank; d++)
                {
                    rec.Lengths[d] = Count(MostElements, "elements");
                    total *= rec.Lengths[d];
                }
                elements += total;
                if (total > MostElements || elements > 4L * MostElements)
                    throw new DiskException("too many elements");
                int n = (int)total;
                if (e.IsPrimitive)
                {
                    rec.Plain = Array.CreateInstance(e, n);
                    var bytes = _r.ReadBytes(Buffer.ByteLength(rec.Plain));
                    if (bytes.Length != Buffer.ByteLength(rec.Plain))
                        throw new EndOfStreamException();
                    Buffer.BlockCopy(bytes, 0, rec.Plain, 0, bytes.Length);
                }
                else if (e.IsEnum || e.IsPointer || e == typeof(IntPtr) || e == typeof(UIntPtr))
                {
                    rec.Values = new object[n];
                    for (int k = 0; k < n; k++)
                        rec.Values[k] = e.IsEnum ? ReadValue(_r, e) : (object)_r.ReadInt64();
                }
                else if (Nullable.GetUnderlyingType(e) is Type inner)
                {
                    rec.Values = new object[n];
                    for (int k = 0; k < n; k++)
                        rec.Values[k] = ReadOptional(_r, inner);
                }
                else if (e.IsValueType)
                {
                    var slots = SlotsOf(e, null);
                    rec.Values = new object[n * slots.Length];
                    rec.Refs = new int[n * slots.Length];
                    for (int k = 0; k < n; k++)
                        ReadSlots(rec, slots, k * slots.Length);
                }
                else
                {
                    rec.Refs = new int[n];
                    for (int k = 0; k < n; k++)
                        rec.Refs[k] = Ref();
                }
                return rec;
            }

            void ReadSlots(Rec rec, Slot[] slots, int at)
            {
                if (rec.Values == null)
                {
                    rec.Values = new object[slots.Length];
                    rec.Refs = new int[slots.Length];
                }
                for (int k = 0; k < slots.Length; k++)
                    if (slots[k].Kind == Leaf.Value)
                        rec.Values[at + k] = ReadValue(_r, slots[k].Type);
                    else if (slots[k].Kind == Leaf.Optional)
                        rec.Values[at + k] = ReadOptional(_r, slots[k].Type);
                    else if (slots[k].Kind == Leaf.Ref)
                        rec.Refs[at + k] = Ref();
            }
        }

        static TypePlan PlanOf(Type t)
        {
            if (!_plans.TryGetValue(t, out var plan))
                _plans[t] = plan = TypePlan.Create(t, _policy);
            return plan;
        }

        // ---- Loading: pairing, making, filling ----

        /// <summary>Puts the file's state into the game (in the same place as the file: the same stage or menu, loaded).
        /// What couldn't be named in the file stays as it is in the game.</summary>
        public static void Load(FromDisk d, Action<string> log) => Alone(() => new Loader(d, log).Run());

        internal static readonly object Keep = new object(); // (a value the file has no way to name: the game's own stays)

        sealed class Loader
        {
            readonly FromDisk _d;
            readonly Action<string> _log;
            readonly object[] _target;
            readonly bool[] _made;
            readonly HashSet<object> _taken = new HashSet<object>(ByReference.Comparer);
            readonly Queue<int> _queue = new Queue<int>();
            readonly object[] _external;
            readonly bool[] _externalDone;
            List<Content> _live;

            public Loader(FromDisk d, Action<string> log)
            {
                _d = d;
                _log = log;
                _target = new object[d.Objects.Length];
                _made = new bool[d.Objects.Length];
                _external = new object[d.Externals.Length];
                _externalDone = new bool[d.Externals.Length];
            }

            public void Run()
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (_statics == null)
                    _statics = _policy.Statics().ToArray();
                var managers = Content.Managers();
                managers.Add(ContextManager.Singleton.GlobalContentManager);
                if (managers.Count != _d.Contents.Length)
                    throw new DiskException($"the game isn't where the save was ({managers.Count} places loaded, the save has {_d.Contents.Length})");
                _live = managers.ConvertAll(m => new Content(m));
                // What the save had loaded that the game hasn't yet
                for (int slot = 0; slot < _live.Count; slot++)
                    _live[slot].LoadMissing(_d.Contents[slot], _d, _log);
                _live = managers.ConvertAll(m => new Content(m));
                long found = watch.ElapsedMilliseconds;
                Pair();
                long paired = watch.ElapsedMilliseconds;
                int made = 0;
                for (int i = 0; i < _target.Length; i++)
                    if (_target[i] == null)
                    {
                        _target[i] = Make(_d.Objects[i]);
                        _made[i] = true;
                        made++;
                    }
                var sound = _d.Sound.Voices(Resolve);
                sound.RestoreEffects();
                for (int i = 0; i < _target.Length; i++)
                    Fill(i);
                int rehashed = 0;
                for (int i = 0; i < _target.Length; i++)
                    if (Rehash(_target[i]))
                        rehashed++;
                foreach (var (f, v) in _d.Statics)
                    if (!f.IsInitOnly && Resolve(v) is var value && value != Keep)
                        f.SetValue(null, value);
                for (int slot = 0; slot < _live.Count; slot++)
                    _live[slot].Put(_d.Contents[slot], Resolve);
                if (Resolve(_d.DeviceReset) is var reset && reset != Keep)
                    _deviceReset(Device) = (EventHandler<EventArgs>)reset;
                if (_d.Window != Window)
                    foreach (var r in _deviceReset(Device)?.GetInvocationList() ?? new Delegate[0])
                        if (r.Target is Paris.Engine.Scene.Scene2d)
                            ((EventHandler<EventArgs>)r)(Device, EventArgs.Empty);
                sound.RestoreMusic();
                _log($"disk: {_target.Length} objects, {_target.Length - made} paired with the game's, {made} made; {rehashed} tables sorted again; " +
                     $"loaded what was missing in {found} ms, paired in {paired - found} ms, all in {watch.ElapsedMilliseconds} ms");
            }

            // ---- Pairing: from where it all starts, each of the file's objects with the game's object in the same place ----

            void Pair()
            {
                var live = _statics.ToDictionary(f => f, f => f.GetValue(null));
                foreach (var (f, v) in _d.Statics)
                    Match(v, live[f]);
                var contexts = Content.Contexts();
                for (int i = 0; i < Math.Min(contexts.Count, _d.Contexts.Length); i++)
                    Match(_d.Contexts[i], contexts[i]);
                for (int slot = 0; slot < _live.Count; slot++)
                    foreach (var (key, obj, which) in _live[slot].Assets())
                        if (_d.Contents[slot].Find(key, which) is int r)
                            Match(r, obj);
                while (_queue.Count > 0)
                    Follow(_queue.Dequeue());
            }

            void Match(int r, object live)
            {
                if (r <= 0 || live == null || _target[r - 1] != null || _taken.Contains(live))
                    return;
                var rec = _d.Objects[r - 1];
                if (live.GetType() != rec.Type)
                    return;
                if (live is Array a && !SameShape(a, rec))
                    return;
                _target[r - 1] = live;
                _taken.Add(live);
                _queue.Enqueue(r - 1);
            }

            static bool SameShape(Array a, Rec rec)
            {
                if (a.Rank != rec.Lengths.Length)
                    return false;
                for (int d = 0; d < a.Rank; d++)
                    if (a.GetLength(d) != rec.Lengths[d])
                        return false;
                return true;
            }

            void Follow(int i)
            {
                var rec = _d.Objects[i];
                var live = _target[i];
                if (!rec.Type.IsArray)
                {
                    var slots = SlotsOf(rec.Type, PlanOf(rec.Type).Fields);
                    for (int k = 0; k < slots.Length; k++)
                        if (slots[k].Kind == Leaf.Ref && rec.Refs[k] > 0 && _target[rec.Refs[k] - 1] == null)
                            Match(rec.Refs[k], Get(live, slots[k]));
                    return;
                }
                if (rec.Refs == null)
                    return;
                var array = (Array)live;
                var e = rec.Type.GetElementType();
                if (!e.IsValueType)
                {
                    if (array is object[] refs)
                        for (int k = 0; k < refs.Length; k++)
                            Match(rec.Refs[k], refs[k]);
                    else
                    {
                        int k = 0;
                        foreach (var x in array)
                            Match(rec.Refs[k++], x);
                    }
                    return;
                }
                var es = SlotsOf(e, null);
                int at = 0;
                foreach (var x in array)
                {
                    for (int k = 0; k < es.Length; k++)
                        if (es[k].Kind == Leaf.Ref && rec.Refs[at + k] > 0)
                            Match(rec.Refs[at + k], Get(x, es[k]));
                    at += es.Length;
                }
            }

            // ---- Making the ones the game doesn't have ----

            static object Make(Rec rec)
            {
                var t = rec.Type;
                if (t.IsArray)
                    return rec.Lengths.Length == 1 && t == t.GetElementType().MakeArrayType()
                        ? Array.CreateInstance(t.GetElementType(), rec.Lengths[0])
                        : Array.CreateInstance(t.GetElementType(), rec.Lengths);
                if (t.IsAbstract || t.IsInterface || typeof(Delegate).IsAssignableFrom(t) || t == typeof(string))
                    throw new DiskException("an object of a kind that can't be made: " + t);
                var o = FormatterServices.GetUninitializedObject(t);
                GC.SuppressFinalize(o); // (it has nothing of its own to clean up: what it holds is the game's)
                return o;
            }

            // ---- Filling ----

            internal object Target(int i) => _target[i];

            internal object Resolve(int r)
            {
                if (r == 0)
                    return null;
                if (r > 0)
                    return _target[r - 1];
                return External(-r - 1);
            }

            void Fill(int i)
            {
                var rec = _d.Objects[i];
                var o = _target[i];
                bool made = _made[i];
                var t = rec.Type;
                if (!t.IsArray)
                {
                    var slots = SlotsOf(t, PlanOf(t).Fields);
                    SetSlots(o, slots, rec, 0, made);
                    return;
                }
                var array = (Array)o;
                var e = t.GetElementType();
                if (rec.Present != null)
                {
                    var fields = PlanOf(t).Fields;
                    int at = 0;
                    for (int k = 0; k < rec.Present.Length; k++)
                    {
                        if (!rec.Present[k])
                        {
                            array.SetValue(null, k);
                            continue;
                        }
                        var x = array.GetValue(k) ?? Make(new Rec { Type = e });
                        foreach (var f in fields)
                        {
                            var ft = f.FieldType.IsEnum ? Enum.GetUnderlyingType(f.FieldType) : f.FieldType;
                            int v = rec.Packed[at++];
                            object value = ft == typeof(bool) ? (object)(v != 0) : Convert.ChangeType(ft == typeof(uint) ? (object)(uint)v : v, ft);
                            f.SetValue(x, f.FieldType.IsEnum ? Enum.ToObject(f.FieldType, value) : value);
                        }
                        array.SetValue(x, k);
                    }
                    return;
                }
                if (rec.Plain != null)
                {
                    Buffer.BlockCopy(rec.Plain, 0, array, 0, Buffer.ByteLength(rec.Plain));
                    return;
                }
                int n = rec.Lengths.Aggregate(1, (a, b) => a * b);
                var index = new int[rec.Lengths.Length];
                if (rec.Refs == null)
                {
                    if (e.IsEnum || Nullable.GetUnderlyingType(e) != null)
                        for (int k = 0; k < n; k++)
                            array.SetValue(rec.Values[k], At(k, rec.Lengths, index));
                    return;
                }
                if (!e.IsValueType)
                {
                    if (array is object[] refs)
                    {
                        for (int k = 0; k < n; k++)
                            if (Resolve(rec.Refs[k]) is var v && v != Keep)
                                refs[k] = v;
                            else if (made)
                                refs[k] = null;
                        return;
                    }
                    for (int k = 0; k < n; k++)
                    {
                        var v = Resolve(rec.Refs[k]);
                        if (v != Keep)
                            array.SetValue(v, At(k, rec.Lengths, index));
                    }
                    return;
                }
                var es = SlotsOf(e, null);
                for (int k = 0; k < n; k++)
                {
                    var at = At(k, rec.Lengths, index);
                    var box = made ? Activator.CreateInstance(e) : array.GetValue(at);
                    SetSlots(box, es, rec, k * es.Length, made);
                    array.SetValue(box, at);
                }
            }

            static int[] At(int k, int[] lengths, int[] index)
            {
                for (int d = lengths.Length - 1; d >= 0; d--)
                {
                    index[d] = k % lengths[d];
                    k /= lengths[d];
                }
                return index;
            }

            // The slots into an object: a struct field is taken out whole, filled, and put back
            void SetSlots(object o, Slot[] slots, Rec rec, int at, bool made)
            {
                int k = 0;
                while (k < slots.Length)
                {
                    var top = slots[k].Chain[0];
                    if (slots[k].Chain.Length == 1)
                    {
                        Set(o, top, slots[k], rec, at + k, made);
                        k++;
                        continue;
                    }
                    var box = made ? Activator.CreateInstance(top.FieldType) : top.GetValue(o);
                    int end = k;
                    while (end < slots.Length && slots[end].Chain[0] == top)
                        end++;
                    SetInside(box, slots, k, end, 1, rec, at, made);
                    top.SetValue(o, box);
                    k = end;
                }
            }

            void SetInside(object box, Slot[] slots, int from, int to, int depth, Rec rec, int at, bool made)
            {
                int k = from;
                while (k < to)
                {
                    var f = slots[k].Chain[depth];
                    if (slots[k].Chain.Length == depth + 1)
                    {
                        Set(box, f, slots[k], rec, at + k, made);
                        k++;
                        continue;
                    }
                    var inner = made ? Activator.CreateInstance(f.FieldType) : f.GetValue(box);
                    int end = k;
                    while (end < to && slots[end].Chain[depth] == f)
                        end++;
                    SetInside(inner, slots, k, end, depth + 1, rec, at, made);
                    f.SetValue(box, inner);
                    k = end;
                }
            }

            void Set(object o, FieldInfo f, Slot s, Rec rec, int k, bool made)
            {
                if (s.Kind == Leaf.Native)
                    return; // (the game's own, or nothing in a new one)
                if (s.Kind == Leaf.Value || s.Kind == Leaf.Optional)
                {
                    f.SetValue(o, rec.Values[k]);
                    return;
                }
                var v = Resolve(rec.Refs[k]);
                if (v == Keep)
                {
                    if (!made)
                        return;
                    v = null;
                }
                if (v != null && !f.FieldType.IsInstanceOfType(v))
                    throw new DiskException($"a {v.GetType()} where {f.DeclaringType}.{f.Name} has a {f.FieldType}");
                f.SetValue(o, v);
            }

            // ---- Tables kept by the objects' identities: those are different in another run, so they're filed again ----

            static bool Rehash(object o)
            {
                if (o == null)
                    return false;
                var t = o.GetType();
                if (!t.IsGenericType || t.Assembly != typeof(object).Assembly && t.Assembly != typeof(HashSet<>).Assembly)
                    return false;
                var d = t.GetGenericTypeDefinition();
                if (d == typeof(Dictionary<,>))
                    return Refile(o, t, "buckets", "entries", "count", "comparer", "hashCode", "next", "key");
                if (d == typeof(HashSet<>))
                    return Refile(o, t, "m_buckets", "m_slots", "m_lastIndex", "m_comparer", "hashCode", "next", "value");
                return false;
            }

            static bool Refile(object o, Type t, string bucketsName, string entriesName, string countName, string comparerName, string hashName, string nextName, string keyName)
            {
                const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var buckets = (int[])t.GetField(bucketsName, any).GetValue(o);
                var entries = (Array)t.GetField(entriesName, any).GetValue(o);
                if (buckets == null || entries == null)
                    return false;
                int count = (int)t.GetField(countName, any).GetValue(o);
                var comparer = t.GetField(comparerName, any).GetValue(o);
                var e = entries.GetType().GetElementType();
                FieldInfo hash = e.GetField(hashName, any), next = e.GetField(nextName, any), key = e.GetField(keyName, any);
                var getHash = comparer.GetType().GetMethod("GetHashCode", new[] { key.FieldType }) ??
                              typeof(IEqualityComparer<>).MakeGenericType(key.FieldType).GetMethod("GetHashCode");
                bool changed = false;
                var fresh = new int[buckets.Length];
                for (int b = 0; b < fresh.Length; b++)
                    fresh[b] = -1;
                for (int i = 0; i < Math.Min(count, entries.Length); i++)
                {
                    var entry = entries.GetValue(i);
                    int h = (int)hash.GetValue(entry);
                    if (h < 0)
                        continue; // (a free one)
                    int now = (int)getHash.Invoke(comparer, new[] { key.GetValue(entry) }) & 0x7FFFFFFF;
                    changed |= now != h;
                    int bucket = now % fresh.Length;
                    hash.SetValue(entry, now);
                    next.SetValue(entry, fresh[bucket]);
                    fresh[bucket] = i;
                    entries.SetValue(entry, i);
                }
                // (HashSet's buckets hold an index + 1)
                if (bucketsName == "m_buckets")
                    for (int b = 0; b < fresh.Length; b++)
                        fresh[b] = fresh[b] + 1;
                Array.Copy(fresh, buckets, fresh.Length);
                return changed;
            }

            // ---- What the file points to ----

            object External(int e)
            {
                if (_externalDone[e])
                    return _external[e];
                _externalDone[e] = true;
                var r = new BinaryReader(new MemoryStream(_d.Externals[e]));
                object v;
                switch (r.ReadByte())
                {
                    case 1: v = Text(r); break;
                    case 2:
                    {
                        var t = _d.Types[r.ReadInt32()];
                        v = ReadValue(r, t);
                        break;
                    }
                    case 3:
                    {
                        var t = _d.Types[r.ReadInt32()];
                        v = _policy.Known(t.Assembly) ? t : throw new DiskException("a type from elsewhere: " + t);
                        break;
                    }
                    case 4: v = MakeDelegate(r); break;
                    case 5:
                    {
                        var t = _d.Types[r.ReadInt32()];
                        int slot = r.ReadInt32();
                        byte which = r.ReadByte();
                        string key = Text(r);
                        v = slot >= 0 && slot < _live.Count ? _live[slot].Asset(key, which) : null;
                        if (v == null || !t.IsInstanceOfType(v))
                        {
                            _log($"disk: {key} isn't loaded");
                            v = Keep;
                        }
                        break;
                    }
                    case 6:
                    {
                        int n = r.ReadInt32();
                        object at = null;
                        v = Keep;
                        for (int i = 0; i < n; i++)
                        {
                            var t = _d.Types[r.ReadInt32()];
                            string name = Text(r);
                            var f = t.GetField(name ?? "", (i == 0 ? BindingFlags.Static : BindingFlags.Instance) | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                            if (f == null || !_policy.Game(t.Assembly) && i == 0 || i > 0 && (at == null || !t.IsInstanceOfType(at)))
                            {
                                at = null;
                                break;
                            }
                            at = f.GetValue(at);
                        }
                        if (at != null)
                            v = at;
                        break;
                    }
                    case 7:
                    {
                        int w = r.ReadInt32(), h = r.ReadInt32();
                        bool mip = r.ReadBoolean();
                        int format = r.ReadInt32(), depth = r.ReadInt32(), samples = r.ReadInt32(), usage = r.ReadInt32();
                        if (w < 1 || h < 1 || w > 8192 || h > 8192 || samples < 0 || samples > 16 || !Enum.IsDefined(typeof(SurfaceFormat), format) ||
                            !Enum.IsDefined(typeof(DepthFormat), depth) || !Enum.IsDefined(typeof(RenderTargetUsage), usage))
                            throw new DiskException("a picture that can't be");
                        v = new RenderTarget2D(Device, w, h, mip, (SurfaceFormat)format, (DepthFormat)depth, samples, (RenderTargetUsage)usage);
                        break;
                    }
                    case 9:
                        v = Comparers.TryGetValue(Text(r) ?? "", out var comparer) ? comparer : throw new DiskException("a comparer that isn't one");
                        break;
                    default: v = Keep; break; // (8: something of this run only)
                }
                return _external[e] = v;
            }

            object MakeDelegate(BinaryReader r)
            {
                var type = _d.Types[r.ReadInt32()];
                if (!typeof(Delegate).IsAssignableFrom(type) || type.IsAbstract)
                    throw new DiskException("a call of a kind that isn't one: " + type);
                int n = r.ReadInt32();
                Delegate all = null;
                for (int i = 0; i < n; i++)
                {
                    var declaring = _d.Types[r.ReadInt32()];
                    int token = r.ReadInt32();
                    int target = r.ReadInt32();
                    var method = Calls.Find(declaring, token, _policy);
                    if (method == null)
                    {
                        _log($"disk: a call to {declaring}, method {token:X8}, isn't one the game makes: left out");
                        continue;
                    }
                    var to = Resolve(target);
                    if (to == Keep)
                        return Keep;
                    Delegate one;
                    try
                    {
                        one = method.IsStatic && to == null ? Delegate.CreateDelegate(type, method) : Delegate.CreateDelegate(type, to, method);
                    }
                    catch (ArgumentException) { throw new DiskException("a call that can't be: " + method); }
                    all = Delegate.Combine(all, one);
                }
                return all;
            }
        }

        // ---- The code a saved call may go to: only the game's methods the game itself makes calls to ----

        static class Calls
        {
            static HashSet<(Module, int)> _targets;

            public static MethodInfo Find(Type declaring, int token, Policy policy)
            {
                if (!policy.Game(declaring.Assembly))
                    return null;
                if (_targets == null)
                    _targets = Scan(policy);
                var method = declaring.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.MetadataToken == token);
                return method != null && Pointed(method) ? method : null;
            }

            static bool Has(MethodInfo m) => m != null && _targets.Contains((m.Module, m.MetadataToken));

            // (the game points to a virtual method where it's declared; a call to it goes to the object's own override)
            static bool Pointed(MethodInfo m)
            {
                if (Has(m))
                    return true;
                if (!m.IsVirtual)
                    return false;
                var parameters = m.GetParameters().Select(p => p.ParameterType).ToArray();
                for (var t = m.DeclaringType.BaseType; t != null; t = t.BaseType)
                    if (Has(t.GetMethod(m.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, parameters, null)))
                        return true;
                return Has(m.GetBaseDefinition());
            }

            static readonly Dictionary<short, System.Reflection.Emit.OpCode> _codes =
                typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Select(f => (System.Reflection.Emit.OpCode)f.GetValue(null)).GroupBy(c => c.Value).ToDictionary(g => g.Key, g => g.First());

            // Every ldftn and ldvirtftn in the game's code: the methods it makes calls to
            static HashSet<(Module, int)> Scan(Policy policy)
            {
                var found = new HashSet<(Module, int)>();
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && policy.Game(x)))
                {
                    Type[] types;
                    try { types = a.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    foreach (var t in types)
                        foreach (var m in t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)))
                        {
                            byte[] il;
                            try { il = m.GetMethodBody()?.GetILAsByteArray(); }
                            catch (Exception) { continue; }
                            if (il == null)
                                continue;
                            for (int i = 0; i < il.Length;)
                            {
                                short value = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                                i += il[i] == 0xFE ? 2 : 1;
                                if (!_codes.TryGetValue(value, out var code))
                                    break;
                                if ((code == System.Reflection.Emit.OpCodes.Ldftn || code == System.Reflection.Emit.OpCodes.Ldvirtftn) && i + 4 <= il.Length)
                                {
                                    int token = BitConverter.ToInt32(il, i);
                                    try
                                    {
                                        var target = m.Module.ResolveMethod(token, t.IsGenericType ? t.GetGenericArguments() : null,
                                            m.IsGenericMethod ? m.GetGenericArguments() : null);
                                        found.Add((target.Module, target.MetadataToken));
                                    }
                                    catch (Exception) { }
                                }
                                i += Operand(code, il, i);
                            }
                        }
                }
                return found;
            }

            static int Operand(System.Reflection.Emit.OpCode code, byte[] il, int at)
            {
                switch (code.OperandType)
                {
                    case System.Reflection.Emit.OperandType.InlineNone: return 0;
                    case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                    case System.Reflection.Emit.OperandType.ShortInlineI:
                    case System.Reflection.Emit.OperandType.ShortInlineVar: return 1;
                    case System.Reflection.Emit.OperandType.InlineVar: return 2;
                    case System.Reflection.Emit.OperandType.InlineI8:
                    case System.Reflection.Emit.OperandType.InlineR: return 8;
                    case System.Reflection.Emit.OperandType.InlineSwitch: return at + 4 <= il.Length ? 4 + 4 * BitConverter.ToInt32(il, at) : il.Length;
                    default: return 4;
                }
            }
        }
    }

    // ---- What was loaded, in a file ----

    sealed partial class Content
    {
        // (looked up when first used: the other part of this class sets up the type they're from, in an order C# doesn't fix)
        static FieldInfo _name, _time, _children, _parent;
        static FieldInfo _itemName => _name ?? (_name = AccessTools.Field(_itemType, "Name"));
        static FieldInfo _itemTime => _time ?? (_time = AccessTools.Field(_itemType, "Time"));
        static FieldInfo _itemChildren => _children ?? (_children = AccessTools.Field(_itemType, "Children"));
        static FieldInfo _itemParent => _parent ?? (_parent = AccessTools.Field(_itemType, "Parent"));

        /// <summary>Everything it had loaded, by name: (name, object, 0 the game's way or 1 XNA's).</summary>
        public IEnumerable<(string key, object obj, byte which)> Assets()
        {
            foreach (var i in _loaded)
                yield return ((string)i.Key, _itemObject.GetValue(i.Value), 0);
            foreach (var a in _xna)
                yield return (a.Key, a.Value, 1);
        }

        public object Asset(string key, byte which)
        {
            if (key == null)
                return null;
            if (which == 0)
                return _loaded.Where(i => (string)i.Key == key).Select(i => _itemObject.GetValue(i.Value)).FirstOrDefault();
            return _xna.Where(a => a.Key == key).Select(a => a.Value).FirstOrDefault();
        }

        public void Write(BinaryWriter w, Func<object, int> reference)
        {
            w.Write(_loaded.Count);
            foreach (var i in _loaded)
            {
                Savestate_Text(w, (string)i.Key);
                Savestate_Text(w, (string)_itemName.GetValue(i.Value));
                w.Write(reference(_itemObject.GetValue(i.Value)));
                w.Write((double)_itemTime.GetValue(i.Value));
            }
            w.Write(_loading.Length);
            foreach (var l in _loading)
                w.Write(_loaded.FindIndex(i => ReferenceEquals(i.Value, l)));
            w.Write(_xna.Length);
            foreach (var a in _xna)
            {
                Savestate_Text(w, a.Key);
                w.Write(reference(a.Value));
            }
            w.Write(_owned.Length);
            foreach (var o in _owned)
                w.Write(reference(o));
            w.Write(_wasDisposed);
        }

        static void Savestate_Text(BinaryWriter w, string s)
        {
            if (s == null)
            {
                w.Write(-1);
                return;
            }
            w.Write(s.Length);
            w.Write(System.Text.Encoding.Unicode.GetBytes(s));
        }

        static string Savestate_Text(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < -1 || n > 4096)
                throw new DiskException("a name " + n + " long");
            return n < 0 ? null : System.Text.Encoding.Unicode.GetString(r.ReadBytes(n * 2));
        }

        /// <summary>A content manager's part of a file.</summary>
        public sealed class Saved
        {
            public (string key, string name, int obj, double time)[] Items;
            public int[] Loading;
            public (string key, int obj)[] Xna;
            public int[] Owned;
            public bool Disposed;

            public int? Find(string key, byte which)
            {
                if (which == 0)
                {
                    foreach (var i in Items)
                        if (i.key == key)
                            return i.obj;
                }
                else
                    foreach (var a in Xna)
                        if (a.key == key)
                            return a.obj;
                return null;
            }

            public static Saved Read(BinaryReader r, Func<int> reference, Func<int, Type> type)
            {
                var s = new Saved();
                int n = Count(r, 1_000_000);
                s.Items = new (string, string, int, double)[n];
                for (int i = 0; i < n; i++)
                    s.Items[i] = (Savestate_Text(r), Savestate_Text(r), reference(), r.ReadDouble());
                n = Count(r, 1_000_000);
                s.Loading = new int[n];
                for (int i = 0; i < n; i++)
                    s.Loading[i] = r.ReadInt32();
                n = Count(r, 1_000_000);
                s.Xna = new (string, int)[n];
                for (int i = 0; i < n; i++)
                    s.Xna[i] = (Savestate_Text(r), reference());
                n = Count(r, 1_000_000);
                s.Owned = new int[n];
                for (int i = 0; i < n; i++)
                    s.Owned[i] = reference();
                s.Disposed = r.ReadBoolean();
                return s;
            }

            static int Count(BinaryReader r, int most)
            {
                int n = r.ReadInt32();
                if (n < 0 || n > most)
                    throw new DiskException(n + " things loaded");
                return n;
            }
        }

        // A name of a file in the game's content folder, nowhere else
        static bool Inside(string key) =>
            !string.IsNullOrEmpty(key) && key.Length < 260 && !Path.IsPathRooted(key) && key.IndexOf(':') < 0 &&
            !key.Replace('/', '\\').Split('\\').Any(part => part == "..");

        static readonly MethodInfo _load = typeof(ParisContentManager).GetMethods().First(m => m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);

        /// <summary>What the file had loaded here that isn't: loaded now, as the game loads it.</summary>
        public void LoadMissing(Saved s, Savestate.FromDisk d, Action<string> log)
        {
            var have = new HashSet<string>(_loaded.Select(i => (string)i.Key));
            foreach (var i in s.Items)
            {
                if (i.key == null || have.Contains(i.key) || i.obj <= 0 || i.key.EndsWith("reloadable", StringComparison.Ordinal))
                    continue;
                var t = d.Objects[i.obj - 1].Type;
                if (!Inside(i.key))
                    throw new DiskException("a file from outside the game's folder: " + i.key);
                try
                {
                    _load.MakeGenericMethod(t).Invoke(_manager, new object[] { i.key });
                }
                catch (Exception e) { log($"disk: {i.key} couldn't be loaded: {(e.InnerException ?? e).Message}"); }
            }
        }

        /// <summary>Loaded is what the file had loaded (as Restore does with a state).</summary>
        public void Put(Saved s, Func<int, object> resolve)
        {
            var items = (IDictionary)_items.GetValue(_manager);
            var live = new Dictionary<string, object>();
            foreach (DictionaryEntry e in items)
                live[(string)e.Key] = e.Value;
            var keep = new List<object>(); // (the items, in the file's order)
            var then = new HashSet<string>();
            foreach (var i in s.Items)
            {
                if (i.key == null)
                {
                    keep.Add(null);
                    continue;
                }
                then.Add(i.key);
                var obj = resolve(i.obj);
                if (!live.TryGetValue(i.key, out var item))
                {
                    item = FormatterServices.GetUninitializedObject(_itemType);
                    _itemName.SetValue(item, i.name);
                    _itemChildren.SetValue(item, new List<WeakReference>());
                    _itemParent.SetValue(item, new WeakReference(null));
                    _itemTime.SetValue(item, i.time);
                    items[i.key] = item;
                }
                if (obj != null && !ReferenceEquals(obj, Savestate.Keep))
                    _itemObject.SetValue(item, obj);
                keep.Add(item);
            }
            foreach (var key in live.Keys.Where(k => !then.Contains(k)).ToList())
                if (!Unchanging(_itemObject.GetValue(live[key])))
                    items.Remove(key);
            var stack = (IList)_stack.GetValue(_manager);
            stack.Clear();
            foreach (int l in s.Loading)
                if (l >= 0 && l < keep.Count && keep[l] != null)
                    stack.Add(keep[l]);
            var assets = (Dictionary<string, object>)_assets.GetValue(_manager);
            foreach (var a in assets.Where(a => !Unchanging(a.Value)).ToList())
                assets.Remove(a.Key);
            foreach (var a in s.Xna)
                if (a.key != null && resolve(a.obj) is object v && !ReferenceEquals(v, Savestate.Keep))
                    assets[a.key] = v;
            var owned = (List<IDisposable>)_disposables.GetValue(_manager);
            var have = new HashSet<object>(owned, ByReference.Comparer);
            foreach (int o in s.Owned)
                if (resolve(o) is IDisposable d && !have.Contains(d))
                    owned.Add(d);
            _disposed.SetValue(_manager, s.Disposed);
        }
    }

    // ---- What was playing, in a file ----

    sealed partial class Sound
    {
        Sound(List<Voice> voices, float sfx, float vo, Song music, Song preload)
        {
            Keep(voices);
            _sfxVolume = sfx;
            _voVolume = vo;
            _music = music;
            _preload = preload;
        }

        /// <summary>Which of the game's sounds each voice belongs to, and which of its voices it is (now).</summary>
        public static Dictionary<object, (object sfx, int k)> Owners()
        {
            var owner = new Dictionary<object, (object sfx, int k)>(ByReference.Comparer);
            var am = AudioManager.Singleton;
            foreach (var list in new[] { _base(am), _extra(am), _sounds(am) })
                foreach (var s in list)
                    if (s != null && _instances.GetValue(s) is SoundEffectInstance[] all)
                        for (int k = 0; k < all.Length; k++)
                            if (all[k] != null && !owner.ContainsKey(all[k]))
                                owner[all[k]] = (s, k);
            return owner;
        }

        /// <summary>Each voice by the game's sound it belongs to and which of its voices it is.</summary>
        public void Write(BinaryWriter w, Func<object, int> reference, Dictionary<object, int> objects, Dictionary<object, (object sfx, int k)> owner)
        {
            var voices = _voices.SelectMany(r => r).Where(v => owner.ContainsKey(v.Instance) && objects.ContainsKey(owner[v.Instance].sfx)).ToList();
            w.Write(voices.Count);
            foreach (var v in voices)
            {
                w.Write(reference(owner[v.Instance].sfx));
                w.Write(owner[v.Instance].k);
                w.Write((int)v.State);
                w.Write(v.Volume);
                w.Write(v.Pitch);
                w.Write(v.Played);
            }
            w.Write(_sfxVolume);
            w.Write(_voVolume);
            Song.Write(w, _music);
            Song.Write(w, _preload);
        }

        public sealed class Saved
        {
            public (int sfx, int k, SoundState state, float volume, float pitch, ulong played)[] Voices_;
            public float Sfx, Vo;
            Song Music, Preload;

            public static Saved Read(BinaryReader r, Func<int> reference, Func<int, Type> type)
            {
                var s = new Saved();
                int n = r.ReadInt32();
                if (n < 0 || n > 1_000_000)
                    throw new DiskException(n + " voices");
                s.Voices_ = new (int, int, SoundState, float, float, ulong)[n];
                for (int i = 0; i < n; i++)
                {
                    int sfx = reference(), k = r.ReadInt32(), state = r.ReadInt32();
                    if (!Enum.IsDefined(typeof(SoundState), state))
                        throw new DiskException("a voice that can't be");
                    s.Voices_[i] = (sfx, k, (SoundState)state, r.ReadSingle(), r.ReadSingle(), r.ReadUInt64());
                }
                s.Sfx = r.ReadSingle();
                s.Vo = r.ReadSingle();
                s.Music = Song.Read(r, type);
                s.Preload = Song.Read(r, type);
                return s;
            }

            /// <summary>The voices of the game's sounds now (once the file's sounds are paired with them).</summary>
            internal Sound Voices(Func<int, object> resolve)
            {
                var voices = new List<Voice>();
                foreach (var v in Voices_)
                    if (resolve(v.sfx) is SFX s && _instances.GetValue(s) is SoundEffectInstance[] all && v.k >= 0 && v.k < all.Length && all[v.k] != null)
                        voices.Add(new Voice { Instance = all[v.k], State = v.state, Volume = v.volume, Pitch = v.pitch, Played = v.played });
                return new Sound(voices, Sfx, Vo, Music, Preload);
            }
        }

        sealed partial class Song
        {
            public static void Write(BinaryWriter w, Song s)
            {
                w.Write(s != null);
                if (s == null)
                    return;
                Text(w, s._main);
                Text(w, s._intro);
                w.Write(s._looped);
                w.Write(s._started);
                w.Write(s._paused);
                w.Write(s._stream);
                w.Write(s._at);
                w.Write(s._volume);
                w.Write(s._values.Length);
                for (int i = 0; i < s._values.Length; i++)
                {
                    var t = _copied[i].FieldType;
                    w.Write(s._values[i] != null);
                    if (s._values[i] != null)
                        WriteRaw(w, t.IsEnum ? Enum.GetUnderlyingType(t) : t, s._values[i]);
                }
            }

            public static Song Read(BinaryReader r, Func<int, Type> type)
            {
                if (!r.ReadBoolean())
                    return null;
                var s = new Song { _main = Text(r), _intro = Text(r), _looped = r.ReadBoolean(), _started = r.ReadBoolean(), _paused = r.ReadBoolean(),
                                   _stream = r.ReadInt32(), _at = r.ReadInt64(), _volume = r.ReadSingle() };
                if (!Music(s._main) || s._intro != null && s._intro != "" && !Music(s._intro))
                    throw new DiskException("music from outside the game's folder");
                int n = r.ReadInt32();
                if (n != _copied.Length)
                    throw new DiskException("made by another version of TMNT Speed Tools");
                s._values = new object[n];
                for (int i = 0; i < n; i++)
                    if (r.ReadBoolean())
                    {
                        var t = _copied[i].FieldType;
                        var v = ReadRaw(r, t.IsEnum ? Enum.GetUnderlyingType(t) : t);
                        s._values[i] = t.IsEnum ? Enum.ToObject(t, v) : v;
                    }
                return s;
            }

            // (music is the game's own files)
            static bool Music(string path)
            {
                if (string.IsNullOrEmpty(path) || path.Length > 260)
                    return false;
                try
                {
                    string game = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\') + "\\";
                    return Path.GetFullPath(Path.Combine(game, path)).StartsWith(game, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception) { return false; }
            }

            static void Text(BinaryWriter w, string s)
            {
                w.Write(s != null);
                if (s != null)
                    w.Write(s);
            }

            static string Text(BinaryReader r)
            {
                if (!r.ReadBoolean())
                    return null;
                var s = r.ReadString();
                return s.Length <= 1024 ? s : throw new DiskException("a name too long");
            }

            static void WriteRaw(BinaryWriter w, Type t, object v)
            {
                switch (Type.GetTypeCode(t))
                {
                    case TypeCode.Boolean: w.Write((bool)v); break;
                    case TypeCode.Int32: w.Write(Convert.ToInt32(v)); break;
                    case TypeCode.Int64: w.Write(Convert.ToInt64(v)); break;
                    case TypeCode.Single: w.Write((float)v); break;
                    case TypeCode.Double: w.Write((double)v); break;
                    default: throw new NotSupportedException("a song's " + t);
                }
            }

            static object ReadRaw(BinaryReader r, Type t)
            {
                switch (Type.GetTypeCode(t))
                {
                    case TypeCode.Boolean: return r.ReadBoolean();
                    case TypeCode.Int32: return r.ReadInt32();
                    case TypeCode.Int64: return r.ReadInt64();
                    case TypeCode.Single: return r.ReadSingle();
                    case TypeCode.Double: return r.ReadDouble();
                    default: throw new DiskException("a song's " + t);
                }
            }
        }
    }
}
