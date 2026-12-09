using System;
using System.Linq;
using ImGuiNET;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using V2 = System.Numerics.Vector2;
using V4 = System.Numerics.Vector4;

namespace TmntSavestates
{
    /// <summary>The window over the game: the saves and the settings. The game stands still while it's open.</summary>
    static class Overlay
    {
        static ImGuiScreen _screen;
        static bool _failed, _closing, _focus, _oldBack;
        static float _styledFor; // (the text's size)
        static string _binding, _refused; // (the shortcut waiting for its new key; why the last one wasn't taken)
        static KeyboardState _oldKeys;
        static int _settling; // (frames until ImGui's focus is where _focus put it)
        static int _shown = -1; // (the picked save, as it was left here)
        static Mod.Save _deleting; // (Delete's been clicked once)
        static Mod.Save _renaming;
        static string _newName;
        static bool _nameReady; // (its field has the keyboard)
        static V2 _centredIn;

        public static bool Open { get; private set; }

        /// <summary>The keys are wanted here, not for the shortcuts.</summary>
        public static bool TakesKeys => Open && (_binding != null || _renaming != null);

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
            _deleting = null;
            if (_renaming != null) // (closed with the mouse: the name as far as it's typed)
                Mod.Rename(_renaming, _newName);
            _renaming = null;
            if (!Open)
                _screen?.Leave();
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
            if (_renaming != null)
            {
                if (cancel)
                {
                    _renaming = null;
                    _focus = true;
                }
                return;
            }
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
            ImGui.SetNextWindowSize(new V2(em * 48, em * 32), ImGuiCond.Always);
            var screen = ImGui.GetIO().DisplaySize;
            if (screen != _centredIn) // (the first time, and when the game's window has another size; else where it was left)
                ImGui.SetNextWindowPos(screen * 0.5f, ImGuiCond.Always, new V2(0.5f, 0.5f));
            _centredIn = screen;
            bool open = true;
            if (ImGui.Begin("TMNT Savestates", ref open, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar |
                                                         ImGuiWindowFlags.NoScrollWithMouse) && ImGui.BeginTabBar("tabs"))
            {
                bool saves = true; // (the saves first, whichever tab it was closed on)
                if (_focus ? ImGui.BeginTabItem("Saves", ref saves, ImGuiTabItemFlags.SetSelected) : ImGui.BeginTabItem("Saves"))
                {
                    Saves(em);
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

        const int Across = 4;
        const int Settling = 5;
        static bool Focusing => _settling > Settling - 2; // (asked for twice: ImGui doesn't hear it in a window's first frame)

        // (held down, the arrows go on; Enter and A don't)
        static bool Pressed(ImGuiKey key, ImGuiKey button) => ImGui.IsKeyPressed(key) || ImGui.IsKeyPressed(button);
        static bool Entered => ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.GamepadFaceDown, false);

        static void Saves(float em)
        {
            var saves = Mod.Saves;
            if (Mod.Current != _shown) // (a new one, or a shortcut's picked another meanwhile)
                _focus = true;
            if (_focus)
                _settling = Settling;
            else if (_settling > 0)
                _settling--;
            _focus = false;
            bool toButtons = false;

            float bottom = ImGui.GetFrameHeight() + ImGui.GetTextLineHeight() + ImGui.GetStyle().ItemSpacing.Y * 2;
            ImGui.BeginChild("saves", new V2(0, -bottom));
            if (saves.Count == 0)
                ImGui.TextColored(Faint, "No saves yet.");
            float gap = ImGui.GetStyle().ItemSpacing.X, w = (float)Math.Floor((ImGui.GetContentRegionAvail().X - gap * (Across - 1)) / Across);
            for (int i = 0; i < saves.Count; i++)
            {
                if (i % Across != 0)
                    ImGui.SameLine();
                toButtons |= Cell(saves[i], i, w, em);
            }
            ImGui.EndChild();
            _shown = Mod.Current;

            // New save, load, rename, delete
            var button = new V2((ImGui.GetContentRegionAvail().X - gap * 3) / 4, 0);
            bool back = false;
            string why = Mod.WhyNotSave;
            ImGui.BeginDisabled(why != null);
            // (with no saves there's nothing else for Enter or A to mean; ImGui itself only listens to them once the arrows
            // have been used)
            if (ImGui.Button("New save", button) ||
                saves.Count == 0 && why == null && !ImGui.GetIO().NavVisible && Entered)
                Mod.WantSave();
            ImGui.EndDisabled();
            back |= ImGui.IsItemFocused();
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(why);
            ImGui.SameLine();
            var picked = Mod.Current >= 0 ? saves[Mod.Current] : null;
            ImGui.BeginDisabled(picked == null);
            if (toButtons)
            {
                ImGui.SetKeyboardFocusHere();
                ImGui.SetNavCursorVisible(true);
            }
            if (ImGui.Button("Load", button))
                Mod.WantLoad();
            back |= ImGui.IsItemFocused();
            ImGui.SameLine();
            if (ImGui.Button("Rename", button))
            {
                _renaming = picked;
                _newName = picked.Name;
                _nameReady = false;
                _settling = Settling; // (and into view, if it's been scrolled away)
            }
            back |= ImGui.IsItemFocused();
            ImGui.SameLine();
            if (_deleting != picked)
                _deleting = null;
            if (ImGui.Button(_deleting != null ? "Click again to delete###delete" : "Delete###delete", button))
            {
                if (_deleting != null)
                    Mod.WantDelete();
                _deleting = _deleting == null ? picked : null;
            }
            back |= ImGui.IsItemFocused();
            ImGui.EndDisabled();
            if (back && saves.Count > 0 && Pressed(ImGuiKey.UpArrow, ImGuiKey.GamepadDpadUp))
                _focus = true; // (up to the picked save)

            ImGui.TextColored(Faint, $"The game is paused. Press {Mod.KeyOf("overlay")} or Esc to play on.");
            if (saves.Count > 0)
            {
                string count = saves.Count == 1 ? "1 save" : saves.Count + " saves";
                ImGui.SameLine(ImGui.GetWindowWidth() - ImGui.CalcTextSize(count).X - ImGui.GetStyle().WindowPadding.X);
                ImGui.TextColored(Faint, count);
            }
        }

        // A save: its picture, its name below. Whether the arrows go on from it to the buttons
        static bool Cell(Mod.Save save, int i, float w, float em)
        {
            float edge = (float)Math.Round(em * 0.25f), h = (float)Math.Floor((w - edge * 2) * 9 / 16);
            var size = new V2(w, h + em * 1.4f + edge * 2);
            bool focus = Focusing && i == Mod.Current; // (the arrows and the D-pad start from the picked one)
            if (focus && _renaming == null)
                ImGui.SetKeyboardFocusHere();
            bool renaming = save == _renaming;
            var at = ImGui.GetCursorScreenPos();
            ImGui.BeginGroup();
            if (renaming)
                ImGui.SetNextItemAllowOverlap();
            // (its box grows by half the spacing, and the D-pad loses its place when that's out of the window)
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, V2.Zero);
            bool clicked = ImGui.Selectable("##" + i, i == Mod.Current, ImGuiSelectableFlags.AllowDoubleClick, size);
            ImGui.PopStyleVar();
            if (clicked)
            {
                Mod.Current = i;
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    Mod.WantLoad();
            }
            if (focus)
                ImGui.SetScrollHereY();
            bool down = false;
            if (!focus && _settling == 0 && _renaming == null && ImGui.IsItemFocused()) // (and moving to one picks it)
            {
                Mod.Current = i;
                if (Entered) // (as a double click does)
                    Mod.WantLoad();
                down = i / Across == (Mod.Saves.Count - 1) / Across && Pressed(ImGuiKey.DownArrow, ImGuiKey.GamepadDpadDown);
            }
            bool hovered = ImGui.IsItemHovered();
            if (ImGui.IsItemVisible() || renaming)
            {
                var d = ImGui.GetWindowDrawList();
                var corner = at + new V2(edge, edge);
                if (save.Picture != null)
                    d.AddImage(_screen.Name(save.Picture), corner, corner + new V2(w - edge * 2, h));
                if (renaming)
                    NameField(save, corner + new V2(0, h), w - edge * 2);
                else
                {
                    string name = Fit(save.Name, w - edge * 2);
                    d.AddText(corner + new V2((float)Math.Floor((w - edge * 2 - ImGui.CalcTextSize(name).X) / 2), h + em * 0.2f),
                        ImGui.GetColorU32(ImGuiCol.Text), name);
                    if (hovered && name != save.Name) // (cut short: all of it)
                        ImGui.SetTooltip(save.Name.Replace("%", "%%"));
                }
            }
            ImGui.EndGroup();
            return down;
        }

        // The name's being typed, where it's shown: Enter or a click elsewhere keeps it, Escape (TakeKeys) doesn't
        static void NameField(Mod.Save save, V2 at, float w)
        {
            ImGui.SetCursorScreenPos(at);
            ImGui.SetNextItemWidth(w);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new V2(ImGui.GetStyle().FramePadding.X, ImGui.GetFontSize() * 0.15f));
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new V4(0, 0, 0, 0.75f));
            if (!_nameReady)
                ImGui.SetKeyboardFocusHere();
            bool entered = ImGui.InputText("##name", ref _newName, 60, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();
            _nameReady |= ImGui.IsItemActive();
            if (!entered && !(_nameReady && ImGui.IsItemDeactivated()))
                return;
            Mod.Rename(save, _newName);
            _renaming = null;
            _focus = entered; // (a click elsewhere is for what's there)
        }

        static string Fit(string text, float width)
        {
            if (ImGui.CalcTextSize(text).X <= width)
                return text;
            while (text.Length > 1 && ImGui.CalcTextSize(text + "...").X > width)
                text = text.Substring(0, text.Length - 1);
            return text + "...";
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
            ImGui.TextWrapped("Click the right stick to load. While holding the right trigger: click the right stick for a new save, move it left or right " +
                              "to pick another, or up to open this window.");
            ImGui.PopStyleColor();
        }
    }
}
