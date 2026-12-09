using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TmntSavestates
{
    /// <summary>savestates.ini, next to the program (made with these values when there's none).</summary>
    sealed class Settings
    {
        const string Default = @"; TMNT Savestates
; Lines starting with ; are notes. Changes count from the next start.

; The keyboard's keys. The game itself doesn't use F1 to F12.
; (names: F1-F12, Insert, Home, PageUp, NumPad0-NumPad9, Pause ...)
save = F5
load = F9
previous slot = F6
next slot = F7

; The controller: click the right stick to load; hold the right trigger and click the right stick to save; hold the
; right trigger and move the right stick left or right to change slots. on or off
controller = on

; on: controllers go through Steam Input, as when Steam starts the game. The controller shortcuts above may not work then.
steam input = off

; The game's folder, if it isn't found by itself.
game =
";

        readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Settings(string folder)
        {
            Read(Default.Split('\n'));
            string path = Path.Combine(folder, "savestates.ini");
            try
            {
                if (File.Exists(path))
                    Read(File.ReadAllLines(path));
                else
                    File.WriteAllText(path, Default.Replace("\r\n", "\n").Replace("\n", "\r\n"));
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

        public string this[string name] => _values.TryGetValue(name, out var v) ? v : "";
        public bool On(string name) => this[name].Equals("on", StringComparison.OrdinalIgnoreCase);
    }
}
