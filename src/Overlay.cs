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
        static Mod.Save _shown; // (the picked save, as it was left here)
        static Mod.Save _deleting; // (Delete's been clicked once)
        static Mod.Save _renaming;
        static string _newName;
        static bool _nameReady; // (its field has the keyboard)
        static bool _searching, _listOpen, _closeList; // (the search field has it; one of the lists above the saves is open, is to close)
        static int _searchField; // (another number is another field: the keyboard leaves the old one)
        static V2 _centredIn;

        public static bool Open { get; private set; }

        /// <summary>The keys are wanted here, not for the shortcuts.</summary>
        public static bool TakesKeys => Open && (_binding != null || _renaming != null || _searching);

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
                Mod.Say("The overlay couldn't be started (see speedtools.log)");
                return;
            }
            Open = !Open;
            _closing = !Open;
            _binding = _refused = null;
            _deleting = null;
            if (_renaming != null) // (closed with the mouse: the name as far as it's typed)
                Mod.Rename(_renaming, _newName);
            _renaming = null;
            _searching = _listOpen = _closeList = false;
            _searchField++;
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
                Mod.Say("The overlay couldn't be started (see speedtools.log)");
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
            if (_searching || _listOpen)
            {
                if (cancel && _searching)
                {
                    _searchField++;
                    _focus = true;
                }
                _closeList = cancel && _listOpen;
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
            Set(Green, ImGuiCol.CheckMark, ImGuiCol.NavCursor, ImGuiCol.TabSelectedOverline, ImGuiCol.SliderGrab);
            Set(G(1.2f, 1), ImGuiCol.SliderGrabActive);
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
            if (ImGui.Begin("TMNT Speed Tools", ref open, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar |
                                                         ImGuiWindowFlags.NoScrollWithMouse) && ImGui.BeginTabBar("tabs"))
            {
                bool saves = true; // (the saves first, whichever tab it was closed on)
                if (_focus ? ImGui.BeginTabItem("Saves", ref saves, ImGuiTabItemFlags.SetSelected) : ImGui.BeginTabItem("Saves"))
                {
                    Saves(em);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("Characters"))
                {
                    Characters(em);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("Boss"))
                {
                    Boss(em);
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
            float gap = ImGui.GetStyle().ItemSpacing.X;
            bool toSaves = Filters(gap);
            _toFilters = false;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || Gallery.Shown.Exists(s => !Mod.Saves.Contains(s))) // (not under a click)
                Gallery.Arrange();
            var saves = Gallery.Shown;
            if (saves.Count > 0 && !saves.Contains(Mod.Picked)) // (filtered out)
            {
                Mod.Picked = _shown = saves[0];
                _scroll = true;
            }
            if (Mod.Picked != _shown || toSaves && saves.Count > 0) // (a new one, or a shortcut's picked another meanwhile)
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
                ImGui.TextColored(Faint, Mod.Saves.Count == 0 ? "No saves yet." : "No saves match.");
            float w = (float)Math.Floor((ImGui.GetContentRegionAvail().X - gap * (Across - 1)) / Across);
            for (int i = 0; i < saves.Count; i++)
            {
                if (i % Across != 0)
                    ImGui.SameLine();
                toButtons |= Cell(saves[i], i, w, em);
            }
            ImGui.EndChild();
            _shown = Mod.Picked;
            _scroll = false;

            // New save, load, rename, delete
            var button = new V2((ImGui.GetContentRegionAvail().X - gap * 3) / 4, 0);
            bool back = false;
            string why = Mod.WhyNotSave;
            ImGui.BeginDisabled(why != null);
            // (with no saves there's nothing else for Enter or A to mean; ImGui itself only listens to them once the arrows
            // have been used)
            if (ImGui.Button("New save", button) ||
                Mod.Saves.Count == 0 && why == null && !ImGui.GetIO().NavVisible && Entered)
                Mod.WantSave();
            ImGui.EndDisabled();
            back |= ImGui.IsItemFocused();
            Why(why);
            ImGui.SameLine();
            var picked = saves.Contains(Mod.Picked) ? Mod.Picked : null;
            // (online, a guest's buttons are the host's)
            string loadWhy = picked == null ? null : Mod.WhyNotLoad(picked);
            string changeWhy = picked != null && Mod.HostDecides && picked.Session != null ? "In online games the host saves and loads" : null;
            ImGui.BeginDisabled(picked == null || loadWhy != null);
            if (toButtons)
            {
                ImGui.SetKeyboardFocusHere();
                ImGui.SetNavCursorVisible(true);
            }
            if (ImGui.Button("Load", button))
                Mod.WantLoad();
            ImGui.EndDisabled();
            Why(loadWhy);
            back |= ImGui.IsItemFocused();
            ImGui.SameLine();
            ImGui.BeginDisabled(picked == null || changeWhy != null);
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
            Why(changeWhy);
            if (back && saves.Count > 0 && Pressed(ImGuiKey.UpArrow, ImGuiKey.GamepadDpadUp))
                _focus = true; // (up to the picked save)

            ImGui.TextColored(Faint, Mod.Online ? $"Online games don't pause. Press {Mod.KeyOf("overlay")} or Esc to play on."
                                                : $"The game is paused. Press {Mod.KeyOf("overlay")} or Esc to play on.");
            int all = Mod.Saves.Count;
            if (all > 0)
            {
                string count = (saves.Count < all ? $"{saves.Count} of " : "") + (all == 1 ? "1 save" : all + " saves");
                ImGui.SameLine(ImGui.GetWindowWidth() - ImGui.CalcTextSize(count).X - ImGui.GetStyle().WindowPadding.X);
                ImGui.TextColored(Faint, count);
            }
        }

        static bool _toFilters, _scroll;

        // (a disabled button's reason, under the mouse)
        static void Why(string why)
        {
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                Tip(why);
        }

        // (ImGui's SetTooltip reads its text as a printf format: names, some from other players, mustn't be read as one)
        static void Tip(string text)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(text);
            ImGui.EndTooltip();
        }

        // Above the saves: from where, in what order, and what's in their names. Whether the arrows go on from here to the saves
        static bool Filters(float gap)
        {
            float w = (ImGui.GetContentRegionAvail().X - gap * 3) / 4;
            bool here = false;
            _listOpen = false;
            if (_toFilters)
            {
                ImGui.SetKeyboardFocusHere();
                ImGui.SetNavCursorVisible(true);
            }
            if (List("##place", Gallery.Place ?? "All places", w, ref here))
            {
                if (Choice("All places", Gallery.Place == null))
                    Gallery.Place = null;
                foreach (string place in Gallery.Places)
                    if (Choice(place, place == Gallery.Place))
                        Gallery.Place = place;
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            if (List("##order", Gallery.Orders[Gallery.Order], w, ref here))
            {
                for (int i = 0; i < Gallery.Orders.Length; i++)
                    if (Choice(Gallery.Orders[i], i == Gallery.Order))
                    {
                        Gallery.Order = i;
                        _scroll = true;
                    }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            bool entered = ImGui.InputTextWithHint("##search" + _searchField, "Search names", ref Gallery.Search, 60, ImGuiInputTextFlags.EnterReturnsTrue);
            _searching = ImGui.IsItemActive();
            here |= ImGui.IsItemFocused() && !_searching;
            _closeList = false;
            return entered || here && !_listOpen && Pressed(ImGuiKey.DownArrow, ImGuiKey.GamepadDpadDown);
        }

        // (the arrows start from what's chosen now)
        static bool Choice(string label, bool now)
        {
            bool chosen = ImGui.Selectable(label, now);
            if (now)
                ImGui.SetItemDefaultFocus();
            return chosen;
        }

        static bool List(string id, string now, float w, ref bool here)
        {
            ImGui.SetNextItemWidth(w);
            bool open = ImGui.BeginCombo(id, now, ImGuiComboFlags.HeightLarge);
            if (open)
            {
                _listOpen = true;
                if (_closeList)
                    ImGui.CloseCurrentPopup();
            }
            else
                here |= ImGui.IsItemFocused();
            return open;
        }

        // A save: its picture, its name below. Whether the arrows go on from it to the buttons
        static bool Cell(Mod.Save save, int i, float w, float em)
        {
            float edge = (float)Math.Round(em * 0.25f), h = (float)Math.Floor((w - edge * 2) * 9 / 16);
            var size = new V2(w, h + em * 1.4f + edge * 2);
            bool picked = save == Mod.Picked, focus = Focusing && picked; // (the arrows and the D-pad start from the picked one)
            if (focus && _renaming == null)
                ImGui.SetKeyboardFocusHere();
            bool renaming = save == _renaming;
            var at = ImGui.GetCursorScreenPos();
            ImGui.BeginGroup();
            if (renaming)
                ImGui.SetNextItemAllowOverlap();
            // (its box grows by half the spacing, and the D-pad loses its place when that's out of the window)
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, V2.Zero);
            bool clicked = ImGui.Selectable("##" + Mod.Saves.IndexOf(save), picked, ImGuiSelectableFlags.AllowDoubleClick, size);
            ImGui.PopStyleVar();
            if (clicked)
            {
                Mod.Picked = save;
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    Mod.WantLoad();
            }
            if (focus || picked && _scroll)
                ImGui.SetScrollHereY();
            bool down = false;
            if (!focus && _settling == 0 && _renaming == null && ImGui.IsItemFocused()) // (and moving to one picks it)
            {
                Mod.Picked = save;
                if (Entered) // (as a double click does)
                    Mod.WantLoad();
                down = i / Across == (Gallery.Shown.Count - 1) / Across && Pressed(ImGuiKey.DownArrow, ImGuiKey.GamepadDpadDown);
                _toFilters = i < Across && Pressed(ImGuiKey.UpArrow, ImGuiKey.GamepadDpadUp);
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
                        Tip(save.Name);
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

        // Each player on this PC with the characters they could be: one picked, they're that character at once
        static void Characters(float em)
        {
            var players = Roster.Players();
            if (players.Count == 0)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, Faint);
                ImGui.TextWrapped("In an episode, a player can be another character here, right where they are.");
                ImGui.PopStyleColor();
                return;
            }
            foreach (var p in players)
            {
                ImGui.SeparatorText("Player " + (p.PlayerID + 1));
                int at = 0;
                foreach (int c in Roster.Choices(p))
                {
                    if (at++ % 4 != 0)
                        ImGui.SameLine();
                    bool now = c == p.SelectedCharacter;
                    if (now)
                        ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive]);
                    if (ImGui.Button(Roster.Name(c) + "###character" + p.PlayerID + "_" + c, new V2(em * 11, 0)) && !now)
                        Mod.WantCharacter(p, c);
                    if (now)
                        ImGui.PopStyleColor();
                }
            }
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Faint);
            ImGui.TextWrapped("Health, lives and score stay as they are. A character can be changed when it can move, and not in online games.");
            ImGui.PopStyleColor();
        }

        // An episode started at one of its bosses: which, how hard, as whom, and with how much health and ninja power
        static void Boss(float em)
        {
            Bosses.Defaults();
            float label = em * 9, w = em * 22;
            bool here = false;
            _listOpen = false;
            ImGui.SeparatorText("Start at a boss");
            Label("Boss", label);
            const string rush = "Boss rush: every boss, back to back";
            if (List("##boss", Bosses.Rush ? rush : Bosses.All[Bosses.Picked].Label, w, ref here))
            {
                if (Choice(rush, Bosses.Rush))
                    Bosses.Rush = true;
                for (int i = 0; i < Bosses.All.Length; i++)
                    if (Choice(Bosses.All[i].Label, !Bosses.Rush && i == Bosses.Picked))
                    {
                        Bosses.Picked = i;
                        Bosses.Rush = false;
                    }
                ImGui.EndCombo();
            }
            Label("Difficulty", label);
            for (int d = 0; d < 3; d++)
            {
                if (d > 0)
                    ImGui.SameLine();
                if (ImGui.RadioButton(Bosses.Difficulty(d) + "##difficulty" + d, Bosses.Level == d))
                    Bosses.Level = d;
            }
            Label("Character", label);
            if (List("##character", Roster.Name(Bosses.Character), w, ref here))
            {
                foreach (int c in Bosses.Characters())
                    if (Choice(Roster.Name(c) + "##" + c, c == Bosses.Character))
                        Bosses.Character = c;
                ImGui.EndCombo();
            }
            Label("Health", label);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderInt("##health", ref Bosses.Health, 1, Bosses.MaxHealth, "%d of " + Bosses.MaxHealth, ImGuiSliderFlags.AlwaysClamp);
            Label("Ninja power", label);
            ImGui.SetNextItemWidth(w);
            ImGui.SliderInt("##power", ref Bosses.Power, 0, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp);
            _closeList = false;
            ImGui.Spacing();
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + label);
            string why = Bosses.WhyNot;
            ImGui.BeginDisabled(why != null);
            if (ImGui.Button("Start", new V2(em * 9, 0)))
                Mod.WantBoss();
            ImGui.EndDisabled();
            Why(why);
            if (Bosses.RushNow is string going) // (one's going on: how far, and a way out of it)
            {
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Green, going);
                ImGui.SameLine();
                if (ImGui.Button("Stop the rush"))
                    Bosses.StopRush();
            }
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Faint);
            ImGui.TextWrapped("The episode starts in arcade mode just before the boss's arena; the rest of it is skipped. Lives and continues " +
                              "are the difficulty's. Every player on this PC starts with this health and ninja power.");
            if (Bosses.Rush)
                ImGui.TextWrapped($"Boss rush: all {Bosses.All.Length} bosses from Episode 1, each started this way. A second after one's beaten, " +
                                  "the next one loads (the episode clear screens are skipped, but the last). A game over's Continue, or Restart " +
                                  "episode, goes back to the boss you're on. Score and continues carry on through the rush.");
            ImGui.PopStyleColor();
        }

        static void Label(string text, float width)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(text);
            ImGui.SameLine(width);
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
            ImGui.SeparatorText("On the game");
            bool say = Mod.Messages;
            if (ImGui.Checkbox("Show messages", ref say))
                Mod.Messages = say;
            ImGui.PushStyleColor(ImGuiCol.Text, Faint);
            ImGui.TextWrapped("The short lines at the bottom of the picture: saved, loaded, which save is picked, and what didn't work.");
            ImGui.PopStyleColor();
            bool boxes = Mod.ShowHitboxes;
            if (ImGui.Checkbox("Show hitboxes", ref boxes))
                Mod.ShowHitboxes = boxes;
            ImGui.PushStyleColor(ImGuiCol.Text, Faint);
            ImGui.TextWrapped("Red: where something can hit. Blue: where something can be hit. The outlines are each box at the front and back " +
                              "of how far it reaches in depth: two things only touch if those overlap too.");
            ImGui.PopStyleColor();
        }
    }
}
