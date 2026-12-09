using System;
using System.Linq;
using Paris.System.Input;

static partial class Runner
{
    // --bindings 1: the game's default buttons, its fonts
    static void ListBindings()
    {
        foreach (var set in InputActionManager.Singleton.ActionSets)
            foreach (var a in set.JsonActions)
                Console.WriteLine($"{set.Name}.{a.Name}: " + string.Join(", ", a.DefaultInputs.List.Select(i => i.Source == InputSource.Keyboard
                    ? "key " + (Microsoft.Xna.Framework.Input.Keys)i.InputID : i.Source == InputSource.MouseButton ? "mouse " + i.InputID : "pad " + (ParisButton)i.InputID)));
        Console.WriteLine("fonts: " + string.Join(", ", Paris.Engine.Graphics.Renderer.Singleton.FontManager.FontNames));
    }
}
