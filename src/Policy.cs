using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace TmntSavestates
{
    /// <summary>What belongs to a savestate: the game's own objects and the .NET collections they're kept in. Not the
    /// machine's side of things (graphics, sound device, files, threads, Steam), which goes on living.</summary>
    class Policy
    {
        public static readonly string[] GameAssemblies = { "TMNT", "ParisEngine", "ParisSerializers" };

        protected virtual bool IsGame(Assembly a) => GameAssemblies.Contains(a.GetName().Name);

        readonly Dictionary<Assembly, int> _kinds = new Dictionary<Assembly, int>(); // 1 the game's, 2 .NET's, 3 FNA, 0 others

        int KindOf(Assembly a)
        {
            lock (_kinds) // (a file's written on another thread)
            {
                if (!_kinds.TryGetValue(a, out int k))
                {
                    string n = a.GetName().Name;
                    k = IsGame(a) ? 1 : n == "mscorlib" || n == "System" || n == "System.Core" ? 2 : n == "FNA" ? 3 : 0;
                    _kinds[a] = k;
                }
                return k;
            }
        }

        /// <summary>The game's, .NET's own three or FNA: the only places a type named in a file can come from.</summary>
        public bool Known(Assembly a) => KindOf(a) != 0;

        /// <summary>The game's (where the code a saved callback may call is).</summary>
        public bool Game(Assembly a) => KindOf(a) == 1;

        // (namespaces inside the game's assemblies that only talk to services)
        static readonly string[] Services = { "Epic.OnlineServices", "Discord", "Steamworks" };

        // (.NET types that aren't data)
        static readonly Type[] SystemIgnored =
        {
            typeof(string), typeof(MemberInfo), typeof(Assembly), typeof(Module), typeof(ParameterInfo), typeof(System.Threading.Thread),
            typeof(System.Threading.Tasks.Task), typeof(System.Threading.WaitHandle), typeof(System.Threading.Timer),
            typeof(System.Threading.CancellationTokenSource), typeof(System.IO.Stream), typeof(System.IO.TextReader), typeof(System.IO.TextWriter),
            typeof(System.IO.BinaryReader), typeof(System.IO.BinaryWriter), typeof(System.Globalization.CultureInfo),
            typeof(System.Globalization.CompareInfo), typeof(System.Globalization.TextInfo), typeof(System.Text.Encoding), typeof(WeakReference),
            typeof(System.Text.RegularExpressions.Regex), typeof(System.Runtime.InteropServices.SafeHandle), typeof(AppDomain),
            typeof(System.Diagnostics.Process), typeof(System.Net.WebClient), typeof(System.Net.WebRequest), typeof(System.Diagnostics.Stopwatch),
            typeof(Attribute), typeof(Exception), typeof(StringComparer), typeof(System.Security.Cryptography.HashAlgorithm),
            typeof(System.ComponentModel.TypeConverter),
        };

        /// <summary>Neither saved nor followed.</summary>
        public virtual bool Ignored(Type t)
        {
            if (t.IsPrimitive || t.IsEnum || t.IsPointer)
                return true;
            foreach (var s in SystemIgnored)
                if (s.IsAssignableFrom(t))
                    return true;
            if (t.IsArray)
            {
                var e = t.GetElementType();
                return !e.IsValueType && e.IsSealed && Ignored(e) && e != typeof(string);
            }
            if (t.IsGenericType && t.Name.StartsWith("ConditionalWeakTable"))
                return true;
            int kind = KindOf(t.Assembly);
            if (kind == 0)
                return true;
            if (kind == 3) // (FNA's: its vectors and the like are inside the objects that have them; the rest is the machine's)
                return !t.IsValueType;
            if (kind == 1 && t.Namespace != null && Services.Any(s => t.Namespace.StartsWith(s, StringComparison.Ordinal)))
                return true;
            return false;
        }

        /// <summary>No field of this type can lead anywhere (it's sealed, and ignored).</summary>
        public bool NeverReferred(Type t) => t.IsSealed && Ignored(t) && !IsResource(t);

        public virtual bool Saves(Type t) => true;
        public virtual bool FieldVisited(FieldInfo f) => true;
        public virtual bool FieldSaved(FieldInfo f) => true;
        public virtual bool IgnoredObject(object o) => false;
        public virtual bool IsResource(Type t) => false;

        /// <summary>A small object of plain numbers, that arrays of are full of: saved with the array.</summary>
        public virtual bool Packed(Type t) => false;

        /// <summary>The static fields everything is reached from.</summary>
        public virtual IEnumerable<FieldInfo> Statics()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && IsGame(x)).OrderBy(x => x.GetName().Name))
                foreach (var t in Types(a))
                {
                    if (t.ContainsGenericParameters || Ignored(t) && !(t.IsAbstract && t.IsSealed) || !StaticsOf(t))
                        continue;
                    foreach (var f in t.GetFields(flags))
                        if (!f.IsLiteral && !f.FieldType.IsPointer && FieldVisited(f))
                            yield return f;
                }
        }

        protected virtual bool StaticsOf(Type t) =>
            t.Namespace == null || !Services.Any(s => t.Namespace.StartsWith(s, StringComparison.Ordinal));

        static IEnumerable<Type> Types(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
        }
    }
}
