using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Paris.Engine;
using Paris.Engine.Save;
using Paris.Engine.System.Leaderboards;

namespace TmntSavestates
{
    /// <summary>Nothing done with savestates leaves this session: the player's save, options, achievements, stats and
    /// leaderboard scores are never written, and nothing is reported to the game's makers. (A state also rolls back the
    /// save in memory: written out, it would undo real progress.)</summary>
    static class Guard
    {
        /// <summary>Throws if any of it can't be done: the game then isn't started.</summary>
        public static void Install(Harmony h)
        {
            Patch(h, AccessTools.Method(typeof(SaveSystem), "Save"), nameof(NoSave));
            Patch(h, AccessTools.Method(typeof(SaveSystem), "DeleteSave"), nameof(NoDelete));
            // (Steam's own calls too, whoever makes them)
            foreach (var (type, name) in new[]
                     {
                         ("Steamworks.SteamRemoteStorage", "FileWrite"), ("Steamworks.SteamRemoteStorage", "FileDelete"), ("Steamworks.SteamRemoteStorage", "FileShare"),
                         ("Steamworks.SteamUserStats", "SetAchievement"), ("Steamworks.SteamUserStats", "SetStat"), ("Steamworks.SteamUserStats", "StoreStats"),
                         ("Steamworks.SteamUserStats", "ResetAllStats"), ("Steamworks.SteamUserStats", "UploadLeaderboardScore"),
                         ("Steamworks.SteamUserStats", "AttachLeaderboardUGC"),
                     })
            {
                var t = Assembly.Load("Steamworks.NET").GetType(type, true);
                var all = t.GetMethods(BindingFlags.Static | BindingFlags.Public).Where(m => m.Name == name).ToArray();
                if (all.Length == 0)
                    throw new MissingMethodException(type, name);
                foreach (var m in all)
                    Patch(h, m, nameof(Nothing));
            }
            Patch(h, AccessTools.Method(typeof(Leaderboard), "PostScore"), nameof(NoScore));
            Patch(h, AccessTools.Method(typeof(Leaderboard), "PostScoreUGCFile"), nameof(Nothing));
            foreach (var m in typeof(GameAnalytics).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (m.ReturnType == typeof(void) && !m.IsSpecialName)
                    Patch(h, m, nameof(Nothing));
            // (the game's crash reports go to its makers: not this one's)
            var reporter = Assembly.Load("NBug").GetType("NBug.Properties.SettingsOverride", true);
            reporter.GetProperty("Overridden", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).SetValue(null, true); // (its settings not read)
            Patch(h, AccessTools.Method(typeof(Paris.Game.SaveGame).Assembly.GetType("Paris.Program", true), "CrashHandler"), nameof(Crash));
        }

        static void Patch(Harmony h, MethodInfo m, string with)
        {
            if (m == null)
                throw new MissingMethodException("for " + with);
            h.Patch(m, prefix: new HarmonyMethod(typeof(Guard), with));
        }

        static bool Nothing() => false;

        static readonly MethodInfo _postResult = AccessTools.PropertySetter(typeof(LeaderboardBase), "LastPostResult");

        // (the game then says the score couldn't be posted)
        static bool NoScore(LeaderboardBase __instance)
        {
            _postResult.Invoke(__instance, new object[] { LeaderboardBase.PostResult.FailedToPost });
            return false;
        }

        static bool NoSave(SaveSystemBase __instance)
        {
            foreach (var s in __instance.Saves)
                s.RequestSave = false;
            return false;
        }

        static bool NoDelete(SaveBase save)
        {
            save.RequestDelete = false;
            save.Loaded = false;
            save.Reset();
            return false;
        }

        static bool Crash(UnhandledExceptionEventArgs e)
        {
            Log.Write("CRASH " + e.ExceptionObject);
            Log.Tell("The game crashed. What happened is in savestates.log, next to this program.\n\n" + (e.ExceptionObject as Exception)?.Message);
            System.Diagnostics.Process.GetCurrentProcess().Kill();
            return false;
        }
    }
}
