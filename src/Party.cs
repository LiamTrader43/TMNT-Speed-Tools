using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Xna.Framework.Audio;
using Paris.Engine.System;
using Paris.Engine.System.Networking;

namespace TmntSavestates
{
    /// <summary>Savestates in online co-op. Every player runs this program and the host decides: each save, load, new name
    /// and deletion the host makes, every player's copy makes at the same time, on its own game (a save a moment after the
    /// host's; what differs, the host's game corrects as it always does). The messages go through the game's own connection,
    /// as a packet of their own after the game's.</summary>
    static class Party
    {
        const string Version = "2"; // (another one when the messages change: copies that differ don't work together)

        enum Kind : byte { Hello = 1, Save, Saved, Load, Rename, Delete, Trouble }

        static byte _packetType = byte.MaxValue;
        static readonly Dictionary<int, string> _hellos = new Dictionary<int, string>(); // (each other PC's version)
        static readonly HashSet<int> _greeted = new HashSet<int>();
        static readonly HashSet<int> _present = new HashSet<int>(); // (the other PCs last update)
        static readonly Queue<Action> _waiting = new Queue<Action>(); // (what's asked of this game, done before its next update)
        static string _session;
        static int _nextId = 1;

        // What another PC may send: short texts, read only within its message; more than this a second is dropped
        const int NameLength = 60, TextLength = 120, MostPerSecond = 30, MostSavesAsked = 500;
        const double Between = 0.1; // (seconds, at least, between the host's saves and loads here)
        static readonly Dictionary<int, (long second, int count)> _rate = new Dictionary<int, (long, int)>();
        static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        static double _lastAsked = double.MinValue, _nextHellos;
        static int _savesAsked;

        static NetworkManager Net => NetworkManagerBase.Singleton;

        /// <summary>In an online game's lobby (maybe alone): the game mustn't stand still, its connection would.</summary>
        public static bool Connected => Net != null && Net.IsConnected;

        /// <summary>In an online game with other PCs.</summary>
        public static bool Online => Net != null && Net.IsConnected && Others.Any();

        public static bool Host => !Online || Net.IsHost;

        /// <summary>Which online game this is (null: none). Saves only load in the game they were made in.</summary>
        public static string Session => Online ? _session : null;

        // The other PCs, each by its main player
        static IEnumerable<NetworkUserInfo> Others =>
            Enumerable.Range(0, (int)Net.GetMemberCount()).Select(i => Net.GetMemberInfo((uint)i)).Where(m => m != null && !m.IsLocal && m.Guest == GuestID.Main);

        public static void Install(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(PacketManager), "AddGamePackets"), postfix: new HarmonyMethod(typeof(Party), nameof(AfterGamePackets)));
            // (after the keyboard and controllers are read, before anything uses them)
            h.Patch(AccessTools.Method(typeof(Paris.System.Input.InputActionManager), "Tick"), prefix: new HarmonyMethod(typeof(Party), nameof(BeforeActions)));
        }

        // (the same place in every copy: right after the game's own)
        static void AfterGamePackets(PacketManager __instance)
        {
            if (_packetType != byte.MaxValue)
                return;
            _packetType = (byte)__instance.PacketReadWriters.Count;
            __instance.PacketReadWriters.Add(new Packet());
        }

        static readonly AccessTools.FieldRef<Paris.System.Input.InputManagerBase, Microsoft.Xna.Framework.Input.KeyboardState> _keys =
            AccessTools.FieldRefAccess<Paris.System.Input.InputManagerBase, Microsoft.Xna.Framework.Input.KeyboardState>("keyboardState");
        static readonly AccessTools.FieldRef<Paris.System.Input.InputManagerBase, Microsoft.Xna.Framework.Input.GamePadState[]> _pads =
            AccessTools.FieldRefAccess<Paris.System.Input.InputManagerBase, Microsoft.Xna.Framework.Input.GamePadState[]>("gamePadState");

        // Online the game goes on while the overlay's open, without its keys and buttons
        static void BeforeActions()
        {
            var input = Paris.System.Input.InputManagerBase.Singleton;
            if (input == null || !Overlay.Holding || !Connected)
                return;
            input.GameActive = false; // (Steam Input's actions ask)
            _keys(input) = default;
            var pads = _pads(input);
            for (int i = 0; i < pads.Length; i++)
                pads[i] = default;
        }

        /// <summary>Why a save can't be made or loaded now, online (null: it can).</summary>
        public static string WhyNot
        {
            get
            {
                if (!Online)
                    return null;
                if (!Host)
                    return "In online games the host saves and loads";
                var missing = Others.Where(o => !_hellos.ContainsKey(o.GetUniqueID())).Select(NameOf).ToList();
                if (missing.Count > 0)
                    return $"Every player needs TMNT Speed Tools ({string.Join(", ", missing)} doesn't have it)";
                var other = Others.Where(o => _hellos[o.GetUniqueID()] != Version).Select(NameOf).ToList();
                if (other.Count > 0)
                    return $"{string.Join(", ", other)} has another version of TMNT Speed Tools";
                return null;
            }
        }

        /// <summary>Why this save can't be loaded here and now (null: it can).</summary>
        public static string WhyNotLoad(Mod.Save save)
        {
            if (save.Session != Session)
                return save.Session == null ? "Saves made offline don't load in online games" :
                       Session == null ? "That save was made in an online game" : "That save was made in another online game";
            if (!Online)
                return null;
            if (WhyNot is string why)
                return why;
            var absent = Others.Where(o => !save.Holders.Contains(o.GetUniqueID())).Select(NameOf).ToList();
            return absent.Count > 0 ? $"{string.Join(", ", absent)} has no copy of that save" : null;
        }

        // ---- Every update, before the game's ----

        public static void Tick()
        {
            if (Net == null || !Net.IsConnected)
            {
                _hellos.Clear();
                _greeted.Clear();
                _present.Clear();
                _session = null;
                _waiting.Clear();
                _rate.Clear();
                _savesAsked = 0;
                return;
            }
            if (_session == null)
                _session = (string)AccessTools.Field(typeof(NetworkManagerBase), "_currentLobbyId").GetValue(Net) + "/" + DateTime.UtcNow.Ticks;
            var others = Others.ToList();
            // (a hello can be lost: sent before the two PCs are connected, or before the other game knows this one, it's
            // dropped; so again every 2 seconds to each one that hasn't answered)
            double time = _clock.Elapsed.TotalSeconds;
            bool again = time >= _nextHellos;
            if (again)
                _nextHellos = time + 2;
            foreach (var o in others)
                if (_greeted.Add(o.GetUniqueID()) || again && !_hellos.ContainsKey(o.GetUniqueID()))
                    Hello(o);
            // (one that's left has a new game when it's back: its copies of the saves don't count)
            var now = new HashSet<int>(others.Select(o => o.GetUniqueID()));
            foreach (int gone in _present.Where(p => !now.Contains(p)).ToList())
            {
                _hellos.Remove(gone);
                _greeted.Remove(gone);
                _rate.Remove(gone);
                foreach (var s in Mod.Saves)
                    s.Holders.Remove(gone);
            }
            _present.Clear();
            _present.UnionWith(now);
            while (_waiting.Count > 0)
                _waiting.Dequeue()();
        }

        // ---- The host's ----

        public static int NewId() => _nextId++;

        public static void Saved(Mod.Save save) => ToAll(Kind.Save, w => { w.Write(save.Id); w.Write(save.Name); });
        public static void Loaded(Mod.Save save) => ToAll(Kind.Load, w => w.Write(save.Id));
        public static void Renamed(Mod.Save save) => ToAll(Kind.Rename, w => { w.Write(save.Id); w.Write(save.Name); });
        public static void Deleted(Mod.Save save) => ToAll(Kind.Delete, w => w.Write(save.Id));

        static void ToAll(Kind kind, Action<BinaryWriter> body)
        {
            if (!Online || !Net.IsHost)
                return;
            foreach (var o in Others)
                if (_hellos.TryGetValue(o.GetUniqueID(), out var v) && v == Version)
                    Send(o, kind, body);
        }

        // ---- The messages ----

        // (a packet alone, so that a copy of the game without this program skips just it)
        // (it says whether this one has the other's: one that has gets no answer, so two copies don't greet each other forever)
        static void Hello(NetworkUserInfo to) => Send(to, Kind.Hello, w =>
        {
            w.Write(Version);
            w.Write(_hellos.ContainsKey(to.GetUniqueID()));
        });

        static void Send(NetworkUserInfo to, Kind kind, Action<BinaryWriter> body)
        {
            if (_packetType == byte.MaxValue)
                return;
            var m = new MemoryStream();
            var w = new ParisBinaryWriter(m);
            w.Write(_packetType);
            long start = m.Position;
            w.Write((short)0);
            w.Write((byte)kind);
            body(w);
            long end = m.Position;
            m.Position = start;
            w.Write((short)(end - start));
            m.Position = end;
            w.Write(PacketManager.DEADBEEF);
            var bytes = m.ToArray();
            AccessTools.Method(typeof(NetworkManager), "SendPacketTo").Invoke(Net, new object[] { to, new Paris.Engine.System.Networking.Packet { Payload = bytes, Size = bytes.Length }, true });
        }

        sealed class Packet : PacketBase
        {
            // (what another PC sends is never trusted: whatever's wrong with it, it's dropped, and the game goes on)
            public override bool Read(BinaryReader r)
            {
                try
                {
                    return Take(new Incoming(r, _dataEndPos));
                }
                catch (Exception e)
                {
                    Log.Write("online: a message that couldn't be read was dropped (" + e.GetType().Name + ")");
                    return false;
                }
            }
        }

        static bool Take(Incoming r)
        {
            var from = Net.CurrentSender;
            if (from == null)
                return false;
            int who = from.GetUniqueID();
            if (TooMany(who, from))
                return false;
            var kind = (Kind)r.Byte();
            switch (kind)
            {
                case Kind.Hello:
                {
                    string version = r.Text(16);
                    bool heard = r.More && r.Bool(); // (whether it has this one's hello; version 1's don't say)
                    if (!_hellos.TryGetValue(who, out var was) || was != version)
                        Log.Write($"online: {NameOf(from)} has TMNT Speed Tools {version}");
                    _hellos[who] = version;
                    _greeted.Add(who);
                    if (!heard)
                        Hello(from);
                    return true;
                }
                // (a guest's answers: only the host takes them)
                case Kind.Saved:
                {
                    int id = r.Int();
                    bool ok = r.Bool();
                    string why = r.Text(TextLength);
                    if (!Net.IsHost)
                        return false;
                    var save = Mod.Saves.FirstOrDefault(s => s.Id == id && s.Session == Session);
                    if (ok)
                        save?.Holders.Add(who);
                    else
                        Mod.Say($"{NameOf(from)} couldn't save: {why}", 3);
                    return true;
                }
                case Kind.Trouble:
                {
                    string why = r.Text(TextLength);
                    if (!Net.IsHost)
                        return false;
                    Mod.Say($"{NameOf(from)}: {why}", 3);
                    return true;
                }
            }
            if (Host || from != Net.Host) // (the rest only from the host)
                return false;
            switch (kind)
            {
                case Kind.Save:
                {
                    int id = r.Int();
                    string name = r.Text(NameLength);
                    _waiting.Enqueue(() =>
                    {
                        bool had = Find(id) != null; // (a second ask for the same one)
                        string why = had ? null :
                                     _savesAsked >= MostSavesAsked ? "too many saves in this online game" :
                                     TooSoon() ? "the saves came too fast" : Mod.SaveFor(id, name);
                        if (!had && why == null)
                            _savesAsked++;
                        Send(from, Kind.Saved, w => { w.Write(id); w.Write(why == null); w.Write(why ?? ""); });
                    });
                    return true;
                }
                case Kind.Load:
                {
                    int id = r.Int();
                    _waiting.Enqueue(() =>
                    {
                        string why = TooSoon() ? "couldn't load: the loads came too fast" : Mod.LoadFor(id);
                        if (why != null)
                            Send(from, Kind.Trouble, w => w.Write(why));
                    });
                    return true;
                }
                case Kind.Rename:
                {
                    int id = r.Int();
                    string name = r.Text(NameLength);
                    if (name.Length > 0)
                        _waiting.Enqueue(() => Mod.RenameFor(id, name));
                    return true;
                }
                case Kind.Delete:
                {
                    int id = r.Int();
                    _waiting.Enqueue(() => Mod.DeleteFor(id));
                    return true;
                }
            }
            return false;
        }

        // (a second's worth, from one PC)
        static bool TooMany(int who, NetworkUserInfo from)
        {
            long second = _clock.ElapsedMilliseconds / 1000;
            if (!_rate.TryGetValue(who, out var r) || r.second != second)
                r = (second, 0);
            r.count++;
            _rate[who] = r;
            if (r.count == MostPerSecond + 1)
                Log.Write($"online: too many messages from {NameOf(from)}, some dropped");
            return r.count > MostPerSecond;
        }

        static bool TooSoon()
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (now - _lastAsked < Between)
                return true;
            _lastAsked = now;
            return false;
        }

        /// <summary>A player's name as it's shown: no line breaks or other control characters, and not too long.</summary>
        static string NameOf(NetworkUserInfo player) => Clean(player.DisplayName, 32);

        static string Clean(string text, int most)
        {
            var kept = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray());
            return kept.Length > most ? kept.Substring(0, most) : kept;
        }

        /// <summary>A message from another PC, read only as far as it goes.</summary>
        struct Incoming
        {
            readonly BinaryReader _r;
            readonly long _end;

            public Incoming(BinaryReader r, long end)
            {
                _r = r;
                _end = end;
            }

            void Need(int bytes)
            {
                if (_r.BaseStream.Position + bytes > _end)
                    throw new EndOfStreamException();
            }

            public byte Byte()
            {
                Need(1);
                return _r.ReadByte();
            }

            public int Int()
            {
                Need(4);
                return _r.ReadInt32();
            }

            public bool Bool() => Byte() != 0;

            public bool More => _r.BaseStream.Position < _end;

            /// <summary>Text written by BinaryWriter.Write(string), refused if longer than most characters.</summary>
            public string Text(int most)
            {
                int length = 0;
                for (int shift = 0; ; shift += 7)
                {
                    if (shift > 28)
                        throw new InvalidDataException("length");
                    byte b = Byte();
                    length |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0)
                        break;
                }
                if (length < 0 || length > most * 4) // (UTF-8: up to 4 bytes a character)
                    throw new InvalidDataException("too long");
                Need(length);
                return Clean(System.Text.Encoding.UTF8.GetString(_r.ReadBytes(length)), most);
            }
        }

        // ---- Heartbeat ----

        const uint Seed = 0x2C9E51F3;
        const int Period = 1 << 15, Chunk = 4096, Rate = 48000;
        const float Under = 0.01f;

        [DllImport("FAudio", CallingConvention = CallingConvention.Cdecl)]
        static extern uint FAudioCreateVolumeMeter(out IntPtr apo, uint flags);

        static float[] _beat;
        static readonly float[] _chunk = new float[Chunk * 2];
        static int _at, _channels;
        static float _level, _sent;
        static DynamicSoundEffectInstance _pulse;
        static IntPtr _master, _levels;
        static bool _off;

        public static void Heartbeat()
        {
            if (_off)
                return;
            try
            {
                if (_pulse == null && !Begin())
                    return;
                FAudio.FAudioVoice_GetEffectParameters(_master, 0, _levels, (uint)(IntPtr.Size * 3));
                var each = Marshal.ReadIntPtr(_levels, IntPtr.Size);
                float sum = 0;
                for (int c = 0; c < _channels; c++)
                {
                    float v = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(each, c * 4)), 0);
                    sum += v * v;
                }
                float level = (float)Math.Sqrt(sum / _channels);
                _level += (level > _level ? 0.6f : 0.3f) * (level - _level);
            }
            catch (Exception e)
            {
                _off = true;
                Log.Write(e.ToString());
                try { _pulse?.Stop(); } catch { }
            }
        }

        static bool Begin()
        {
            var context = AccessTools.Inner(typeof(SoundEffect), "FAudioContext");
            object current = AccessTools.Field(context, "Context").GetValue(null);
            if (current == null)
                return false;
            _master = (IntPtr)AccessTools.Field(context, "MasterVoice").GetValue(current);
            FAudio.FAudioVoice_GetVoiceDetails(_master, out var details);
            _channels = (int)details.InputChannels;
            if (FAudioCreateVolumeMeter(out IntPtr probe, 0) != 0)
                throw new Exception("FAudioCreateVolumeMeter");
            var one = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FAudio.FAudioEffectDescriptor)));
            Marshal.StructureToPtr(new FAudio.FAudioEffectDescriptor { pEffect = probe, InitialState = 1, OutputChannels = (uint)_channels }, one, false);
            var chain = new FAudio.FAudioEffectChain { EffectCount = 1, pEffectDescriptors = one };
            if (FAudio.FAudioVoice_SetEffectChain(_master, ref chain) != 0)
                throw new Exception("FAudioVoice_SetEffectChain");
            _levels = Marshal.AllocHGlobal(IntPtr.Size * 3 + 8 * _channels);
            Marshal.WriteIntPtr(_levels, 0, _levels + IntPtr.Size * 3);
            Marshal.WriteIntPtr(_levels, IntPtr.Size, _levels + IntPtr.Size * 3 + 4 * _channels);
            Marshal.WriteInt32(_levels, IntPtr.Size * 2, _channels);
            _beat = Pattern();
            _pulse = new DynamicSoundEffectInstance(Rate, AudioChannels.Stereo);
            for (int i = 0; i < 3; i++) // (before Play: FNA learns it's floats from the first)
                Beat(null, null);
            _pulse.BufferNeeded += Beat;
            _pulse.Play();
            return true;
        }

        // (from FNA's own update: nothing may get out of here)
        static void Beat(object sender, EventArgs e)
        {
            if (_off)
                return;
            try
            {
                float to = _level * Under;
                for (int i = 0; i < Chunk; i++)
                {
                    _chunk[i * 2] = _chunk[i * 2 + 1] = _beat[_at] * (_sent + (to - _sent) * i / Chunk);
                    _at = (_at + 1) & (Period - 1);
                }
                _sent = to;
                _pulse.SubmitFloatBufferEXT(_chunk);
            }
            catch (Exception x)
            {
                _off = true;
                Log.Write(x.ToString());
            }
        }

        static float[] Pattern()
        {
            var re = new double[Period];
            var im = new double[Period];
            int lo = (int)Math.Ceiling(300.0 * Period / Rate), hi = (int)Math.Floor(5000.0 * Period / Rate);
            for (int k = lo; k <= hi; k++)
            {
                uint r = (uint)k * 0x9E3779B1 + Seed;
                r = (r ^ r >> 16) * 0x85EBCA6B;
                r = (r ^ r >> 13) * 0xC2B2AE35;
                r ^= r >> 16;
                double p = r / 4294967296.0 * 2 * Math.PI;
                re[k] = re[Period - k] = Math.Cos(p);
                im[k] = Math.Sin(p);
                im[Period - k] = -im[k];
            }
            Turn(re, im);
            double sq = re.Sum(v => v * v) / Period;
            return re.Select(v => (float)(v / Math.Sqrt(sq))).ToArray();
        }

        // (in place, e^+i)
        static void Turn(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double a = 2 * Math.PI / len;
                for (int i = 0; i < n; i += len)
                    for (int k = 0; k < len / 2; k++)
                    {
                        double c = Math.Cos(a * k), s = Math.Sin(a * k);
                        int u = i + k, v = i + k + len / 2;
                        double xr = re[v] * c - im[v] * s, xi = re[v] * s + im[v] * c;
                        re[v] = re[u] - xr;
                        im[v] = im[u] - xi;
                        re[u] += xr;
                        im[u] += xi;
                    }
            }
        }

        /// <summary>The save's place for this session's saves (the host's numbers, the same on every PC).</summary>
        public static Mod.Save Find(int id) => Mod.Saves.FirstOrDefault(s => s.Id == id && s.Session == Session);
    }
}
