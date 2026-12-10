using System.Collections.Generic;
using System.Linq;
using Paris.Engine;
using Paris.Engine.Scene;
using Paris.Engine.System;
using Paris.Game;
using Paris.Game.System;

namespace TmntSavestates
{
    /// <summary>Another character for a player in the middle of an episode: the one there is taken out of the stage and the
    /// new one put where it was, the way the game brings in a player who joins. Health, lives and score are the player's, so
    /// they stay as they were.</summary>
    static class Roster
    {
        static readonly HarmonyLib.AccessTools.FieldRef<Paris.Game.HUD.MainHUD, Paris.Game.Menu.Control.CharacterSelectionContainer> _panels =
            HarmonyLib.AccessTools.FieldRefAccess<Paris.Game.HUD.MainHUD, Paris.Game.Menu.Control.CharacterSelectionContainer>("_charContainer");

        /// <summary>The players on this PC who are in the stage now.</summary>
        public static List<GamePlayerInfo> Players()
        {
            var scene = Scene2d.Active;
            if (scene == null || !(Paris.Engine.Context.ContextManager.Singleton?.CurrentContext is Paris.Game.System.Stage))
                return new List<GamePlayerInfo>();
            return PlayerManager.Singleton.Players.OfType<GamePlayerInfo>().Where(p => p.IsLocalPlayer && scene.GetPlayer(p) != null).ToList();
        }

        /// <summary>Who this player could be: those the game's character select would let them pick, and not already someone
        /// else's.</summary>
        public static List<int> Choices(GamePlayerInfo p)
        {
            var characters = CharacterManager.Singleton.Characters;
            var save = p.Save as SaveGame;
            var taken = new HashSet<int>(PlayerManager.Singleton.Players.OfType<GamePlayerInfo>().Where(o => o != p).Select(o => (int)o.SelectedCharacter));
            return Enumerable.Range(0, characters.Count).Where(i => !characters[i].Disabled && characters[i].DLCRequirement.IsUnlocked() &&
                (save == null || i >= save.Heroes.Count || save.Heroes[i].Lockstate != LockState.Locked) && !taken.Contains(i)).ToList();
        }

        public static string Name(int character)
        {
            var c = CharacterManager.Singleton.Characters[character];
            string name = null;
            try { name = c.ShortName?.GetString(); }
            catch (System.Exception) { }
            return string.IsNullOrWhiteSpace(name) ? c.InternalName : name;
        }

        /// <summary>The player as that character now. Why not (null: done).</summary>
        public static string Switch(GamePlayerInfo p, int character)
        {
            var scene = Scene2d.Active;
            if (Party.Connected)
                return "Characters can't be changed in online games";
            if (!Players().Contains(p) || !(scene.GetPlayer(p) is Paris.Game.Actor.Player before))
                return "Characters can be changed in an episode";
            if (character == p.SelectedCharacter)
                return null;
            if (!Choices(p).Contains(character))
                return Name(character) + " can't be picked here";
            if (!before.HasControl)
                return "Change when your character can move";
            var at = before.Position;
            bool facing = before.HorizontalFlipped;
            byte was = p.SelectedCharacter;
            scene.RemovePlayer(p);
            p.SelectedCharacter = (byte)character;
            if (!scene.SpawnPlayer(p, false, at, true))
            {
                p.SelectedCharacter = was;
                scene.SpawnPlayer(p, false, at, true);
                return Name(character) + " couldn't be brought in";
            }
            if (scene.GetPlayer(p) is GameObject2d now)
                now.HorizontalFlipped = facing;
            // (the HUD's panel for the player: its portrait, name and lives icon, as the game's character select sets them)
            if (scene.HUD is Paris.Game.HUD.MainHUD hud && _panels(hud) is Paris.Game.Menu.Control.CharacterSelectionContainer panels &&
                p.PlayerID < panels.Panels.Length)
                panels.Panels[p.PlayerID].CurrentSelection = character;
            Log.Write($"player {p.PlayerID + 1} is now {CharacterManager.Singleton.Characters[character].InternalName}");
            return null;
        }
    }
}
