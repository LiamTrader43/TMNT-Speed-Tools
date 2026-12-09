using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TmntSavestates
{
    /// <summary>Starts the game, as it's installed, with savestates: in this program's own process, with nothing of the
    /// game's files changed.</summary>
    static class Program
    {
        const string AppId = "1361510"; // (the game's, on Steam)

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string path);

        static int Main(string[] args)
        {
            string here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            bool quiet = args.Contains("--quiet");
            Log.Quiet = quiet;
            Log.Start();
            var settings = new Settings(here);
            string game = FindGame(settings["game"]);
            if (game == null)
            {
                Log.Tell("Teenage Mutant Ninja Turtles: Shredder's Revenge wasn't found.\n\nOpen savestates.ini (next to this program) and put the game's folder after \"game =\".");
                return 1;
            }
            Log.Write("the game: " + game);
            if (System.Diagnostics.Process.GetProcessesByName("TMNT").Length > 0)
            {
                Log.Tell("The game is already running. Close it first, then start it from here.");
                return 1;
            }
            if (!quiet && System.Diagnostics.Process.GetProcessesByName("steam").Length == 0)
            {
                Log.Tell("Steam isn't running. Start it first, then start this again.");
                return 1;
            }
            // Steam is told which game this is the way it's told about a game under development, started from outside Steam
            Environment.SetEnvironmentVariable("SteamAppId", AppId);
            Environment.SetEnvironmentVariable("SteamGameId", AppId);
            if (!settings.On("steam input"))
                Environment.SetEnvironmentVariable("FNA_NUKE_STEAM_INPUT", "1"); // (the game's own switch for it)
            SetDllDirectory(game);
            Environment.CurrentDirectory = game;

            // The game gets a domain of its own, based in its own folder: it finds itself as it would if it had been started
            var setup = new AppDomainSetup
            {
                ApplicationBase = game, ApplicationName = "TMNT.exe", TargetFrameworkName = ".NETFramework,Version=v4.5.2",
                ConfigurationFile = Path.Combine(game, "TMNT.exe.config"),
            };
            var domain = AppDomain.CreateDomain("TMNT", null, setup);
            try
            {
                var type = typeof(Start);
                var start = (Start)domain.CreateInstanceFromAndUnwrap(type.Assembly.Location, type.FullName);
                string wrong = start.Install(here, quiet);
                if (wrong != null)
                {
                    Log.Tell(wrong);
                    return 1;
                }
                return domain.ExecuteAssembly(Path.Combine(game, "TMNT.exe"), args.Where(a => a != "--quiet").ToArray());
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                Log.Tell("The game couldn't be started (see savestates.log).\n\n" + e.Message);
                return 1;
            }
        }

        static string FindGame(string set)
        {
            bool Is(string d) => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "TMNT.exe")) && File.Exists(Path.Combine(d, "ParisEngine.dll"));
            if (Is(set))
                return Path.GetFullPath(set);
            try
            {
                string steam = (string)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) ??
                               (string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null);
                if (steam == null)
                    return null;
                var libraries = new[] { steam }.AsEnumerable();
                string list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(list))
                    libraries = libraries.Concat(Regex.Matches(File.ReadAllText(list), "\"path\"\\s+\"([^\"]+)\"").Cast<Match>().Select(m => m.Groups[1].Value.Replace(@"\\", @"\")));
                foreach (var l in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string manifest = Path.Combine(l, "steamapps", "appmanifest_" + AppId + ".acf");
                    if (!File.Exists(manifest))
                        continue;
                    var dir = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
                    string d = Path.Combine(l, "steamapps", "common", dir.Success ? dir.Groups[1].Value : "TMNT");
                    if (Is(d))
                        return Path.GetFullPath(d);
                }
            }
            catch (Exception e) { Log.Write("looking for the game: " + e.Message); }
            return null;
        }
    }

    /// <summary>The first thing in the game's domain (it refers to nothing of the game's, so it can always be made).</summary>
    public sealed class Start : MarshalByRefObject
    {
        public string Install(string folder, bool quiet)
        {
            // (the libraries this uses are inside it; one copy of each, however often it's asked for)
            var loaded = new System.Collections.Generic.Dictionary<string, Assembly>();
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string name = new AssemblyName(e.Name).Name;
                lock (loaded)
                {
                    if (!loaded.TryGetValue(name, out var a))
                        loaded[name] = a = Resource(name + ".dll") is byte[] b ? Assembly.Load(b) : null;
                    return a;
                }
            };
            return Go(folder, quiet);
        }

        /// <summary>A file inside this program (null: there's none of that name).</summary>
        internal static byte[] Resource(string name)
        {
            using (var r = typeof(Start).Assembly.GetManifestResourceStream(name))
            {
                if (r == null)
                    return null;
                var m = new MemoryStream();
                r.CopyTo(m);
                return m.ToArray();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static string Go(string folder, bool quiet) => new Mod().Install(folder, quiet);
    }
}
