using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Paris.Engine.System.Serializer;

namespace TmntSavestates
{
    /// <summary>Settings files: one from outside the game's own folder is read only as the game's settings (numbers, text,
    /// on/off); if it has anything else in it, it isn't read and the game starts with its default settings. The game's own
    /// files are read as they always are.</summary>
    static class Shield
    {
        public static void Install(Harmony h)
        {
            var type = typeof(JsonDotNetSerializer);
            h.Patch(AccessTools.Constructor(type, Type.EmptyTypes) ?? throw new MissingMethodException(type.Name, ".ctor"),
                postfix: new HarmonyMethod(typeof(Shield), nameof(AfterMade)));
            foreach (var read in new[]
                     {
                         AccessTools.Method(type, "Deserialize", new[] { typeof(object).MakeByRefType(), typeof(Stream), typeof(bool) }),
                         AccessTools.Method(type, "Populate", new[] { typeof(object), typeof(Stream) }),
                     })
                h.Patch(read ?? throw new MissingMethodException(type.Name, "Deserialize/Populate"),
                    prefix: new HarmonyMethod(typeof(Shield), nameof(BeforeReading)), finalizer: new HarmonyMethod(typeof(Shield), nameof(AfterReading)));
            // (and what the game loads comes from its own folder, made of its own classes)
            h.Patch(AccessTools.Method(typeof(Paris.Engine.System.Helper.Helpers), "GetType", new[] { typeof(string) }) ?? throw new MissingMethodException("Helpers.GetType"),
                prefix: new HarmonyMethod(typeof(Shield), nameof(OwnClass)));
            h.Patch(AccessTools.Method(typeof(Paris.Engine.ParisContentManager), "GetFilePath") ?? throw new MissingMethodException("ParisContentManager.GetFilePath"),
                postfix: new HarmonyMethod(typeof(Shield), nameof(OwnFile)));
            h.Patch(AccessTools.Method(typeof(Microsoft.Xna.Framework.TitleContainer), "OpenStream") ?? throw new MissingMethodException("TitleContainer.OpenStream"),
                prefix: new HarmonyMethod(typeof(Shield), nameof(OwnTitleFile)));
        }

        static readonly string[] OwnAssemblies = { "TMNT", "Paris", "ParisEngine", "ParisSerializers", "FNA", "mscorlib" };
        static readonly System.Text.RegularExpressions.Regex AssemblyNames = new System.Text.RegularExpressions.Regex(@",\s*([^,\[\]]+?)\s*(?=,|\]|$)");

        // (found here as the game finds it: a name without its assembly's is looked for in the engine's first, as the game's
        // code there would; the game's own method can't be the one to do it once it's been patched)
        static bool OwnClass(string typeName, ref Type __result)
        {
            if (typeName == null)
                return true;
            foreach (System.Text.RegularExpressions.Match m in AssemblyNames.Matches(typeName))
            {
                string name = m.Groups[1].Value;
                if (name.IndexOf('=') < 0 && !OwnAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    Log.Write($"refused a class from elsewhere: \"{typeName}\"");
                    __result = null;
                    return false;
                }
            }
            string project = Paris.Engine.System.Helper.Helpers.PROJECT_NAME;
            bool named = typeName.Contains(",");
            var type = named ? Type.GetType(typeName) : typeof(Paris.Engine.System.Helper.Helpers).Assembly.GetType(typeName) ?? typeof(object).Assembly.GetType(typeName);
            if (type == null)
                type = Type.GetType(named ? typeName.Replace(", Paris", ", " + project) : typeName + ", " + project);
            __result = type;
            return false;
        }

        static void OwnFile(ref string __result)
        {
            if (__result != null && !Inside(__result))
            {
                Log.Write($"refused a file from elsewhere: \"{__result}\"");
                throw new UnauthorizedAccessException("not the game's: " + __result);
            }
        }

        static void OwnTitleFile(string name)
        {
            if (name != null && !Inside(name))
            {
                Log.Write($"refused a file from elsewhere: \"{name}\"");
                throw new UnauthorizedAccessException("not the game's: " + name);
            }
        }

        static bool Inside(string path)
        {
            try { return Path.GetFullPath(Path.Combine(Game, path)).StartsWith(Game, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        static readonly AccessTools.FieldRef<JsonDotNetSerializer, JsonSerializer> _serializer =
            AccessTools.FieldRefAccess<JsonDotNetSerializer, JsonSerializer>("mSerializer");

        static void AfterMade(JsonDotNetSerializer __instance) => _serializer(__instance).Binder = new Kinds();

        [ThreadStatic] static string _outside; // (the file being read, when it's from outside the game's folder)

        static readonly string Game = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\') + "\\";

        static void BeforeReading(Stream stream)
        {
            string file = (stream as FileStream)?.Name;
            _outside = file != null && !Path.GetFullPath(file).StartsWith(Game, StringComparison.OrdinalIgnoreCase) ? file : null;
        }

        static Exception AfterReading(Exception __exception)
        {
            _outside = null;
            return __exception;
        }

        static readonly HashSet<string> _told = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        sealed class Kinds : SerializationBinder
        {
            readonly DefaultSerializationBinder _usual = new DefaultSerializationBinder();
            readonly ConcurrentDictionary<string, Type> _known = new ConcurrentDictionary<string, Type>();

            public override Type BindToType(string assemblyName, string typeName)
            {
                string file = _outside;
                if (file == null)
                    return _usual.BindToType(assemblyName, typeName);
                string name = typeName + (assemblyName == null ? "" : ", " + assemblyName);
                if (_known.TryGetValue(name, out var known))
                    return known;
                string from = assemblyName == null ? null : new System.Reflection.AssemblyName(assemblyName).Name;
                var t = from == "TMNT" || from == "mscorlib" ? _usual.BindToType(assemblyName, typeName) : null;
                if (t != null && Plain(t))
                    return _known[name] = t;
                Log.Write($"refused \"{name}\" in {file}: it isn't the game's settings");
                lock (_told)
                    if (_told.Add(file))
                        Log.Tell($"{file} has something in it that isn't the game's settings, so it wasn't read: the game starts with its " +
                                 "default settings.\n\nIf you didn't change it yourself, delete that file before you start the game again.");
                throw new JsonSerializationException($"\"{name}\" isn't the game's settings");
            }

            static bool Plain(Type t) =>
                t == typeof(Paris.Game.SettingsSaveGame) || t.IsPrimitive || t.IsEnum || t == typeof(string) ||
                t.IsArray && t.GetArrayRank() == 1 && Plain(t.GetElementType()) ||
                t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(List<>) || t.GetGenericTypeDefinition() == typeof(Dictionary<,>)) &&
                t.GetGenericArguments().All(Plain);
        }
    }
}
