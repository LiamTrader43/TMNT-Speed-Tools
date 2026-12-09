using System;
using System.Linq;
using ImGuiNET;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using V2 = System.Numerics.Vector2;
using V4 = System.Numerics.Vector4;

namespace TmntSavestates
{
    /// <summary>The window over the game: the slots and the settings. The game stands still while it's open.</summary>
    static class Overlay
    {
        static ImGuiScreen _screen;
        static bool _failed, _closing, _focus, _oldBack;
        static float _styledFor; // (the text's size)
        static string _binding, _refused; // (the shortcut waiting for its new key; why the last one wasn't taken)
        static KeyboardState _oldKeys;
        static int _settling; // (frames until ImGui's focus is where _focus put it)
        static int _shown; // (the slot in use, as it was left here)
        static V2 _centredIn;

        public static bool Open { get; private set; }

        /// <summary>The keys are wanted here, not for the shortcuts.</summary>
        public static bool TakesKeys => Open && _binding != null;

        /// <summary>The game is to stand still: the window's open, or what closed it is still held down (the game would take
        /// that click or button as meant for it).</summary>
        public static bool Holding
        {
            get
            {
                if (_closing)
                    _closing = StillDown();
                return Open || _closing;
            }
        }

        static bool StillDown()
        {
            var m = Mouse.GetState();
            var k = Keyboard.GetState();
            if (m.LeftButton == ButtonState.Pressed || m.RightButton == ButtonState.Pressed || k.IsKeyDown(Keys.Escape) || k.IsKeyDown(Keys.Enter) ||
                k.IsKeyDown(Keys.Space))
                return true;
            for (int i = 0; i < 4; i++)
            {
                var p = GamePad.GetState((PlayerIndex)i);
                if (p.IsButtonDown(Buttons.A) || p.IsButtonDown(Buttons.B))
                    return true;
            }
            return false;
        }

        public static void Toggle()
        {
            if (_failed)
            {
                Mod.Say("The overlay couldn't be started (see savestates.log)");
                return;
            }
            Open = !Open;
            _closing = !Open;
            _binding = _refused = null;
            _focus = Open;
            _oldKeys = Keyboard.GetState();
            _oldBack = true;
        }

        /// <summary>Over the game's finished picture.</summary>
        public static void Draw(Game game)
        {
            if (!Open)
                return;
            try
            {
                if (_screen == null)
                    _screen = new ImGuiScreen(game.GraphicsDevice, Log.Folder);
                TakeKeys(game.IsActive);
                if (!Open)
                    return;
                _screen.Begin(game.IsActive && _binding == null);
                try { Window(); }
                finally { _screen.End(); }
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                _failed = true;
                Open = false;
                Mod.Say("The overlay couldn't be started (see savestates.log)");
            }
        }

        // Escape or B closes the window; or the next key is a shortcut's new one
        static void TakeKeys(bool active)
        {
            var keys = Keyboard.GetState();
            var pressed = active ? keys.GetPressedKeys().Where(k => !_oldKeys.IsKeyDown(k)).ToArray() : new Keys[0];
            _oldKeys = keys;
            bool back = false;
            for (int i = 0; i < 4 && active; i++)
                back |= GamePad.GetState((PlayerIndex)i).IsButtonDown(Buttons.B);
            bool cancel = pressed.Contains(Keys.Escape) || back && !_oldBack;
            _oldBack = back;
            if (_binding == null)
            {
                if (cancel)
                    Toggle();
                return;
            }
            if (cancel)
                _binding = _refused = null;
            else if (pressed.Length > 0 && Mod.UsedByGame(pressed[0]))
                _refused = $"The game uses {pressed[0]} itself. Press another key, or Esc to cancel.";
            else if (pressed.Length > 0)
            {
                Mod.Bind(_binding, pressed[0]);
                _binding = _refused = null;
            }
        }

        // ---- The window ----

        static readonly V4 Green = new V4(0.42f, 0.78f, 0.22f, 1), Faint = new V4(1, 1, 1, 0.55f);

        static unsafe void Style(float em)
        {
            _styledFor = em;
            var fresh = ImGuiNative.ImGuiStyle_ImGuiStyle();
            *ImGui.GetStyle().NativePtr = *fresh;
            ImGuiNative.ImGuiStyle_destroy(fresh);
            ImGui.StyleColorsDark();
            var s = ImGui.GetStyle();
            s.WindowRounding = 6;
            s.FrameRounding = 4;
            s.TabRounding = 4;
            s.ScaleAllSizes(em / 17); // (made for a window 810 high)
            s.SelectableTextAlign = new V2(0, 0.5f);
            V4 G(float light, float alpha) => new V4(Green.X * light, Green.Y * light, Green.Z * light, alpha);
            void Set(V4 color, params ImGuiCol[] all)
            {
                foreach (var c in all)
                    ImGui.GetStyle().Colors[(int)c] = color;
            }
            Set(new V4(0.07f, 0.09f, 0.08f, 0.96f), ImGuiCol.WindowBg);
            Set(G(0.6f, 0.6f), ImGuiCol.Border);
            Set(G(0.4f, 1), ImGuiCol.TitleBg, ImGuiCol.TitleBgActive);
            Set(G(0.28f, 1), ImGuiCol.Tab);
            Set(G(0.5f, 1), ImGuiCol.Button, ImGuiCol.Header, ImGuiCol.TabSelected);
            Set(G(0.65f, 1), ImGuiCol.ButtonHovered, ImGuiCol.HeaderHovered, ImGuiCol.TabHovered);
            Set(G(0.8f, 1), ImGuiCol.ButtonActive, ImGuiCol.HeaderActive);
            Set(new V4(1, 1, 1, 0.08f), ImGuiCol.FrameBg);
            Set(new V4(1, 1, 1, 0.14f), ImGuiCol.FrameBgHovered, ImGuiCol.FrameBgActive);
            Set(Green, ImGuiCol.CheckMark, ImGuiCol.NavCursor, ImGuiCol.TabSelectedOverline);
        }

        static void Window()
        {
            float em = _screen.FontSize;
            if (em != _styledFor)
                Style(em);
            ImGui.SetNextWindowSize(new V2(em * 42, em * 23), ImGuiCond.Always);
            var screen = ImGui.GetIO().DisplaySize;
            if (screen != _centredIn) // (the first time, and when the game's window has another size; else where it was left)
                ImGui.SetNextWindowPos(screen * 0.5f, ImGuiCond.Always, new V2(0.5f, 0.5f));
            _centredIn = screen;
            bool open = true;
            if (ImGui.Begin("TMNT Savestates", ref open, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar |
                                                         ImGuiWindowFlags.NoScrollWithMouse) && ImGui.BeginTabBar("tabs"))
            {
                bool states = true; // (the slots first, whichever tab it was closed on)
                if (_focus ? ImGui.BeginTabItem("States", ref states, ImGuiTabItemFlags.SetSelected) : ImGui.BeginTabItem("States"))
                {
                    States(em);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("Settings"))
                {
                    Settings(em);
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
            ImGui.End();
            if (!open)
                Toggle();
        }

        static void States(float em)
        {
            if (Mod.Current != _shown) // (a shortcut's changed it meanwhile)
                _focus = true;
            if (_focus)
                _settling = 4;
            else if (_settling > 0)
                _settling--;
            bool toButtons = false;
            ImGui.BeginGroup();
            for (int i = 0; i < Mod.Slots; i++)
            {
                var s = Mod.SlotAt(i);
                bool focus = _focus && i == Mod.Current; // (the arrows and the D-pad start from the slot in use)
                if (focus)
                {
                    ImGui.SetKeyboardFocusHere();
                    _focus = false;
                }
                if (s.State == null)
                    ImGui.PushStyleColor(ImGuiCol.Text, Faint);
                if (ImGui.Selectable($"{i + 1}.  {s.Name ?? "empty"}##{i}", i == Mod.Current, ImGuiSelectableFlags.AllowDoubleClick, new V2(em * 14, em * 1.45f)))
                {
                    Mod.Current = i;
                    if (s.State != null && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        Mod.WantLoad();
                }
                if (s.State == null)
                    ImGui.PopStyleColor();
                if (!focus && _settling == 0 && ImGui.IsItemFocused()) // (and moving to one picks it)
                {
                    Mod.Current = i;
                    toButtons = ImGui.IsKeyPressed(ImGuiKey.RightArrow) || ImGui.IsKeyPressed(ImGuiKey.GamepadDpadRight);
                }
            }
            ImGui.EndGroup();
            _shown = Mod.Current;
            ImGui.SameLine();
            ImGui.BeginGroup();
            var slot = Mod.SlotAt(Mod.Current);
            float w = ImGui.GetContentRegionAvail().X, h = (float)Math.Floor(w * 9 / 16);
            if (slot.Picture != null)
                ImGui.Image(_screen.Name(slot.Picture), new V2(w, h));
            else
                Empty(w, h);
            ImGui.Text(slot.State == null ? $"Slot {Mod.Current + 1}" : $"Slot {Mod.Current + 1}: {slot.Name}");
            if (slot.State != null)
            {
                ImGui.SameLine();
                ImGui.TextColored(Faint, "saved at " + slot.Made.ToShortTimeString());
            }
            var button = new V2((w - ImGui.GetStyle().ItemSpacing.X * 2) / 3, 0);
            string why = Mod.WhyNotSave;
            ImGui.BeginDisabled(why != null);
            if (toButtons && slot.State == null)
                ImGui.SetKeyboardFocusHere();
            if (ImGui.Button(slot.State == null ? "Save here###save" : "Save over it###save", button))
                Mod.WantSave();
            ImGui.EndDisabled();
            if (ImGui.IsItemFocused() && (ImGui.IsKeyPressed(ImGuiKey.LeftArrow) || ImGui.IsKeyPressed(ImGuiKey.GamepadDpadLeft)))
                _focus = true; // (back to the slot it's about, not to the one level with the button)
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(why);
            ImGui.SameLine();
            ImGui.BeginDisabled(slot.State == null);
            if (toButtons && slot.State != null)
                ImGui.SetKeyboardFocusHere();
            if (ImGui.Button("Load", button))
                Mod.WantLoad();
            ImGui.SameLine();
            if (ImGui.Button("Clear", button))
                Mod.WantClear();
            ImGui.EndDisabled();
            ImGui.EndGroup();
            ImGui.TextColored(Faint, $"The game is paused. Press {Mod.KeyOf("overlay")} or Esc to play on.");
        }

        static void Empty(float w, float h)
        {
            const string text = "Empty slot";
            var at = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new V2(w, h));
            var d = ImGui.GetWindowDrawList();
            d.AddRectFilled(at, at + new V2(w, h), ImGui.GetColorU32(ImGuiCol.FrameBg), 4);
            d.AddText(at + (new V2(w, h) - ImGui.CalcTextSize(text)) * 0.5f, ImGui.GetColorU32(Faint), text);
        }

        static void Settings(float em)
        {
            ImGui.SeparatorText("Keyboard shortcuts");
            foreach (var (name, label) in Mod.ShortcutNames)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.Text(label);
                ImGui.SameLine(em * 12);
                if (ImGui.Button((_binding == name ? "Press a key..." : Mod.KeyOf(name).ToString()) + "##" + name, new V2(em * 9, 0)))
                {
                    _binding = name;
                    _refused = null;
                }
            }
            if (_refused != null)
                ImGui.TextColored(new V4(1, 0.75f, 0.2f, 1), _refused);
            else
                ImGui.TextColored(Faint, "Click one, then press its new key. Esc cancels.");
            ImGui.SeparatorText("Controller");
            bool on = Mod.Controller;
            if (ImGui.Checkbox("Controller shortcuts", ref on))
                Mod.Controller = on;
            ImGui.PushStyleColor(ImGuiCol.Text, Faint);
            ImGui.TextWrapped("Click the right stick to load. While holding the right trigger: click the right stick to save, move it left or right to change " +
                              "slots, or up to open this window.");
            ImGui.PopStyleColor();
        }
    }
}
