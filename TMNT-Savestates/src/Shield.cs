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
