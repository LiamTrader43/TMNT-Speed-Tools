using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;

namespace TmntSavestates
{
    /// <summary>Shredder's Revenge's part of the rules: what goes on as it is when a state is loaded.</summary>
    class GamePolicy : Policy
    {
        // What belongs to this PC, this player's options or a service, not to the moment in the game: never in a state
        // (and whatever derives from them).
        static readonly string[] LiveTypes =
        {
            "Paris.Paris", // (the program itself)
            "Paris.Engine.Graphics.Renderer", "Paris.Engine.Graphics.ButtonRender", "Paris.Engine.Graphics.Font.FontManager",
            "Paris.Engine.Graphics.Font.GameFontInfo", "Paris.Engine.Graphics.Font.SpriteFontInfo", "Paris.Engine.Graphics.Font.GameFont",
            "Paris.System.Input.InputManagerBase", "Paris.Engine.Audio.Song",
            "Paris.Engine.Save.SaveSystemBase", "Paris.Game.SettingsSaveGame", "Paris.Engine.UGCSave", "Paris.Engine.System.UGC.UGCManager",
            "Paris.Engine.System.Networking.NetworkManagerBase", "Paris.Engine.System.Networking.PacketManager",
            "Paris.Engine.System.Networking.PacketBase", "Paris.Engine.System.Networking.NetworkUserInfo",
            "Paris.Engine.System.Leaderboards.LeaderboardManagerBase", "Paris.Engine.System.Leaderboards.LeaderboardBase",
            "Paris.Engine.System.Achievements.AchievementManagerBase",
            "Paris.Engine.DiscordManager", "Paris.Engine.GameAnalytics", "Paris.Engine.SteamHelper", "Paris.Engine.EpicHelper",
            "Paris.Engine.InAppPurchaseManagerBase", "Paris.Engine.System.DLC.DLCManager",
            "Paris.Engine.System.Localisation.LocManager", "Paris.Engine.System.AssetPacks.AssetPackManager",
            "Paris.Engine.System.AssetPacks.AssetPack", "Paris.Engine.BinaryContentManager", "Paris.Engine.TimeProfiler",
            "Paris.System.Profiler", "Paris.System.DebugStats", "Paris.Engine.DateHelper",
        };

        // Single fields kept as they are: the same, inside objects that are in the state otherwise
        static readonly string[] LiveFields =
        {
            // (which keyboard or controller each player has)
            "Paris.Engine.Controller.BaseController._inputType", "Paris.Engine.Controller.BaseController.<InputHandle>k__BackingField",
            // (the options' volumes; the music is put back by Sound)
            "Paris.Engine.Audio.AudioManager._currentSong", "Paris.Engine.Audio.AudioManager._preloadedSong",
            "Paris.Engine.Audio.AudioManager._masterVolume", "Paris.Engine.Audio.AudioManager._sfxVolume",
            "Paris.Engine.Audio.AudioManager._voVolume", "Paris.Engine.Audio.AudioManager._musicVolume",
            "Paris.Engine.Audio.AudioManager._gameActive", "Paris.Engine.Audio.AudioManager._muteMusic",
            "Paris.Engine.Audio.AudioManager._voiceChat", "Paris.Engine.Audio.AudioManager._voiceBuffer",
            "Paris.Engine.Audio.AudioManager._musicSearchPath", "Paris.Engine.Audio.AudioManager._settings",
            // (the window's: its picture's size, the display filter)
            "Paris.Engine.Context.ContextManager._postRenderTarget", "Paris.Engine.Context.ContextManager._displayRenderTarget",
            "Paris.Engine.Context.ContextManager._contextRenderViewport", "Paris.Engine.Context.ContextManager._contextRenderProjection",
            "Paris.Engine.Context.ContextManager.<DisplayShader>k__BackingField", "Paris.Engine.Context.ContextManager.<DisplayShaderData>k__BackingField",
            "Paris.Engine.Context.ContextManager.<DisplayShaderEnabled>k__BackingField", "Paris.Engine.Context.ContextManager.mainThread",
            "Paris.Engine.Context.ContextManager.<GlobalContentManager>k__BackingField",
            // (animations' frames: large, and never changed once loaded)
            "Paris.Engine.Graphics.Animations.AnimatedObject2dData.<Animations>k__BackingField",
        };

        readonly HashSet<Type> _live = new HashSet<Type>();
        readonly HashSet<FieldInfo> _liveFields = new HashSet<FieldInfo>();
        static readonly Type ContentType = typeof(Microsoft.Xna.Framework.Content.ContentManager);

        /// <summary>What this version of the game doesn't have of the above: not the version this was made for.</summary>
        public readonly List<string> Missing = new List<string>();

        public GamePolicy()
        {
            var game = new[] { typeof(Paris.Engine.Context.ContextManager).Assembly, typeof(Paris.Game.SaveGame).Assembly };
            Type Find(string name) => game.Select(a => a.GetType(name)).FirstOrDefault(t => t != null);
            foreach (var n in LiveTypes)
                if (Find(n) is Type t)
                    _live.Add(t);
                else
                    Missing.Add(n);
            foreach (var n in LiveFields)
            {
                int dot = n.LastIndexOf('.');
                var f = Find(n.Substring(0, dot))?.GetField(n.Substring(dot + 1), BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                                                                                 BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null)
                    _liveFields.Add(f);
                else
                    Missing.Add(n);
            }
        }

        bool Live(Type t)
        {
            for (; t != null; t = t.BaseType)
                if (_live.Contains(t))
                    return true;
            return false;
        }

        public override bool Ignored(Type t) => Live(t) || Live(t.DeclaringType) || typeof(Delegate).IsAssignableFrom(t) && t.Assembly.GetName().Name == "FNA"
                                                || base.Ignored(t);

        // (content managers are the Content class's job, in what they hold)
        public override bool FieldVisited(FieldInfo f) => !_liveFields.Contains(f) && !(f.DeclaringType == ContentType) &&
                                                          !(ContentType.IsAssignableFrom(f.DeclaringType) && !f.IsStatic);

        protected override bool StaticsOf(Type t) => base.StaticsOf(t) && !Live(t) && !Live(t.DeclaringType);

        public override bool Packed(Type t) => t == typeof(Paris.Engine.Graphics.Playfield.Tile) || t == typeof(Paris.Engine.Physic.HeightmapInfo);

        public override bool IsResource(Type t) => typeof(GraphicsResource).IsAssignableFrom(t);
    }
}
