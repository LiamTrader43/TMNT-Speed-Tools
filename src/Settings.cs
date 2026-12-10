using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TmntSavestates
{
    /// <summary>speedtools.ini, next to the program (made with these values when there's none).</summary>
    sealed class Settings
    {
        const string Default = @"; TMNT Speed Tools
; Most of this can also be changed in the game: F1, Settings.
; Lines starting with ; are notes. Changes count from the next start.

; The keyboard's keys. The game itself doesn't use F1 to F12.
; save makes a new one, load loads the picked one, previous and next slot pick another, restart episode starts the
; episode you're in over, as the world map starts it.
; (names: F1-F12, Insert, Home, PageUp, NumPad0-NumPad9, Pause ...)
save = F5
load = F9
previous slot = F6
next slot = F7
overlay = F1
restart episode = F8

; The controller: click the right stick to load; hold the right trigger and click the right stick to save; hold the
; right trigger and move the right stick left or right to pick another save, or up for the overlay. on or off
controller = on

; The short messages at the bottom of the game's picture (saved, loaded, which save is picked, what didn't work). on or off
messages = on

; The game's hitboxes over it: red where something can hit, blue where something can be hit. on or off
hitboxes = off

; on: controllers go through Steam Input, as when Steam starts the game. The controller shortcuts above may not work then.
steam input = off

; The game's folder, if it isn't found by itself.
game =
";

        readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        readonly string _path;

        public Settings(string folder)
        {
            Read(Default.Split('\n'));
            _path = Path.Combine(folder, "speedtools.ini");
            MoveOld(Path.Combine(folder, "savestates.ini"));
            try
            {
                if (File.Exists(_path))
                    Read(File.ReadAllLines(_path));
                else
                    File.WriteAllText(_path, Default.Replace("\r\n", "\n").Replace("\n", "\r\n"));
            }
            catch (Exception e) { Log.Write("speedtools.ini: " + e.Message); }
        }

        // (the file of the versions called TMNT Savestates, its keys kept)
        void MoveOld(string old)
        {
            try
            {
                if (File.Exists(_path) || !File.Exists(old))
                    return;
                File.Move(old, _path);
                var lines = File.ReadAllLines(_path);
                if (lines.Length > 0 && lines[0].Trim() == "; TMNT Savestates")
                {
                    lines[0] = "; TMNT Speed Tools";
                    File.WriteAllLines(_path, lines);
                }
                Log.Write("savestates.ini is speedtools.ini now");
            }
            catch (Exception e) { Log.Write("savestates.ini: " + e.Message); }
        }

        void Read(IEnumerable<string> lines)
        {
            foreach (var line in lines.Select(l => l.Trim()))
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && line[0] != ';')
                    _values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
        }

        /// <summary>Changes a setting, in the file too: its own line there, the rest of it left alone.</summary>
        public void Set(string name, string value)
        {
            _values[name] = value;
            try
            {
                var lines = File.Exists(_path) ? File.ReadAllLines(_path).ToList() : new List<string>();
                int at = lines.FindIndex(l => l.IndexOf('=') > 0 && !l.TrimStart().StartsWith(";") &&
                                              l.Substring(0, l.IndexOf('=')).Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
                if (at >= 0)
                    lines[at] = $"{name} = {value}";
                else
                    lines.Add($"{name} = {value}");
                File.WriteAllLines(_path, lines);
            }
            catch (Exception e) { Log.Write("speedtools.ini: " + e.Message); }
        }

        public string this[string name] => _values.TryGetValue(name, out var v) ? v : "";
        public bool On(string name) => this[name].Equals("on", StringComparison.OrdinalIgnoreCase);
    }
}
