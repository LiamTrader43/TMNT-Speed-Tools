using System;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Paris.Engine;
using Paris.Engine.Graphics;
using Paris.Engine.Graphics.Animations;
using Paris.Engine.Graphics.Playfield;
using Paris.Engine.Physic;
using Paris.Engine.Scene;

namespace TmntSavestates
{
    /// <summary>The game's hitboxes over its picture, the ones its collision code uses, drawn where its makers' own debug view
    /// drew them (it's still in the game, with nothing calling it): red where something can hit, blue where something can be
    /// hit, and in a stage with depth, each box outlined again at the front and back of how far it reaches. The boxes are only
    /// read: the game plays the same.</summary>
    static class Hitboxes
    {
        public static bool On;

        public static void Install(Harmony h) =>
            h.Patch(AccessTools.Method(typeof(Playfield), "Render", Type.EmptyTypes) ?? throw new MissingMethodException(nameof(Playfield), "Render"),
                postfix: new HarmonyMethod(typeof(Hitboxes), nameof(AfterPlayfield)));

        static readonly AccessTools.FieldRef<CollisionManager, CollisionManager.ListOfUnique<GameObject2d>> _attackers =
            AccessTools.FieldRefAccess<CollisionManager, CollisionManager.ListOfUnique<GameObject2d>>("_attackerCache");
        static readonly AccessTools.FieldRef<CollisionManager, CollisionManager.ListOfUnique<GameObject2d>> _defenders =
            AccessTools.FieldRefAccess<CollisionManager, CollisionManager.ListOfUnique<GameObject2d>>("_defenderCache");
        static readonly AccessTools.FieldRef<Paris.Game.Actor.ChromeDome, AnimatedObject2d> _punch =
            AccessTools.FieldRefAccess<Paris.Game.Actor.ChromeDome, AnimatedObject2d>("_firstPersonPunchAnimator");
        // (the debug view's own fills are its colours with a quarter alpha but not premultiplied, as the game draws: nearly
        // solid, hiding the characters; these are see-through)
        static readonly Color Hits = Color.Red * 0.35f, Hurts = Color.Blue * 0.35f;
        static bool _broken;

        // (in each camera's picture, right after the stage and everything on it, in the world's coordinates: on top of it all)
        static void AfterPlayfield(Playfield __instance)
        {
            var scene = Scene2d.Active;
            if (!On || _broken || scene == null || scene.Playfield != __instance || scene.CollisionManager == null || scene.CurrentCamera == null)
                return;
            try
            {
                var r = Renderer.Singleton;
                bool depth = scene.Is3D;
                var attackers = _attackers(scene.CollisionManager);
                for (int i = 0; i < attackers.Count; i++)
                {
                    var o = attackers[i];
                    for (int j = 0, n = o.GetAttackBoxCount(); j < n; j++)
                    {
                        var box = AttackBox(o, j, n);
                        r.DrawBox(box, Hits);
                        if (depth)
                        {
                            var d = o.Get3DAttackBoxDepth(j);
                            r.DrawRectangle(Down(box, d.Min - o.Position.Y), Color.DarkRed);
                            r.DrawRectangle(Down(box, d.Max - o.Position.Y), Color.Yellow);
                        }
                    }
                }
                var defenders = _defenders(scene.CollisionManager);
                for (int i = 0; i < defenders.Count; i++)
                {
                    var o = defenders[i];
                    for (int j = 0, n = o.GetVulnerabilityBoxCount(); j < n; j++)
                    {
                        var box = o.GetVulnerabilityBox(j);
                        r.DrawBox(box, Hurts);
                        if (depth)
                        {
                            var d = o.Get3DVulnerabilityBoxDepth(j);
                            r.DrawRectangle(Down(box, d.Min - o.Position.Y), Color.DarkBlue);
                            r.DrawRectangle(Down(box, d.Max - o.Position.Y), Color.Cyan);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _broken = true;
                Log.Write("hitboxes: " + e);
            }
        }

        static Rectangle Down(Rectangle box, float by)
        {
            box.Y += (int)by;
            return box;
        }

        // Chrome Dome's way of giving his first-person punch's boxes also moves him (up or down to them): the same box, without that
        static Rectangle AttackBox(GameObject2d o, int j, int n)
        {
            if (o is Paris.Game.Actor.ChromeDome dome && _punch(dome) is AnimatedObject2d punch && punch.Visible)
            {
                int own = n - punch.GetAttackBoxCount();
                if (j >= own)
                {
                    var box = punch.GetAttackBox(j - own, false);
                    box.X += (int)punch.Position2D.X - 3;
                    box.Y += (int)punch.Position2D.Y + 41 - box.Height;
                    return box;
                }
            }
            return o.GetAttackBox(j);
        }
    }
}
