using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TmntSavestates;

// Savestates in files, from one run of the game to another (src\Disk.cs):
// --disk-save <frame> --disk-file <file>: a state at that frame, written to the file; the run goes on as recorded
// --disk-load <file>: in this run, as soon as the stage is there, the file's state loaded; the run goes on from the frame it
// was made at, every frame checked against the recording
static partial class Runner
{
    static bool _diskDone;

    static void DiskAfterUpdate()
    {
        if (_diskDone || _stageTicks != 1 || _stageFrame < 0 || !Savestate.CanSave)
            return;
        if (Opt("disk-save") is string at && _stageFrame >= int.Parse(at))
        {
            _diskDone = true;
            var w = Stopwatch.StartNew();
            var state = Savestate.Make();
            long made = w.ElapsedMilliseconds;
            string unknown;
            using (var f = File.Create(Opt("disk-file")))
                unknown = state.Write(f, DiskCounters());
            Console.WriteLine($"f{_stageFrame}: state made in {made} ms, written in {w.ElapsedMilliseconds - made} ms: {new FileInfo(Opt("disk-file")).Length / 1024} KB, " +
                              $"{state.Objects} objects");
            Console.WriteLine("  what the file can't name: " + (unknown == "" ? "nothing" : unknown));
            state.Drop();
        }
        else if (Opt("disk-load") is string file)
        {
            _diskDone = true;
            var w = Stopwatch.StartNew();
            Savestate.FromDisk d;
            using (var f = File.OpenRead(file))
                d = Savestate.Read(f);
            long read = w.ElapsedMilliseconds;
            Savestate.Load(d, Console.WriteLine);
            Console.WriteLine($"f{_stageFrame}: the file read in {read} ms, loaded in {w.ElapsedMilliseconds - read} ms");
            SetDiskCounters(d.Extra);
            Console.WriteLine($"  now at f{_stageFrame}");
        }
    }

    static Dictionary<string, long> DiskCounters()
    {
        var c = new Dictionary<string, long>();
        foreach (var n in _counters)
        {
            var v = F(n).GetValue(null);
            c[n] = v is bool b ? (b ? 1 : 0) : Convert.ToInt64(v);
        }
        c["twister"] = Twister.Frame;
        c["count"] = Twister.Count;
        c["audio"] = GameTimeAudio.Frame;
        return c;
    }

    static void SetDiskCounters(Dictionary<string, long> c)
    {
        foreach (var n in _counters)
        {
            var f = F(n);
            f.SetValue(null, f.FieldType == typeof(bool) ? (object)(c[n] != 0) : Convert.ChangeType(c[n], f.FieldType));
        }
        Twister.Frame = (int)c["twister"];
        Twister.Count = c["count"];
        GameTimeAudio.Frame = (int)c["audio"];
    }
}
