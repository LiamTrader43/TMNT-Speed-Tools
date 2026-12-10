using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Epic.OnlineServices;
using HarmonyLib;
using Paris.Engine;
using Paris.Engine.Data;
using Paris.Engine.System;
using Paris.Engine.System.Networking;

namespace TmntSavestates
{
    // Online co-op between two self-tests on this PC: Epic's lobby and connection are replaced by a socket on 127.0.0.1,
    // the rest is the game's own (its packets, joining, game sync). Script commands:
    //   nethost PORT        a lobby, this game its host           netjoin PORT  into the lobby on that port
    //   online STAGE        the host goes to a stage, the guests with it (as the game does: StageList.SwitchToStage)
    //   guests N            done when N other players are in the game  players N   when N are in the scene
    //   net TEXT            who's who, in the log
    static class NetTest
    {
        enum Kind : byte { Game = 1, Attrs = 2, Bye = 3 }

        static readonly ConcurrentQueue<(int, Kind, byte[])> _in = new ConcurrentQueue<(int, Kind, byte[])>(); // (by connection)
        static int _connection;
        static readonly object _sending = new object();
        static TcpListener _listener;
        static NetworkStream _stream;
        static bool _active, _host, _peerKnown;
        static int _receives;
        static ProductUserId _me, _other, _hostId, _guestId;

        static NetworkManager Net => NetworkManagerBase.Singleton;
        static T Get<T>(object o, string field) => (T)AccessTools.Field(o.GetType(), field).GetValue(o);
        static void Set(object o, string field, object value) => AccessTools.Field(o.GetType(), field).SetValue(o, value);
        static object Call(object o, string method, params object[] args) => AccessTools.Method(o.GetType(), method).Invoke(o, args);

        public static void Install(Harmony h)
        {
            _hostId = new ProductUserId(new IntPtr(0x7E571));
            _guestId = new ProductUserId(new IntPtr(0x7E572));
            var t = typeof(NetworkManager);
            void Pre(MethodBase m, string name) => h.Patch(m, prefix: new HarmonyMethod(typeof(NetTest), name));
            Pre(AccessTools.PropertyGetter(typeof(EpicHelper), "LocalUserId"), nameof(LocalUser));
            Pre(AccessTools.Method(typeof(EpicHelper), "GetProductUserID"), nameof(UserText));
            Pre(AccessTools.PropertyGetter(t, "IsHost"), nameof(IsHost));
            Pre(AccessTools.PropertyGetter(t, "IsLoggedIn"), nameof(LoggedIn));
            Pre(AccessTools.Method(t, "SendPacketTo"), nameof(SendTo));
            Pre(AccessTools.Method(t, "ReceivePackets"), nameof(Receive));
            Pre(AccessTools.Method(t, "PushMemberInfo"), nameof(PushMember));
            Pre(AccessTools.Method(t, "PushLobbyExtraInfo"), nameof(Nothing));
            Pre(AccessTools.Method(t, "GetDisplayName"), nameof(DisplayName));
            Pre(AccessTools.Method(t, "Disconnect"), nameof(Disconnect));
            Pre(AccessTools.Method(t, "UpdateJoinInfo"), nameof(Nothing));
            Pre(AccessTools.Method(t, "CloseConnection"), nameof(Nothing));
            Pre(AccessTools.Method(typeof(SteamHelper), "SetJoinInfo"), nameof(Nothing));
            h.Patch(AccessTools.Method(t, "Tick"), finalizer: new HarmonyMethod(typeof(NetTest), nameof(TickFailed)));
            // (TMNT_NOTOOL: this game plays as one without TMNT Speed Tools' online part)
            if (Environment.GetEnvironmentVariable("TMNT_NOTOOL") != null)
            {
                h.Patch(AccessTools.Method(typeof(Party), "Tick"), prefix: new HarmonyMethod(typeof(NetTest), nameof(No)));
                h.Patch(AccessTools.Method(typeof(Party), "AfterGamePackets"), prefix: new HarmonyMethod(typeof(NetTest), nameof(No)));
            }
            h.CreateReversePatcher(AccessTools.Method(typeof(NetworkManagerBase), "JustEnteredLobby"), new HarmonyMethod(typeof(NetTest), nameof(BaseEntered))).Patch();
            h.CreateReversePatcher(AccessTools.Method(typeof(NetworkManagerBase), "Disconnect"), new HarmonyMethod(typeof(NetTest), nameof(BaseDisconnect))).Patch();
        }

        static Exception TickFailed(Exception __exception)
        {
            if (__exception != null && _failures++ < 5)
                Log.Write("net: tick failed: " + __exception);
            return __exception;
        }

        static int _failures;

        static void BaseEntered(NetworkManagerBase instance, string lobbyId, bool created) => throw new NotImplementedException();
        static void BaseDisconnect(NetworkManagerBase instance, bool transition) => throw new NotImplementedException();

        static bool LocalUser(ref ProductUserId __result) { if (!_active) return true; __result = _me; return false; }
        static bool UserText(ProductUserId id, ref string __result) { if (!_active) return true; __result = id == _hostId ? "7e5700000000000000000000000000a1" : "7e5700000000000000000000000000b2"; return false; }
        static bool IsHost(ref bool __result) { if (!_active) return true; __result = _host; return false; }
        static bool Nothing() => !_active;
        static bool No() => false;
        static bool LoggedIn(ref bool __result) { if (!_active) return true; __result = true; return false; }
        static bool DisplayName(ProductUserId userId, ref string __result) { if (!_active) return true; __result = userId == _hostId ? "TestHost" : Environment.GetEnvironmentVariable("TMNT_NETNAME") ?? "TestGuest"; return false; }

        static bool SendTo(NetworkUserInfo member, Packet packet)
        {
            if (!_active)
                return true;
            if (member is NetworkUserInfoEpic e && e.UserID == _other && !e.IsLocal)
                Send(Kind.Game, packet.Payload);
            return false;
        }

        static bool PushMember(NetworkManagerBase __instance)
        {
            if (!_active)
                return true;
            Set(__instance, "_memberInfoDirty", false);
            SendAttrs();
            return false;
        }

        static bool Disconnect(NetworkManagerBase __instance, bool transition)
        {
            if (!_active)
                return true;
            Send(Kind.Bye, new byte[0]);
            BaseDisconnect(__instance, transition);
            AccessTools.PropertySetter(typeof(NetworkManagerBase), "CurrentState").Invoke(__instance, new object[] { NetworkSessionState.Disconnected });
            _active = false;
            try { _stream?.Close(); _listener?.Stop(); } catch { }
            Log.Write("net: disconnected");
            return false;
        }

        // ---- The socket ----

        static void Send(Kind kind, byte[] data)
        {
            var s = _stream;
            if (s == null)
                return;
            lock (_sending)
            {
                try
                {
                    var head = BitConverter.GetBytes(data.Length + 1);
                    s.Write(head, 0, 4);
                    s.WriteByte((byte)kind);
                    s.Write(data, 0, data.Length);
                }
                catch (Exception x) { Log.Write("net: send failed: " + x.Message); }
            }
        }

        static void SendAttrs()
        {
            var w = new MemoryStream();
            var b = new BinaryWriter(w);
            b.Write((int)PlayerManager.Singleton.GetLocalGuests());
            b.Write(Net.Channel);
            Send(Kind.Attrs, w.ToArray());
        }

        static void Read(Stream s, int connection)
        {
            var head = new byte[4];
            try
            {
                while (true)
                {
                    Fill(s, head);
                    var body = new byte[BitConverter.ToInt32(head, 0)];
                    Fill(s, body);
                    _in.Enqueue((connection, (Kind)body[0], body.Skip(1).ToArray()));
                }
            }
            catch (Exception) { _in.Enqueue((connection, Kind.Bye, new byte[0])); }
        }

        static void Fill(Stream s, byte[] into)
        {
            for (int at = 0; at < into.Length;)
            {
                int n = s.Read(into, at, into.Length - at);
                if (n <= 0)
                    throw new EndOfStreamException();
                at += n;
            }
        }

        // ---- Every update of the network (connected) ----

        static bool Receive(NetworkManagerBase __instance)
        {
            if (!_active)
                return true;
            __instance.UpdateMemberInfo("GUESTS", (int)PlayerManager.Singleton.GetLocalGuests());
            while (_in.TryDequeue(out var m))
            {
                var (connection, kind, data) = m;
                if (connection != _connection) // (an earlier one's)
                    continue;
                if (kind == Kind.Game)
                {
                    var user = (NetworkUserInfo)Call(__instance, "GetUserInfoByProductUserID", _other, GuestID.Main);
                    if (user == null)
                        continue;
                    // (TMNT_NETDROP=n: the first n of the tool's own messages from the other game lost, as before a real connection is up)
                    if (data.Length > 0 && data[0] == (byte)AccessTools.Field(typeof(Party), "_packetType").GetValue(null) &&
                        _receives < int.Parse(Environment.GetEnvironmentVariable("TMNT_NETDROP") ?? "0"))
                    {
                        _receives++;
                        Log.Write($"net DROPPED one of the tool's messages ({_receives})");
                        continue;
                    }
                    if (Environment.GetEnvironmentVariable("TMNT_NETLOG") != null)
                    {
                        var types = new System.Collections.Generic.List<string>();
                        for (int at = 0; at + 3 <= data.Length;)
                        {
                            int size = BitConverter.ToInt16(data, at + 1);
                            types.Add(data[at] + (size > 40 ? ":" + size : ""));
                            if (size <= 0) break;
                            at += 1 + size + 4;
                        }
                        string line = string.Join(" ", types.Where(x => x != "0" && x != "1" && !x.StartsWith("6")));
                        if (line != "")
                            Log.Write("net in: " + line);
                    }
                    AccessTools.PropertySetter(typeof(NetworkManagerBase), "CurrentSender").Invoke(__instance, new object[] { user });
                    __instance.PacketMan.Receive(new ParisBinaryReader(new MemoryStream(data)), data.Length);
                    user.ResetTimeout();
                }
                else if (kind == Kind.Attrs)
                {
                    var r = new BinaryReader(new MemoryStream(data));
                    Members((GuestID)r.ReadInt32(), r.ReadByte());
                }
                else if (kind == Kind.Bye)
                {
                    Log.Write("net: the other game left");
                    if (!_host)
                    {
                        Net.Disconnect();
                        return false;
                    }
                    for (var u = (NetworkUserInfo)Call(__instance, "GetUserInfoByProductUserID", _other, GuestID.All); u != null;
                         u = (NetworkUserInfo)Call(__instance, "GetUserInfoByProductUserID", _other, GuestID.All))
                        __instance.RemoveMember(u);
                    _peerKnown = false;
                }
            }
            return false;
        }

        // The other game's players, as NetworkManager.SyncPlayerMembers takes them from Epic's lobby
        static void Members(GuestID guests, byte channel)
        {
            var nm = Net;
            for (int i = (int)nm.GetMemberCount() - 1; i >= 0; i--)
            {
                var m = nm.GetMemberInfo((uint)i) as NetworkUserInfoEpic;
                if (m == null || m.UserID != _other)
                    continue;
                if ((m.Guest & guests) != 0)
                    guests &= ~m.Guest;
                else
                    nm.RemoveMember(m);
            }
            foreach (GuestID g in Enum.GetValues(typeof(GuestID)))
                if (g != GuestID.None && g != GuestID.All && (guests & g) != 0 && ((int)g & ((int)g - 1)) == 0)
                {
                    var u = new NetworkUserInfoEpic(false) { UserID = _other, Guest = g, Platform = 0 };
                    if (!(bool)Call(nm, "AddMember", u))
                        Log.Write("net: no room for " + g);
                }
            for (int i = 0; i < nm.GetMemberCount(); i++)
                if (nm.GetMemberInfo((uint)i) is NetworkUserInfoEpic m && m.UserID == _other)
                    AccessTools.PropertySetter(typeof(NetworkUserInfo), "Channel").Invoke(m, new object[] { channel });
            if (!_peerKnown)
            {
                _peerKnown = true;
                // (as NetworkManager.OnRemoteConnectionEstablished: the host brings a new game up to date)
                for (int i = 0; i < nm.GetMemberCount(); i++)
                    if (nm.GetMemberInfo((uint)i) is NetworkUserInfoEpic m && m.UserID == _other)
                    {
                        m.P2PConnected = true;
                        m.NeedsSync = _host;
                    }
                if (!_host)
                    nm.Host = (NetworkUserInfo)Call(nm, "GetUserInfoByProductUserID", _hostId, GuestID.Main);
                Log.Write($"net: the other game is here ({nm.GetMemberCount()} members)");
            }
        }

        // ---- Script commands ----

        public static bool Command(string[] p, int waited)
        {
            switch (p[0])
            {
                case "nethost":
                    if (waited == 1)
                    {
                        _host = true;
                        _me = _hostId;
                        _other = _guestId;
                        _listener = new TcpListener(IPAddress.Loopback, int.Parse(p[1]));
                        _listener.Start();
                        new Thread(() =>
                        {
                            while (true) // (again when the guest comes back)
                            {
                                var c = _listener.AcceptTcpClient();
                                c.NoDelay = true;
                                int n = Interlocked.Increment(ref _connection);
                                _stream = c.GetStream();
                                SendAttrs();
                                Read(_stream, n);
                            }
                        }) { IsBackground = true }.Start();
                        Enter(true);
                    }
                    return true;
                case "netjoin":
                    if (waited == 1)
                    {
                        _host = false;
                        _me = _guestId;
                        _other = _hostId;
                        var c = new TcpClient();
                        for (int i = 0; ; i++)
                            try { c.Connect(IPAddress.Loopback, int.Parse(p[1])); break; }
                            catch (SocketException) when (i < 100) { Thread.Sleep(200); }
                        c.NoDelay = true;
                        _stream = c.GetStream();
                        int n = Interlocked.Increment(ref _connection);
                        var st = _stream;
                        new Thread(() => Read(st, n)) { IsBackground = true }.Start();
                        Enter(false);
                        SendAttrs();
                    }
                    return true;
                case "netleave": // (the guest leaves the game; netjoin again comes back)
                    Net.Disconnect();
                    return true;
                case "online":
                    Paris.Game.System.StageList.Singleton.SwitchToStage(Paris.Game.System.StageList.Singleton.GetStageDataByName(p[1]));
                    return true;
                case "players": // (in the scene)
                    return (Paris.Engine.Scene.Scene2d.Active?.Players.Count ?? 0) >= int.Parse(p[1]);
                case "enemies": // (the active ones, to compare the games)
                    var scene = Paris.Engine.Scene.Scene2d.Active;
                    var all = scene == null ? new string[0] : scene.GameObject2dList.Select(d => d.GameObject).OfType<Paris.Game.Actor.Enemy>().Where(x => x.Active)
                        .OrderBy(x => x.Name).Select(x => $"{x.Name} {x.Position.X:F0},{x.Position.Y:F0} hp {x.HP}").ToArray();
                    Log.Write($"net ENEMIES {p.ElementAtOrDefault(1)}: {all.Length}: {string.Join("; ", all)}");
                    return true;
                case "guests":
                    return PlayerManager.Singleton.Players.Count(x => x.IsNetworkPlayer) >= int.Parse(p[1]);
                case "netjunk": // (messages a doctored copy could send the other game: it must drop them and go on)
                    Junk();
                    return true;
                case "net":
                    var nm = Net;
                    Log.Write($"net {p.ElementAtOrDefault(1)}: state {nm.CurrentState}, host {nm.IsHost}, channel {nm.Channel}, members " +
                              string.Join(", ", Enumerable.Range(0, (int)nm.GetMemberCount()).Select(i => nm.GetMemberInfo((uint)i)).Select(m => $"{m.DisplayName} (local {m.IsLocal}, channel {m.Channel})")) +
                              "; players " + string.Join(", ", PlayerManager.Singleton.Players.Select(x => $"{x.PlayerID} network {x.IsNetworkPlayer} local {x.IsLocalPlayer} character {((Paris.Game.System.GamePlayerInfo)x).SelectedCharacter} spawn {x.CanCurrentlySpawn} netid {x.NetInfo?.GetUniqueID()}")) +
                              $"; waiting for sync {Get<bool>(Paris.Engine.Context.ContextManager.Singleton, "_waitForGameSync")}, everyone ready {nm.EveryoneReadyToPlay}, got sync {nm.ReceivedGameSync}, synched {PlayerManager.Singleton.Synched}; scene players " +
                              string.Join(", ", Paris.Engine.Scene.Scene2d.Active?.Players.Select(x => $"{x.Key.PlayerID}={((Paris.Game.Actor.Player)x.Value).Name} control {((Paris.Game.Actor.Player)x.Value).HasControl} at {((Paris.Game.Actor.Player)x.Value).Position}") ?? new string[0]));
                    return true;
            }
            throw new Exception(string.Join(" ", p));
        }

        static void Junk()
        {
            var to = Enumerable.Range(0, (int)Net.GetMemberCount()).Select(i => Net.GetMemberInfo((uint)i)).First(m => m != null && !m.IsLocal && m.Guest == GuestID.Main);
            byte type = (byte)AccessTools.Field(AccessTools.TypeByName("TmntSavestates.Party"), "_packetType").GetValue(null);
            byte[] Body(params object[] parts)
            {
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                foreach (var x in parts)
                    switch (x)
                    {
                        case byte b: w.Write(b); break;
                        case int i: w.Write(i); break;
                        case bool b: w.Write(b); break;
                        case string t: w.Write(t); break;
                        case byte[] raw: w.Write(raw); break;
                    }
                return m.ToArray();
            }
            void Raw(string what, byte[] body)
            {
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                w.Write(type);
                w.Write((short)(body.Length + 2));
                w.Write(body);
                w.Write(PacketManager.DEADBEEF);
                SendTo(to, new Packet { Payload = m.ToArray(), Size = (int)m.Length });
                Log.Write("net JUNK sent: " + what);
            }
            Raw("a text 2 GB long", Body((byte)1, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x07 }, (byte)'x'));
            Raw("a 5000-character version", Body((byte)1, new string('9', 5000)));
            Raw("a load cut short", Body((byte)4, (byte)1, (byte)2));
            Raw("a kind there isn't", Body((byte)99));
            Raw("a save with a strange name", Body((byte)2, 777, "%s%s%s%n\n[bad]\u0007" + new string('z', 100)));
            Raw("trouble", Body((byte)7, "%s%s%n\r\nsecond line"));
            for (int i = 0; i < 10; i++)
                Raw("save burst " + i, Body((byte)2, 800 + i, "burst " + i));
            for (int i = 0; i < 100; i++)
                Raw("hello flood " + i, Body((byte)1, "1"));
        }

        // As NetworkManager.JustEnteredLobby, without Epic
        static void Enter(bool created)
        {
            var nm = Net;
            _active = true;
            _peerKnown = false;
            Set(nm, "_currentLobbyId", "TESTLOBBY");
            Set(nm, "_maxPlayers", 4u);
            BaseEntered(nm, "TESTLOBBY", created);
            AccessTools.PropertySetter(typeof(NetworkManagerBase), "CurrentState").Invoke(nm, new object[] { NetworkSessionState.Playing });
            AccessTools.PropertySetter(typeof(NetworkManagerBase), "DesiredState").Invoke(nm, new object[] { NetworkSessionState.Playing });
            nm.UpdateMemberInfo("NAME", created ? "TestHost" : "TestGuest");
            nm.UpdateMemberInfo("PLATFORM", 258);
            Set(nm, "_isHost", created);
            Call(nm, "SetupLocalNetworkUserInfo", _me);
            if (created)
                nm.Host = (NetworkUserInfo)Call(nm, "GetUserInfoByProductUserID", _hostId, GuestID.Main);
            else
            {
                GameInfoBase.Singleton.JoinNetworkGame();
                PlayerManager.Singleton.JoinNetworkGame();
            }
            Log.Write($"net: in the lobby as {(created ? "host" : "guest")}");
        }
    }
}
