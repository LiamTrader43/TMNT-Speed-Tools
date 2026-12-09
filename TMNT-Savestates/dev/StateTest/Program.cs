using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// PcPlayer: the real Shredder's Revenge, started straight into a stage with a scripted player whose input comes from a
// file, run one frame at a time (no wall clock) and recorded.
//
//   PcPlayer --game <gameDir> --stage Stage_01 --char Leo --scn <oracle.scn> --seed <n> [--frames n]
//            [--video out.mp4] [--scale n] [--rng-log draws.log] [--shots dir --shot-every n]
//
// The game's own assemblies load from its install (it runs in its own runtime, .NET Framework); its window stays
// hidden; Steam, Epic, Discord, analytics and its saves are switched off (nothing of the player's is written).
static class Program
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetDllDirectory(string path);

    public static string GameDir = @"D:\SteamLibrary\steamapps\common\TMNT";

    static int Main(string[] args)
    {
        var opts = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--"))
            {
                Console.Error.WriteLine("unexpected argument " + args[i]);
                return 2;
            }
            string key = args[i].Substring(2);
            opts[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "1";
        }
        if (opts.TryGetValue("game", out var g))
            GameDir = Path.GetFullPath(g);
        if (!File.Exists(Path.Combine(GameDir, "TMNT.exe")))
        {
            Console.Error.WriteLine("no TMNT.exe in " + GameDir + " (--game <the game's folder>)");
            return 2;
        }
        // Paths given relative to where we were started, before the game's folder becomes the current one
        foreach (var k in new[] { "scn", "video", "rng-log", "shots", "take", "log", "audio" })
            if (opts.ContainsKey(k))
                opts[k] = Path.GetFullPath(opts[k]);

        // The game's assemblies, from its folder (they aren't beside this exe); its native DLLs (SDL2, FNA3D, FAudio)
        // from there too; its content paths are relative to it.
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string name = new AssemblyName(e.Name).Name;
            foreach (var ext in new[] { ".dll", ".exe" })
            {
                string p = Path.Combine(GameDir, name + ext);
                if (File.Exists(p))
                    return Assembly.LoadFrom(p);
            }
            return null;
        };
        SetDllDirectory(GameDir);
        Environment.CurrentDirectory = GameDir;
        return Start(opts);
    }

    // (its own method: nothing of the game's is touched before the resolver is in)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Start(Dictionary<string, string> opts) => Runner.Run(opts);
}
