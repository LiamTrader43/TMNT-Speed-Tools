using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Paris;
using Paris.Engine;
using Paris.Engine.Context;
using Paris.Engine.Graphics;
using Paris.Engine.Physic;
using Paris.Engine.Scene;
using Paris.Engine.System;
using Paris.Engine.System.Localisation;
using Paris.Game;
using Paris.Game.System;
using Paris.Game.Triggers;

namespace TmntSavestates
{
    /// <summary>An episode started at one of its bosses, in arcade mode, with the character, health and ninja power asked
    /// for. Every boss has a camera block of its own (the players hop in, the boss's intro, its banner, the fight). The game
    /// has its own way of starting a room somewhere else (Scene2d.ForcedSpawnPos: the start's cutscene is skipped, the
    /// camera put there, and the blocks behind it skipped), which its developers' boss-teleport cheat uses; this starts just
    /// before the boss's block, in the room the boss is in. Rooms whose blocks come one after another where they stand (a
    /// CameraBlockSequencer: the scrolling ones, Traag's lift) start as they do, with the blocks between their first and the
    /// boss's done; a room that is only the fight starts as it does.</summary>
    static class Bosses
    {
        internal sealed class Fight
        {
            public readonly int Episode, Room; // (the stage's room the boss is in: 0 is the first)
            public readonly string Block, Boss; // (the boss's camera block in that room, and the boss)
            readonly string[] _names; // (the boss bar's names)

            public Fight(int episode, int room, string block, string boss, params string[] names)
            {
                Episode = episode;
                Room = room;
                Block = block;
                Boss = boss;
                _names = names;
            }

            public string Stage => "Stage" + Episode.ToString("00");
            public string Name => string.Join(" & ", _names.Select(Text));
            public string Label => $"Episode {Episode}: {Name}";
        }

        /// <summary>Every boss, in the order they're met. The three marked mid-bosses in the game (General Traag, Krang and
        /// the Statue of Tyranny) too; Krang and Shredder share an arena, so they're one fight.</summary>
        internal static readonly Fight[] All =
        {
            new Fight(1, 0, "CamBlockBoss", "Bebop_002", "mnuBebopName"),
            new Fight(2, 0, "CamBlock19", "Rocksteady_002", "mnuRocksteadyName"),
            new Fight(3, 0, "CamBlockBoss", "Tenderizer_002", "mnuTurtleTenderizerName"),
            new Fight(4, 0, "CamBlock16", "Groundchuck_002", "mnuGroundchuckName", "mnuDirtbagName"),
            new Fight(5, 0, "CameraBlockTrigger_006", "RatKing_002", "mnuRatKingName"),
            new Fight(6, 0, "CameraBlockTrigger_008", "Tempestra", "mnuTempestraName"),
            new Fight(7, 2, "CamBlock_Boss", "Bebop", "mnuBebopName", "mnuRocksteadyName"),
            new Fight(8, 0, "CamBlockBoss", "WingnutBoss", "mnuWingnutName"),
            new Fight(9, 0, "CamBlockBoss", "Leatherhead", "mnuLeatherheadName"),
            new Fight(10, 0, "CameraBlockTrigger_018", "Metalhead", "mnuMetalHeadName"),
            new Fight(11, 0, "CamBlockBoss", "Zorax", "mnuCaptainZoraxName"),
            new Fight(12, 0, "CamBlockBoss", "Baxter_001", "mnuBaxterStockmanName"),
            new Fight(13, 1, "CamBlock05", "GeneralTraag", "mnuGeneralTraagName"),
            new Fight(13, 2, "CamBlockBoss", "ChromeDome", "mnuChromeDomeName"),
            new Fight(14, 1, "CamBlockBoss", "Slash", "mnuSlashName"),
            new Fight(15, 0, "CameraBlockTrigger_006", "ShredderBoss", "mnuKrangName", "mnuShredderName"),
            new Fight(16, 0, "CameraBlockTrigger_001", "StatueOfTyranny", "mnuStatueOfTyrannyName"),
            new Fight(16, 1, "CameraBlockTrigger", "SuperShredder", "mnuSuperShredderName"),
        };

        /// <summary>The game's names for its difficulties (Easy, Normal, Hard).</summary>
        internal static string Difficulty(int d) => Text(new[] { "mnuEasy", "mnuNormal", "mnuHard" }[d]);

        static readonly Dictionary<string, string> _texts = new Dictionary<string, string>();

        static string Text(string id)
        {
            if (_texts.TryGetValue(id, out var text))
                return text;
            try { text = new LocID(id).GetString(); }
            catch (Exception) { }
            if (string.IsNullOrWhiteSpace(text) || text == id)
                return id; // (not ready yet: asked again next time)
            if (text == text.ToUpperInvariant()) // (boss bars shout)
                text = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());
            return _texts[id] = text;
        }

        // ---- What the Boss tab's picked ----

        internal static int Picked, Level = 1, Character = -1, Health = -1, Power; // (Power: of the bar, in percent)

        /// <summary>The health a player starts an arcade game with.</summary>
        internal static int MaxHealth => Paris.Game.Data.GameSettings.Singleton.StartingMaxHP;

        /// <summary>Player 1 on this PC (null: no one's pressed start yet).</summary>
        static GamePlayerInfo First => Locals().FirstOrDefault();

        static List<GamePlayerInfo> Locals() => PlayerManager.Singleton.Players.OfType<GamePlayerInfo>().Where(p => p.IsLocalPlayer).ToList();

        /// <summary>Who player 1 could be: those the character select would let them pick, and not another player's here.</summary>
        internal static List<int> Characters()
        {
            var characters = CharacterManager.Singleton.Characters;
            var first = First;
            var save = first?.Save as SaveGame;
            var taken = new HashSet<int>(Locals().Where(o => o != first).Select(o => (int)o.SelectedCharacter));
            return Enumerable.Range(0, characters.Count).Where(i => !characters[i].Disabled && characters[i].DLCRequirement.IsUnlocked() &&
                (save == null || i >= save.Heroes.Count || save.Heroes[i].Lockstate != LockState.Locked) && !taken.Contains(i)).ToList();
        }

        /// <summary>Fills in what isn't picked yet: player 1's character, full health.</summary>
        internal static void Defaults()
        {
            var choices = Characters();
            if (!choices.Contains(Character))
                Character = First != null && choices.Contains(First.SelectedCharacter) ? First.SelectedCharacter : choices.FirstOrDefault();
            if (Health < 1 || Health > MaxHealth)
                Health = MaxHealth;
        }

        /// <summary>Why Start can't be clicked now (null: it can).</summary>
        internal static string WhyNot
        {
            get
            {
                if (Party.Connected)
                    return "Not in online games";
                if (!Savestate.CanSave)
                    return "The game is still loading";
                if (First == null)
                    return "Press start on the title screen first";
                return null;
            }
        }

        // ---- Going there ----

        sealed class Pending
        {
            public Fight Fight;
            public int Health, Power;
            public bool Placed, Snapped; // (the stage's been reset to start there; a later room's camera's been put there)
            public Vector3 Spot; // (where the players start: Zero, where the room has them start)
            public double GivesUp;
        }

        static Pending _pending;
        static int _room = -1; // (the room the stage starts in, while it's being reset: -1 the game's own)
        static Scene2d _renumbered; // (the boss's room, numbered as the first while the stage is reset)
        static readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>The game on its way to the boss picked, as the character select and world map send it to an episode. Why
        /// not (null: on its way).</summary>
        internal static string Start()
        {
            if (WhyNot is string why)
                return why;
            var fight = All[Picked];
            var stage = StageList.Singleton.GetStageDataByName(fight.Stage);
            if (stage == null || fight.Room >= stage.ScenePaths.Count)
                return $"This game doesn't have Episode {fight.Episode}";
            if (!Characters().Contains(Character))
                return Roster.Name(Character) + " can't be picked";
            Cancel(); // (another one on its way: this one instead)
            var info = GameInfo.Singleton;
            info.GameMode = GameMode.Arcade;
            info.IsCustomGameMode = false;
            info.DifficultySetting = (Paris.Engine.Game.Data.Difficulty)Level;
            info.ResetArcade();
            First.SelectedCharacter = (byte)Character;
            foreach (var p in Locals()) // (lives, health and ninja power as the difficulty has them)
                p.StartGame();
            _pending = new Pending { Fight = fight, Health = Math.Max(1, Math.Min(Health, MaxHealth)), Power = Math.Max(0, Math.Min(Power, 100)),
                                     GivesUp = _clock.Elapsed.TotalSeconds + 90 };
            Log.Write($"boss: {fight.Label} ({fight.Stage}, room {fight.Room + 1}), {info.DifficultySetting}, " +
                      $"{CharacterManager.Singleton.Characters[Character].InternalName}, health {_pending.Health}, ninja power {_pending.Power}%");
            StageList.Singleton.SwitchToStage(stage);
            return null;
        }

        /// <summary>Every update, before the game's (and before a save's made): once everyone's in the boss's room, the
        /// game's own start is put back (else a game over's Continue, the next episode, or a save made in the boss's intro,
        /// would start there); once a player can move, the health and ninja power are theirs again (the start fills them).</summary>
        internal static void Tick()
        {
            var p = _pending;
            if (p == null)
                return;
            var scene = Scene2d.Active;
            bool there = p.Placed && ContextManager.Singleton.CurrentContext is Stage && scene != null && scene.SceneID == p.Fight.Room;
            if (there && p.Spot != Vector3.Zero && Scene2d.ForcedSpawnPos == p.Spot && Locals().All(i => !i.CanCurrentlySpawn || scene.GetPlayer(i) != null))
                Scene2d.ForcedSpawnPos = Vector3.Zero;
            if (there && Savestate.CanSave && scene.Players.Values.OfType<Paris.Game.Actor.Player>().Any(x => x.HasControl))
            {
                Give(p);
                Finish(p);
                Log.Write($"boss: there, at {scene.Players.Values.OfType<GameObject2d>().FirstOrDefault()?.Position}");
            }
            else if (_clock.Elapsed.TotalSeconds > p.GivesUp)
            {
                Finish(p);
                Log.Write("boss: gave up on the way");
                Mod.Say("Couldn't get to the boss", 3);
            }
        }

        /// <summary>A save's loaded, or the episode restarted, on the way: the boss isn't wanted any more.</summary>
        internal static void Cancel()
        {
            if (_pending == null)
                return;
            Finish(_pending);
            Log.Write("boss: called off");
        }

        static void Finish(Pending p)
        {
            if (p.Spot != Vector3.Zero && Scene2d.ForcedSpawnPos == p.Spot)
                Scene2d.ForcedSpawnPos = Vector3.Zero;
            _pending = null;
            _room = -1;
            if (_renumbered != null)
                _renumbered.SceneID = (byte)p.Fight.Room;
            _renumbered = null;
        }

        // The health and ninja power asked for, for every player on this PC (the stage's start has filled them)
        static void Give(Pending p)
        {
            int bar = Paris.Game.Data.GameSettings.Singleton.MaxNP;
            foreach (var i in Locals())
            {
                i.HP = Math.Min(p.Health, i.MaxHP);
                int all = (int)Math.Round(p.Power / 100.0 * bar * i.MaxNPStacks);
                i.NPStacks = Math.Min(all / bar, i.MaxNPStacks);
                i.NP = i.NPStacks == i.MaxNPStacks ? 0 : all - i.NPStacks * bar; // (the game keeps no part of a bar once they're all full)
            }
        }

        // ---- In the game ----

        internal static void Install(Harmony h)
        {
            var reset = AccessTools.Method(typeof(Stage), nameof(Stage.Reset));
            h.Patch(reset, prefix: new HarmonyMethod(typeof(Bosses), nameof(BeforeStageReset)), postfix: new HarmonyMethod(typeof(Bosses), nameof(AfterStageReset)),
                transpiler: new HarmonyMethod(typeof(Bosses), nameof(StartRoom)));
            h.Patch(AccessTools.Method(typeof(Scene2d), "GetSpawnPosition"), prefix: new HarmonyMethod(typeof(Bosses), nameof(SpawnPosition)));
            h.Patch(AccessTools.Method(typeof(Scene2d), nameof(Scene2d.SpawnPlayer)), postfix: new HarmonyMethod(typeof(Bosses), nameof(Spawned)));
        }

        // The stage being reset for the boss picked: which room it starts in, and where in it
        static void BeforeStageReset(Stage __instance)
        {
            _room = -1;
            _renumbered = null;
            var p = _pending;
            if (p == null || GameInfo.Singleton.CurrentStageData?.Name != p.Fight.Stage || p.Fight.Room >= __instance.Scenes.Count)
                return;
            var scene = __instance.Scenes[p.Fight.Room];
            var blocks = scene.GetGameObjectsOfType<CameraBlockTrigger>().Cast<CameraBlockTrigger>().ToList();
            var block = blocks.FirstOrDefault(b => b.Name == p.Fight.Block);
            if (block == null)
            {
                Log.Write($"boss: no {p.Fight.Block} in room {p.Fight.Room + 1}");
                return;
            }
            _room = p.Fight.Room;
            p.Spot = Vector3.Zero;
            if (block.TriggerPoint == CameraBlockTrigger.TriggeredAt.IgnoreWaypoints || scene.GetGameObjectsOfType<CameraBlockSequencer>().Any())
                return; // (the room's own start: AfterStageReset does the rest)
            p.Spot = Before(scene, blocks, block, scene.GetGameObject2dByName(p.Fight.Boss));
            Scene2d.ForcedSpawnPos = p.Spot;
            if (_room > 0) // (the game only starts its first room somewhere else: while it's reset, the boss's room is the first)
            {
                _renumbered = scene;
                scene.SceneID = 0;
            }
        }

        // Just before the camera gets to the boss's block (as it reaches 66% of the way from the block's near edge to its
        // middle: CameraBlockTrigger.UpdatePathTriggerPos), and past the one before it
        static Vector3 Before(Scene2d scene, List<CameraBlockTrigger> blocks, CameraBlockTrigger block, GameObject2d boss)
        {
            float Trigger(CameraBlockTrigger b) => b.ZoneAtWorldPos.Left + (b.ZoneAtWorldPos.Center.X - b.ZoneAtWorldPos.Left) * 0.66f;
            float at = Trigger(block);
            float before = blocks.Where(b => b != block && Trigger(b) < at).Select(Trigger).DefaultIfEmpty(float.MinValue).Max();
            float x = at - 40 > before + 8 ? at - 40 : (before + at) / 2;
            var playfield = scene.Playfield;
            float y = Floor(playfield, x, boss?.InitialPosition.Y ?? block.ZoneAtWorldPos.Center.Y);
            return new Vector3(x, y, playfield.GetHeightAtPos(new Vector2(x, y)).Height);
        }

        // (on the floor: at that depth, or the nearest there is)
        static float Floor(Paris.Engine.Graphics.Playfield.Playfield playfield, float x, float y)
        {
            for (int d = 0; d <= 240; d += 8)
                foreach (float t in new[] { y + d, y - d })
                    if ((playfield.GetPlayfieldFlagAtPos(new Vector2(x, t)) & (PlayfieldFlag.FLOOR | PlayfieldFlag.WALL | PlayfieldFlag.PIT)) == PlayfieldFlag.FLOOR)
                        return t;
            return y;
        }

        static void AfterStageReset()
        {
            var p = _pending;
            if (p == null || _room < 0)
                return;
            if (_renumbered != null)
                _renumbered.SceneID = (byte)_room;
            _renumbered = null;
            // (a sequence of blocks: those between its first and the boss's done, as they'd be once played)
            var scene = Scene2d.Active;
            if (scene?.GetGameObjectsOfType<CameraBlockSequencer>().FirstOrDefault() is CameraBlockSequencer sequencer)
            {
                var blocks = sequencer.CamBlocks;
                int boss = blocks.FindIndex(b => b.Name == p.Fight.Block);
                for (int i = 1; i < boss; i++)
                {
                    blocks[i].Active = true;
                    _blockFsm(blocks[i]).ChangeState(3);
                }
                Log.Write($"boss: {Math.Max(0, boss - 1)} blocks skipped to {p.Fight.Block}");
            }
            p.Placed = true;
            Give(p);
        }

        static readonly AccessTools.FieldRef<CameraBlockTrigger, Paris.System.FSM.FSM> _blockFsm =
            AccessTools.FieldRefAccess<CameraBlockTrigger, Paris.System.FSM.FSM>("_fsm");

        // In Stage.Reset, the room it starts in: `Scene2d scene2d = _scenes[0];` gets Room(_scenes[0], this) in between
        static IEnumerable<CodeInstruction> StartRoom(IEnumerable<CodeInstruction> code)
        {
            var item = AccessTools.PropertyGetter(typeof(List<Scene2d>), "Item");
            bool done = false;
            CodeInstruction before = null;
            foreach (var c in code)
            {
                if (!done && c.IsStloc() && before != null && before.Calls(item))
                {
                    done = true;
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Bosses), nameof(Room)));
                }
                yield return before = c;
            }
            if (!done)
                throw new InvalidOperationException("Stage.Reset isn't as expected");
        }

        static Scene2d Room(Scene2d first, Stage stage) => _room > 0 && _room < stage.Scenes.Count ? stage.Scenes[_room] : first;

        // A later room spawns its players once it's going (its spawner's off while it's reset), where it starts them: at
        // the start asked for, as the first room does
        static bool SpawnPosition(Scene2d __instance, ref Vector3 __result)
        {
            var p = _pending;
            if (p == null || _room <= 0 || p.Spot == Vector3.Zero || __instance.SceneID != _room || Scene2d.ForcedSpawnPos != p.Spot)
                return true;
            __result = p.Spot;
            return false;
        }

        // (and its camera there, as the game puts it when players come into a room: Stage.CompleteSceneSwitch)
        static void Spawned(Scene2d __instance, bool __result)
        {
            var p = _pending;
            if (!__result || p == null || p.Snapped || _room <= 0 || p.Spot == Vector3.Zero || __instance.SceneID != _room || __instance != Scene2d.Active)
                return;
            p.Snapped = true;
            GameInfo.Singleton.SnapCameraToSpawnPosition();
        }
    }
}
