using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// A take from the port's demo build (port/make_demo_build.py: TKDM v1): what the stage's load started from, the events
// between frames (the game halted: the pause menu's), and every frame's input and the port's state after it.
sealed class Take
{
    public sealed class Generator
    {
        public uint[] Mt = new uint[624];
        public int Mti;
    }

    public sealed class Event
    {
        public int Frame, IdleTicks, Shake, Rng;
    }

    // (version 3: the demo bot's health cuts when it was stuck: at that frame, before the stage ticked, the enemy of that
    // name lost that much health by Character.HurtDirect, from hpBefore)
    public sealed class Hurt
    {
        public int Frame, Amount, HpBefore;
        public string Name;
    }

    public sealed class Frame
    {
        public uint Held, Down;
        public float Sx, Sy;
        public float AnalogX, AnalogY, DigitalX, DigitalY, AnalogPressedX, AnalogPressedY, DigitalPressedX, DigitalPressedY;
        public int InHeld, InPressed;
        public float X, Y, Z;
        public int Mti, Hp, State, Score, Lives;
    }

    public string StagePath, Character;
    public int Palette, Difficulty, ContinuesLeft, Score, Lives;
    public bool Carry, DisableShake, Story;
    public Generator RngAtLoad, RngAtStart;
    public int TakeFrom;
    public readonly List<Event> Events = new List<Event>();
    public readonly List<Generator> Rngs = new List<Generator>();
    public readonly List<Frame> Frames = new List<Frame>();
    public readonly List<Hurt> Hurts = new List<Hurt>();
    public int StoryPowerLevel, StoryScore, SurvivalSeed;
    public bool ForceClassicPalette, Survival;

    // (the stage list's name: Stage_01/... -> Stage01)
    public string StageName
    {
        get
        {
            if (Survival)
                return "Survival";
            var m = Regex.Match(StagePath, @"Stage_(\d+)");
            return m.Success ? "Stage" + m.Groups[1].Value : throw new InvalidDataException("no stage in " + StagePath);
        }
    }

    static Generator ReadGenerator(BinaryReader r)
    {
        var g = new Generator();
        for (int i = 0; i < 624; i++)
            g.Mt[i] = r.ReadUInt32();
        g.Mti = r.ReadInt32();
        return g;
    }

    static string Text(BinaryReader r, int size)
    {
        var b = r.ReadBytes(size);
        int n = Array.IndexOf(b, (byte)0);
        return Encoding.ASCII.GetString(b, 0, n < 0 ? size : n);
    }

    public Take(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadUInt32() != 0x4D444B54u)
            throw new InvalidDataException(path + " isn't a take (TKDM)");
        int version = r.ReadInt32();
        if (version < 1 || version > 4)
            throw new InvalidDataException($"{path}: take version {version}, expected 1 to 4");
        StagePath = Text(r, 64);
        Character = Text(r, 16);
        Palette = r.ReadInt32();
        Difficulty = r.ReadInt32();
        ContinuesLeft = r.ReadInt32();
        Carry = r.ReadInt32() != 0;
        Score = r.ReadInt32();
        Lives = r.ReadInt32();
        DisableShake = r.ReadInt32() != 0;
        int mode = r.ReadInt32(); // (0 arcade, 1 story, 2 survival: the demo bot's survival takes)
        Story = mode == 1;
        Survival = mode == 2;
        RngAtLoad = ReadGenerator(r);
        RngAtStart = ReadGenerator(r);
        TakeFrom = r.ReadInt32();
        int frames = r.ReadInt32(), events = r.ReadInt32(), rngs = r.ReadInt32();
        for (int i = 0; i < events; i++)
            Events.Add(new Event { Frame = r.ReadInt32(), IdleTicks = r.ReadInt32(), Shake = r.ReadInt32(), Rng = r.ReadInt32() });
        for (int i = 0; i < rngs; i++)
            Rngs.Add(ReadGenerator(r));
        for (int i = 0; i < frames; i++)
            Frames.Add(new Frame
            {
                Held = r.ReadUInt32(), Down = r.ReadUInt32(), Sx = r.ReadSingle(), Sy = r.ReadSingle(),
                AnalogX = r.ReadSingle(), AnalogY = r.ReadSingle(), DigitalX = r.ReadSingle(), DigitalY = r.ReadSingle(),
                AnalogPressedX = r.ReadSingle(), AnalogPressedY = r.ReadSingle(), DigitalPressedX = r.ReadSingle(), DigitalPressedY = r.ReadSingle(),
                InHeld = r.ReadInt32(), InPressed = r.ReadInt32(),
                X = r.ReadSingle(), Y = r.ReadSingle(), Z = r.ReadSingle(),
                Mti = r.ReadInt32(), Hp = r.ReadInt32(), State = r.ReadInt32(), Score = r.ReadInt32(), Lives = r.ReadInt32(),
            });
        if (version >= 2)
        {
            int draws = r.ReadInt32();
            var raw = new List<(int, int)>();
            for (int i = 0; i < draws; i++)
                raw.Add((r.ReadInt32(), r.ReadInt32()));
            int sites = r.ReadInt32();
            var names = new List<string>();
            for (int i = 0; i < sites; i++)
                names.Add(Text(r, 64));
            foreach (var (frame, site) in raw)
                Draws.Add((frame, site < names.Count ? names[site] : "?"));
        }
        if (version >= 3)
        {
            int hurts = r.ReadInt32();
            for (int i = 0; i < hurts; i++)
                Hurts.Add(new Hurt { Frame = r.ReadInt32(), Amount = r.ReadInt32(), HpBefore = r.ReadInt32(), Name = Text(r, version >= 4 ? 96 : 48) });
            // (then, from the story builds on: the story hero's power level and score, the Force classic palette option)
            if (r.BaseStream.Length - r.BaseStream.Position >= 12)
            {
                StoryPowerLevel = r.ReadInt32();
                StoryScore = r.ReadInt32();
                ForceClassicPalette = r.ReadInt32() != 0;
            }
            if (r.BaseStream.Length - r.BaseStream.Position >= 4) // (a survival take's: SurvivalInfo's seed)
                SurvivalSeed = r.ReadInt32();
        }
    }

    // (version 2: every random draw of the port's since its load began: its frame (-1: the load) and call site)
    public readonly List<(int Frame, string Site)> Draws = new List<(int, string)>();
}
