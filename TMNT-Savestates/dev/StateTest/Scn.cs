using System;
using System.Collections.Generic;
using System.IO;

// TMNTExtract's stage oracle recording (TSCN v3, SceneTrace.Recorder): per frame, the scripted player's input, the
// camera, the random draws so far, the camera blocks, the wave objects and every character's state.
sealed class Scn
{
    public const int CharFloats = 31;

    public sealed class Frame
    {
        public float[] Row;
        public float AnalogX, AnalogY, DigitalX, DigitalY, AnalogPressedX, AnalogPressedY, DigitalPressedX, DigitalPressedY;
        public int Held, Pressed;
        public float CamX, CamY;
        public long Draws;
        public int CharStart, CharCount; // (Row[CharStart + k * CharFloats ...])
    }

    public readonly List<Frame> Frames = new List<Frame>();
    public readonly List<string> Types = new List<string>();

    public Scn(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadUInt32() != 0x4E435354u)
            throw new InvalidDataException(path + " isn't a TSCN file");
        int version = r.ReadInt32();
        if (version != 3)
            throw new InvalidDataException(path + ": TSCN version " + version + ", expected 3");
        r.ReadSingle(); r.ReadSingle(); r.ReadSingle(); // (the forced spawn)
        int n = r.ReadInt32();
        for (int f = 0; f < n; f++)
        {
            int len = r.ReadInt32();
            var row = new float[len];
            for (int i = 0; i < len; i++)
                row[i] = r.ReadSingle();
            var fr = new Frame
            {
                Row = row,
                AnalogX = row[0], AnalogY = row[1], DigitalX = row[2], DigitalY = row[3],
                AnalogPressedX = row[4], AnalogPressedY = row[5], DigitalPressedX = row[6], DigitalPressedY = row[7],
                Held = (int)row[8], Pressed = (int)row[9], CamX = row[10], CamY = row[11], Draws = (long)row[16],
            };
            int p = 17;
            int blocks = (int)row[p++];
            p += blocks * 4;
            int waves = (int)row[p++];
            p += waves * 3;
            fr.CharCount = (int)row[p++];
            fr.CharStart = p;
            Frames.Add(fr);
        }
        int types = r.ReadInt32();
        for (int i = 0; i < types; i++)
            Types.Add(r.ReadString());
    }
}
