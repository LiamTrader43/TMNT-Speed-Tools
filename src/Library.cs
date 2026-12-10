using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Paris.Engine.Context;
using Paris.Game;

namespace TmntSavestates
{
    /// <summary>The saves folder, next to the program: every save made offline is kept there as a file, and the ones there
    /// are listed when the game starts, to load in any later run of it.</summary>
    static class Library
    {
        const uint Magic = 0x5353_4D54; // ("TMSS")
        const int Version = 1;
        const string Extension = ".tmsave";
        const int PictureWidth = 480;

        public static string Folder => Path.Combine(Log.Folder, "saves");

        /// <summary>Where a save was made: the game is taken there before it's loaded.</summary>
        internal sealed class Where
        {
            public string[] Contexts; // (the places' kinds: a stage, a menu)
            public string Stage; // (Stage01)
            public int Mode, Difficulty;
            public bool Custom;
            public byte[] Characters; // (each player's)

            public static Where Now()
            {
                var info = GameInfo.Singleton;
                return new Where
                {
                    Contexts = Content.Contexts().Select(c => c.GetType().FullName).ToArray(),
                    Stage = ContextManager.Singleton.CurrentContext is Paris.Game.System.Stage ? info.CurrentStageData?.Name : null,
                    Mode = (int)info.GameMode, Difficulty = (int)info.DifficultySetting, Custom = info.IsCustomGameMode,
                    Characters = Players().Select(p => p.SelectedCharacter).ToArray(),
                };
            }

            static IEnumerable<Paris.Game.System.GamePlayerInfo> Players() =>
                Paris.Engine.System.PlayerManager.Singleton.Players.OfType<Paris.Game.System.GamePlayerInfo>().Where(p => p.IsLocalPlayer);

            /// <summary>The game is there now.</summary>
            public bool Here()
            {
                var now = Now();
                return now.Contexts.SequenceEqual(Contexts) && now.Stage == Stage && now.Mode == Mode && now.Characters.SequenceEqual(Characters);
            }

            /// <summary>Takes the game there (an episode, as the world map starts one). Why it can't (null: on its way).</summary>
            public string Go()
            {
                if (Stage == null)
                    return "Go to where it was made first, then load it";
                var players = Players().ToList();
                if (players.Count != Characters.Length)
                    return $"It was made with {Characters.Length} player{(Characters.Length == 1 ? "" : "s")}: join with as many first";
                var stage = Paris.Game.System.StageList.Singleton.GetStageDataByName(Stage);
                if (stage == null || !Enum.IsDefined(typeof(GameMode), Mode) || !Enum.IsDefined(typeof(Paris.Engine.Game.Data.Difficulty), Difficulty))
                    return "This save is from somewhere this game doesn't have";
                var info = GameInfo.Singleton;
                info.GameMode = (GameMode)Mode;
                info.IsCustomGameMode = Custom;
                info.DifficultySetting = (Paris.Engine.Game.Data.Difficulty)Difficulty;
                if (info.GameMode == GameMode.Arcade)
                    info.ResetArcade();
                for (int i = 0; i < players.Count; i++)
                    players[i].SelectedCharacter = Characters[i];
                Log.Write($"disk: going to {Stage} for a save");
                Paris.Game.System.StageList.Singleton.SwitchToStage(stage);
                return null;
            }

            public void Write(BinaryWriter w)
            {
                w.Write(Contexts.Length);
                foreach (var c in Contexts)
                    w.Write(c);
                w.Write(Stage != null);
                if (Stage != null)
                    w.Write(Stage);
                w.Write(Mode);
                w.Write(Difficulty);
                w.Write(Custom);
                w.Write(Characters.Length);
                w.Write(Characters);
            }

            public static Where Read(BinaryReader r)
            {
                var w = new Where { Contexts = new string[Count(r, 64)] };
                for (int i = 0; i < w.Contexts.Length; i++)
                    w.Contexts[i] = Text(r, 512);
                w.Stage = r.ReadBoolean() ? Text(r, 256) : null;
                w.Mode = r.ReadInt32();
                w.Difficulty = r.ReadInt32();
                w.Custom = r.ReadBoolean();
                w.Characters = r.ReadBytes(Count(r, 8));
                return w;
            }
        }

        static int Count(BinaryReader r, int most)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > most)
                throw new DiskException("not a save (" + n + ")");
            return n;
        }

        // (a BinaryWriter text, refused past most characters)
        static string Text(BinaryReader r, int most)
        {
            int length = 0;
            for (int shift = 0; ; shift += 7)
            {
                if (shift > 28)
                    throw new DiskException("not a save");
                byte b = r.ReadByte();
                length |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    break;
            }
            if (length < 0 || length > most * 4)
                throw new DiskException("not a save (a name too long)");
            var bytes = r.ReadBytes(length);
            if (bytes.Length != length)
                throw new EndOfStreamException();
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        /// <summary>A save's file: what's shown of it, and where its state starts.</summary>
        sealed class Head
        {
            public string Name, Place;
            public double Time;
            public long Made;
            public Where Where;
            public int Width, Height;
            public byte[] Pixels;
            public long StateAt;
        }

        static Head ReadHead(Stream s, bool picture)
        {
            var r = new BinaryReader(s);
            if (r.ReadUInt32() != Magic)
                throw new DiskException("not a save");
            if (r.ReadInt32() != Version)
                throw new DiskException("made by another version of TMNT Speed Tools");
            var h = new Head { Name = Text(r, 200), Place = Text(r, 200), Time = r.ReadDouble(), Made = r.ReadInt64(), Where = Where.Read(r) };
            h.Width = r.ReadInt32();
            h.Height = r.ReadInt32();
            int packed = r.ReadInt32();
            if (h.Width < 0 || h.Height < 0 || h.Width > 4096 || h.Height > 4096 || packed < 0 || packed > 64 << 20)
                throw new DiskException("not a save (its picture)");
            long pictureAt = s.Position;
            if (picture && h.Width * h.Height > 0)
            {
                h.Pixels = new byte[h.Width * h.Height * 4];
                using (var z = new DeflateStream(new MemoryStream(r.ReadBytes(packed)), CompressionMode.Decompress))
                    for (int at = 0, n; at < h.Pixels.Length; at += n)
                        if ((n = z.Read(h.Pixels, at, h.Pixels.Length - at)) == 0)
                            throw new DiskException("not a save (its picture)");
            }
            s.Position = pictureAt + packed;
            h.StateAt = s.Position;
            return h;
        }

        static void WriteHead(Stream s, Mod.Save save, Where where, int width, int height, byte[] pixels)
        {
            var w = new BinaryWriter(s);
            w.Write(Magic);
            w.Write(Version);
            w.Write(save.Name);
            w.Write(save.Place);
            w.Write(save.Time);
            w.Write(save.Made);
            where.Write(w);
            w.Write(width);
            w.Write(height);
            var packed = new MemoryStream();
            if (pixels != null)
                using (var z = new DeflateStream(packed, CompressionLevel.Fastest, true))
                    z.Write(pixels, 0, pixels.Length);
            w.Write((int)packed.Length);
            packed.WriteTo(s);
            w.Flush();
        }

        // ---- Keeping one ----

        /// <summary>The save just made, into a file: what it needs of the game now, the writing on another thread.</summary>
        public static void Keep(Mod.Save save)
        {
            var writer = save.State.ForDisk();
            var where = Where.Now();
            save.Where = where;
            var (fullWidth, fullHeight, full) = Pixels(save.Picture);
            Directory.CreateDirectory(Folder);
            save.File = Path.Combine(Folder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff") + Extension);
            string file = save.File;
            save.Writing = Task.Run(() =>
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                var (width, height, pixels) = Small(fullWidth, fullHeight, full);
                string unknown;
                using (var s = File.Create(file + ".part"))
                {
                    WriteHead(s, save, where, width, height, pixels);
                    unknown = writer.Run(s, null);
                }
                File.Move(file + ".part", file);
                Log.Write($"kept {save.Name} in {Path.GetFileName(file)}: {new FileInfo(file).Length / 1024} KB in {w.ElapsedMilliseconds} ms" +
                          (unknown == "" ? "" : "; this run's own: " + unknown.Split(',').Length + " kinds"));
            }).ContinueWith(t =>
            {
                if (t.Exception != null)
                {
                    Log.Write("couldn't keep " + save.Name + ": " + t.Exception.InnerException);
                    save.File = null;
                }
            });
        }

        // (on the game's thread: a texture is read there)
        static (int, int, Color[]) Pixels(Texture2D picture)
        {
            if (picture == null)
                return (0, 0, null);
            var from = new Color[picture.Width * picture.Height];
            picture.GetData(from);
            return (picture.Width, picture.Height, from);
        }

        // The picture at the game's own size (what the overlay shows of it is smaller still)
        static (int, int, byte[]) Small(int w, int h, Color[] from)
        {
            if (from == null)
                return (0, 0, null);
            int sw = Math.Min(PictureWidth, w), sh = Math.Max(1, h * sw / w);
            var to = new byte[sw * sh * 4];
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < sw; x++)
                {
                    int x0 = x * w / sw, x1 = Math.Max(x0 + 1, (x + 1) * w / sw), y0 = y * h / sh, y1 = Math.Max(y0 + 1, (y + 1) * h / sh);
                    int r = 0, g = 0, b = 0, n = 0;
                    for (int yy = y0; yy < y1; yy++)
                        for (int xx = x0; xx < x1; xx++)
                        {
                            var c = from[yy * w + xx];
                            r += c.R;
                            g += c.G;
                            b += c.B;
                            n++;
                        }
                    int at = (y * sw + x) * 4;
                    to[at] = (byte)(r / n);
                    to[at + 1] = (byte)(g / n);
                    to[at + 2] = (byte)(b / n);
                    to[at + 3] = 255;
                }
            return (sw, sh, to);
        }

        // ---- The ones from before ----

        /// <summary>Every save in the folder, the oldest first (their pictures made on the game's thread).</summary>
        public static List<Mod.Save> List(GraphicsDevice device)
        {
            var found = new List<Mod.Save>();
            if (!Directory.Exists(Folder))
                return found;
            foreach (var part in Directory.GetFiles(Folder, "*" + Extension + ".part"))
                try { File.Delete(part); } // (a save that wasn't finished when the game closed)
                catch (Exception) { }
            foreach (var file in Directory.GetFiles(Folder, "*" + Extension))
                try
                {
                    Head h;
                    using (var s = File.OpenRead(file))
                        h = ReadHead(s, true);
                    Texture2D picture = null;
                    if (h.Pixels != null)
                    {
                        picture = new Texture2D(device, h.Width, h.Height, false, SurfaceFormat.Color);
                        picture.SetData(h.Pixels);
                    }
                    found.Add(new Mod.Save { Name = h.Name, Place = h.Place, Time = h.Time, Made = h.Made, Where = h.Where, Picture = picture, File = file });
                }
                catch (Exception e) { Log.Write($"{Path.GetFileName(file)} isn't a save that can be shown: {e.Message}"); }
            return found.OrderBy(s => s.Made).ToList();
        }

        /// <summary>A save's state, read from its file.</summary>
        public static Savestate.FromDisk Read(Mod.Save save)
        {
            save.Writing?.Wait();
            using (var s = File.OpenRead(save.File))
            {
                var h = ReadHead(s, false);
                s.Position = h.StateAt;
                return Savestate.Read(s);
            }
        }

        /// <summary>Its new name, in its file too.</summary>
        public static void Renamed(Mod.Save save)
        {
            if (save.File == null)
                return;
            var before = save.Writing ?? Task.CompletedTask;
            save.Writing = before.ContinueWith(_ =>
            {
                if (save.File == null || !File.Exists(save.File))
                    return;
                string file = save.File;
                using (var from = File.OpenRead(file))
                using (var to = File.Create(file + ".part"))
                {
                    var h = ReadHead(from, true);
                    WriteHead(to, save, h.Where, h.Width, h.Height, h.Pixels);
                    from.Position = h.StateAt;
                    from.CopyTo(to);
                }
                File.Delete(file);
                File.Move(file + ".part", file);
            });
        }

        /// <summary>Its file to the Recycle Bin.</summary>
        public static void Deleted(Mod.Save save)
        {
            if (save.File == null)
                return;
            var before = save.Writing ?? Task.CompletedTask;
            string file = save.File;
            save.File = null;
            before.ContinueWith(_ =>
            {
                try
                {
                    if (File.Exists(file))
#if SELFTEST
                        File.Delete(file); // (a test's saves don't go to the Recycle Bin)
#else
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
#endif
                }
                catch (Exception e) { Log.Write("couldn't delete " + file + ": " + e.Message); }
            });
        }
    }
}
