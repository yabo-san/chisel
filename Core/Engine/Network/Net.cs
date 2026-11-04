using Engine.Console;
using Engine.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Engine.Network;

/// <summary>
/// Message type bytes. Each one indexes the handler table (Dark: netman.cpp:2573-2598).
/// Engine messages live below <see cref="FirstGameMessage"/>; the game registers its own above it.
/// </summary>
public static class NetMsg
{
    public const byte Hello = 1;
    public const byte Welcome = 2;
    public const byte Reject = 3;
    public const byte PeerJoined = 4;
    public const byte PeerLeft = 5;
    public const byte Ready = 6;
    public const byte Snapshot = 7;
    public const byte SessionEnd = 8;
    public const byte Leave = 9;

    public const byte Heartbeat = 16;
    public const byte EntityState = 17;
    public const byte Spawn = 18;
    public const byte Despawn = 19;
    public const byte Ownership = 20;
    public const byte TakeOverRequest = 21;
    public const byte TakeOverReply = 22;
    public const byte Input = 23;
    public const byte Damage = 24;
    public const byte ClaimRequest = 25;
    public const byte ClaimReply = 26;
    public const byte BroadcastInput = 27;

    public const byte FirstGameMessage = 64;
}

/// <summary>A received message, handed to the handler registered for its type.</summary>
public readonly struct NetMessage
{
    public readonly byte Type;
    public readonly byte From;
    public readonly uint Object;
    public readonly bool Reliable;
    public readonly NetReader Reader;

    public NetMessage(byte type, byte from, uint obj, bool reliable, NetReader reader)
    {
        Type = type; From = from; Object = obj; Reliable = reliable; Reader = reader;
    }
}

public sealed class NetPeer
{
    public byte Slot;
    public string Name;
    /// <summary>Host side: the transport connection to this client. Client side: unused (-1).</summary>
    public int Connection = -1;
    /// <summary>Has loaded the map and received the snapshot (host side).</summary>
    public bool InWorld;
    public WorldEntity AvatarGhost;
}

/// <summary>
/// Hooks the game fills in. The engine owns transport, identity, ownership,
/// ghosts and replication; the game owns what a character is and how it joins.
/// </summary>
public static class NetHooks
{
    /// <summary>Spawn and return the ghost entity that shows another player's character.</summary>
    public static Func<byte, string, WorldEntity> CreateAvatarGhost;
    /// <summary>Serialize the char state that crosses the bathroom door (inventory, map, objectives).</summary>
    public static Func<string> CaptureCharState;
    /// <summary>The joiner has the host's world: place the avatar in the bathroom and apply char state.</summary>
    public static Action<string> EnteredWorld;
    /// <summary>The session is over on this machine (host left, kicked, or we disconnected).</summary>
    public static Action<string> SessionEnded;
    /// <summary>Type defaults: which classes are Hosted, their heartbeat rate, NoBorrow.</summary>
    public static Action<WorldEntity> ApplyEntityDefaults;
    /// <summary>A session-wide Load finished here (Net.PrepareSessionLoad): the game puts its player back.</summary>
    public static Action SessionLoaded;
}

/// <summary>
/// Dark Engine-style multiplayer (docs/netcode-plan.md). One host world;
/// every message is bundled per peer and flushed once a frame (Dark:
/// netman.cpp:2097-2153, flushed at :3464-3465). Clients connect only to the
/// host, which relays broadcasts and messages for other clients.
/// </summary>
public static partial class Net
{
    public const int DefaultPort = 27015;
    public const int MaxPlayers = 4;
    public const byte HostSlot = 0;
    public const byte ToAll = 255;
    const int ProtocolVersion = 1;

    const byte FlagToOwner = 1;

    public static readonly CVarFloat FakeLoss = new CVarFloat("net_fakeloss", 0f);
    public static readonly CVarFloat GhostPosThreshold = new CVarFloat("net_ghost_threshold", 0.2f);

    public static bool Active { get; private set; }
    public static bool IsHost { get; private set; }
    public static bool IsClient => Active && !IsHost;
    public static byte LocalSlot { get; private set; }
    /// <summary>Client: has the host's world (map loaded, snapshot applied). Host: always.</summary>
    public static bool InWorld { get; private set; }
    public static string LocalName = Environment.UserName;

    static INetTransport transport;
    static int hostConnection = -1;
    static readonly NetPeer[] peers = new NetPeer[MaxPlayers];
    static readonly Dictionary<int, NetPeer> peersByConnection = new();
    static readonly List<int> pendingConnections = new();

    static readonly Action<NetMessage>[] handlers = new Action<NetMessage>[256];
    static readonly List<TransportEvent> transportEvents = new();

    sealed class Outbox
    {
        public readonly NetWriter Reliable = new NetWriter();
        public readonly List<byte[]> Unreliable = new();
    }
    static readonly Dictionary<int, Outbox> outboxes = new();
    static readonly List<(byte type, byte from, uint obj, bool reliable, byte[] payload)> localInbox = new();

    static string pendingCharState;
    static StreamWriter logFile;

    public static long BytesSent, BytesReceived, MessagesSent, MessagesReceived;

    public static IEnumerable<NetPeer> Peers => peers.Where(p => p != null);
    public static NetPeer GetPeer(byte slot) => slot < MaxPlayers ? peers[slot] : null;

    #region Commands
    static readonly CommandBinding cHost = new CommandBinding("host", args =>
    {
        int port = DefaultPort;
        if (args.Length > 0 && !string.IsNullOrEmpty(args[0])) port = int.Parse(args[0]);
        string map = args.Length > 1 ? args[1] : null;
        StartHost(port);
        if (Active && !string.IsNullOrEmpty(map))
            MainEngine.Instance.Console.Execute($"map {map}");
    });
    static readonly CommandBinding cConnect = new CommandBinding("connect", args =>
    {
        if (args.Length == 0 || string.IsNullOrEmpty(args[0])) { Log("usage: connect <ip[:port]>"); return; }
        StartClient(args[0]);
    });
    static readonly CommandBinding cDisconnect = new CommandBinding("disconnect", args => Shutdown("disconnected by user"));
    static readonly CommandBinding cStatus = new CommandBinding("net_status", args => PrintStatus());
    static readonly CommandBinding cEnts = new CommandBinding("net_ents", args => PrintEntities(args.Length > 0 ? args[0] : null));
    static readonly CommandBinding cName = new CommandBinding("net_name", args =>
    {
        if (args.Length > 0 && !string.IsNullOrEmpty(args[0])) LocalName = args[0];
        Log($"net_name is {LocalName}");
    });
    #endregion

    /// <summary>Forces the static command bindings to register. Called from the engine constructor.</summary>
    public static void Init()
    {
        var args = Environment.GetCommandLineArgs();
        int idx = Array.IndexOf(args, "-netlog");
        if (idx >= 0 && idx + 1 < args.Length && logFile == null)
        {
            try
            {
                logFile = new StreamWriter(args[idx + 1], append: false) { AutoFlush = true };
            }
            catch (Exception ex) { System.Console.WriteLine($"netlog: {ex.Message}"); }
        }
        int nameIdx = Array.IndexOf(args, "-netname");
        if (nameIdx >= 0 && nameIdx + 1 < args.Length) LocalName = args[nameIdx + 1];

        RegisterEngineHandlers();
    }

    public static void Log(string message)
    {
        string line = $"[net] {message}";
        logFile?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        if (MainEngine.Instance?.Console != null) MainEngine.Instance.Console.WriteDirect(line);
        else System.Console.WriteLine(line);
    }

    public static void Register(byte type, Action<NetMessage> handler)
    {
        if (handlers[type] != null && handlers[type] != handler)
            Logger.AppendWarn($"Net: message type {type} registered twice");
        handlers[type] = handler;
    }

    #region Session
    static INetTransport CreateTransport() => new UdpTransport();

    public static void StartHost(int port)
    {
        if (Active) Shutdown("restarting");
        // -netbind 127.0.0.1 keeps a dev host on loopback (no firewall prompt).
        var args = Environment.GetCommandLineArgs();
        int bindIdx = Array.IndexOf(args, "-netbind");
        string bind = bindIdx >= 0 && bindIdx + 1 < args.Length ? args[bindIdx + 1] : "*";

        transport = CreateTransport();
        if (!transport.StartHost($"{bind}:{port}", out var err))
        {
            Log($"host failed on port {port}: {err}");
            transport.Dispose();
            transport = null;
            return;
        }

        Active = true;
        IsHost = true;
        InWorld = true;
        LocalSlot = HostSlot;
        peers[HostSlot] = new NetPeer { Slot = HostSlot, Name = LocalName, InWorld = true };
        ResetWorldState();
        AdoptLocalAvatar();
        Log($"hosting on UDP port {port} via {transport.Name} as '{LocalName}' (slot 0)");
    }

    public static void StartClient(string address)
    {
        if (Active) Shutdown("reconnecting");

        // Char state is captured now, while we still stand in our own world:
        // only it crosses the bathroom door (docs/design-rulings.md, Join / leave).
        pendingCharState = NetHooks.CaptureCharState?.Invoke();

        transport = CreateTransport();
        if (!transport.StartClient(address, out var err))
        {
            Log($"connect to {address} failed: {err}");
            transport.Dispose();
            transport = null;
            return;
        }
        Active = true;
        IsHost = false;
        InWorld = false;
        LocalSlot = ToAll;
        Log($"connecting to {address} via {transport.Name}...");
    }

    /// <summary>Ends the session on this machine. A host leaving ends it for everyone (Souls rules).</summary>
    public static void Shutdown(string reason)
    {
        if (!Active) return;

        if (IsHost)
        {
            var w = new NetWriter();
            w.String(reason ?? "host left");
            Send(NetMsg.SessionEnd, ToAll, 0, w, true);
        }
        else if (hostConnection >= 0)
        {
            Send(NetMsg.Leave, HostSlot, 0, new NetWriter(), true);
        }
        Flush();

        try { transport?.Dispose(); } catch { }
        transport = null;

        foreach (var p in peers)
        {
            if (p?.AvatarGhost != null && !p.AvatarGhost.IsDespawned) EntityManager.DespawnEntity(p.AvatarGhost);
        }

        Array.Clear(peers);
        peersByConnection.Clear();
        pendingConnections.Clear();
        outboxes.Clear();
        localInbox.Clear();
        hostConnection = -1;

        bool wasClient = !IsHost;
        Active = false;
        IsHost = false;
        InWorld = false;
        LocalSlot = HostSlot;
        ResetWorldState();
        RestoreLocalAvatarId();

        Log($"session ended: {reason}");
        NetHooks.SessionEnded?.Invoke(wasClient ? reason : null);
    }

    static byte FreeSlot()
    {
        for (byte s = 1; s < MaxPlayers; s++) if (peers[s] == null) return s;
        return ToAll;
    }

    static void RegisterEngineHandlers()
    {
        Register(NetMsg.Hello, OnHello);
        Register(NetMsg.Welcome, OnWelcome);
        Register(NetMsg.Reject, m => { Log($"rejected by host: {m.Reader.String()}"); Shutdown("rejected"); });
        Register(NetMsg.PeerJoined, OnPeerJoined);
        Register(NetMsg.PeerLeft, OnPeerLeft);
        Register(NetMsg.Ready, OnReady);
        Register(NetMsg.Snapshot, OnSnapshot);
        Register(NetMsg.SessionEnd, m => Shutdown($"host ended the session ({m.Reader.String()})"));
        Register(NetMsg.Leave, m => { if (IsHost && peers[m.From] != null) DropPeer(peers[m.From], "left"); });
        RegisterEntityHandlers();
    }

    static void OnHello(NetMessage m)
    {
        // m.From is meaningless for Hello (the client has no slot yet); the connection is in pendingHelloConnection.
    }

    static void HandleHello(int connection, NetReader r)
    {
        int version = r.Int();
        string name = r.String();

        if (version != ProtocolVersion)
        {
            RejectConnection(connection, $"protocol {version} != host protocol {ProtocolVersion}");
            return;
        }
        byte slot = FreeSlot();
        if (slot == ToAll)
        {
            RejectConnection(connection, $"session is full ({MaxPlayers} players)");
            return;
        }

        var peer = new NetPeer { Slot = slot, Name = string.IsNullOrEmpty(name) ? $"player{slot}" : name, Connection = connection };
        peers[slot] = peer;
        peersByConnection[connection] = peer;
        pendingConnections.Remove(connection);
        Log($"'{peer.Name}' connected from {transport.Describe(connection)} -> slot {slot}");

        SendWelcome(peer);
    }

    static void SendWelcome(NetPeer peer)
    {
        var w = new NetWriter();
        w.Byte(peer.Slot);
        w.String(MainEngine.Instance.IsMapLoaded || MainEngine.Instance.IsLoading
            ? Path.GetFileNameWithoutExtension(MainEngine.Instance.ActiveMapPath ?? "")
            : "");
        var inWorld = Peers.Where(p => p.InWorld && p.Slot != peer.Slot).ToList();
        w.Byte((byte)inWorld.Count);
        foreach (var p in inWorld) { w.Byte(p.Slot); w.String(p.Name); }
        Send(NetMsg.Welcome, peer.Slot, 0, w, true);
    }

    static void RejectConnection(int connection, string reason)
    {
        Log($"rejecting {transport.Describe(connection)}: {reason}");
        var w = new NetWriter();
        w.String(reason);
        // Not a peer yet, so write straight to the connection.
        var payload = Envelope(NetMsg.Reject, HostSlot, ToAll, 0, 0, w);
        transport.Send(connection, payload, 0, payload.Length, true);
        pendingConnections.Remove(connection);
        pendingDisconnects.Add((connection, 1.0f));
    }
    static readonly List<(int conn, float time)> pendingDisconnects = new();

    static void OnWelcome(NetMessage m)
    {
        if (IsHost) return;
        var r = m.Reader;
        LocalSlot = r.Byte();
        string map = r.String();
        int n = r.Byte();
        peers[HostSlot] ??= new NetPeer { Slot = HostSlot, Name = "host" };
        for (int i = 0; i < n; i++)
        {
            byte s = r.Byte();
            string name = r.String();
            peers[s] = new NetPeer { Slot = s, Name = name, InWorld = true };
        }
        peers[LocalSlot] = new NetPeer { Slot = LocalSlot, Name = LocalName };
        InWorld = false;
        ResetWorldState();

        if (string.IsNullOrEmpty(map))
        {
            Log($"welcomed as slot {LocalSlot}; host has no map loaded yet, waiting");
            return;
        }

        Log($"welcomed as slot {LocalSlot}; loading host map '{map}'");
        MainEngine.Instance.LoadMap($"{MainEngine.FullPath}/Maps/{map}", onComplete: () =>
        {
            if (!Active) return;
            Log("map loaded, telling host we're ready");
            Send(NetMsg.Ready, HostSlot, 0, new NetWriter(), true);
        });
    }

    static void OnReady(NetMessage m)
    {
        if (!IsHost) return;
        var peer = peers[m.From];
        if (peer == null) return;

        // The joiner has the map; send the world as it stands now, then tell everyone.
        SendSnapshot(peer);
        peer.InWorld = true;

        var w = new NetWriter();
        w.Byte(peer.Slot);
        w.String(peer.Name);
        foreach (var other in Peers)
        {
            if (other.Slot == HostSlot || other.Slot == peer.Slot || !other.InWorld) continue;
            Send(NetMsg.PeerJoined, other.Slot, 0, w, true);
        }
        SpawnAvatarGhost(peer);
        Log($"'{peer.Name}' (slot {peer.Slot}) is in the world");
    }

    static void OnPeerJoined(NetMessage m)
    {
        byte slot = m.Reader.Byte();
        string name = m.Reader.String();
        if (slot == LocalSlot) return;
        var peer = peers[slot] ??= new NetPeer { Slot = slot };
        peer.Name = name;
        peer.InWorld = true;
        if (InWorld) SpawnAvatarGhost(peer);
        Log($"'{name}' (slot {slot}) joined");
    }

    static void OnPeerLeft(NetMessage m)
    {
        byte slot = m.Reader.Byte();
        string reason = m.Reader.String();
        var peer = peers[slot];
        if (peer == null) return;
        Log($"'{peer.Name}' (slot {slot}) left: {reason}");
        RemovePeerLocal(peer);
    }

    static void SpawnAvatarGhost(NetPeer peer)
    {
        if (peer.Slot == LocalSlot) return;
        if (peer.AvatarGhost != null && !peer.AvatarGhost.IsDespawned) return;
        if (!MainEngine.Instance.IsMapLoaded && !MainEngine.Instance.IsLoading) return;
        var ghost = NetHooks.CreateAvatarGhost?.Invoke(peer.Slot, peer.Name);
        if (ghost == null) return;
        peer.AvatarGhost = ghost;
    }

    static void RemovePeerLocal(NetPeer peer)
    {
        if (peer.AvatarGhost != null && !peer.AvatarGhost.IsDespawned)
            EntityManager.DespawnEntity(peer.AvatarGhost);
        peer.AvatarGhost = null;
        peers[peer.Slot] = null;
        if (peer.Connection >= 0) peersByConnection.Remove(peer.Connection);
        ForgetGhostState(AvatarNetID(peer.Slot));
    }

    static void DropPeer(NetPeer peer, string reason)
    {
        if (!IsHost) return;
        if (peer.Connection >= 0)
        {
            try { transport?.Disconnect(peer.Connection); } catch { }
            outboxes.Remove(peer.Connection);
        }
        RemovePeerLocal(peer);

        var w = new NetWriter();
        w.Byte(peer.Slot);
        w.String(reason);
        Send(NetMsg.PeerLeft, ToAll, 0, w, true);

        // Everything the leaver owned comes home to the world host.
        ReclaimFrom(peer.Slot);
        Log($"'{peer.Name}' (slot {peer.Slot}) dropped: {reason}");
    }

    /// <summary>Called when the host finishes loading a map while a session is running.</summary>
    internal static void OnMapLoaded()
    {
        if (!Active) return;
        AdoptLocalAvatar();
        if (sessionLoad)
        {
            // A Load cast in the session: every machine is loading the same save itself; the
            // world is rebuilt from it (OnSaveRestored), nobody is sent back through the door yet.
            ResetWorldState();
            AdoptLocalAvatar();
            return;
        }
        if (!IsHost) return;

        ResetWorldState();
        AdoptLocalAvatar();
        // Map change: everyone reloads the new map and gets a fresh snapshot.
        foreach (var p in Peers)
        {
            if (p.Slot == HostSlot) continue;
            p.InWorld = false;
            if (p.AvatarGhost != null && !p.AvatarGhost.IsDespawned) EntityManager.DespawnEntity(p.AvatarGhost);
            p.AvatarGhost = null;
            SendWelcome(p);
        }
    }
    #endregion

    #region Pump
    /// <summary>Receive and dispatch. Runs at the top of every engine update, even while loading.</summary>
    public static void Poll()
    {
        if (!Active || transport == null) return;
        UdpTransport.FakeLoss = FakeLoss;

        transportEvents.Clear();
        transport.Update(transportEvents);

        foreach (var ev in transportEvents)
        {
            if (!Active) break;
            switch (ev.Type)
            {
                case TransportEventType.Connected:
                    if (IsHost)
                    {
                        pendingConnections.Add(ev.Connection);
                        Log($"connection from {transport.Describe(ev.Connection)}");
                    }
                    else
                    {
                        hostConnection = ev.Connection;
                        Log($"connected to host {transport.Describe(ev.Connection)}, saying hello");
                        var w = new NetWriter();
                        w.Int(ProtocolVersion);
                        w.String(LocalName);
                        Send(NetMsg.Hello, HostSlot, 0, w, true);
                    }
                    break;

                case TransportEventType.Disconnected:
                    if (IsHost)
                    {
                        pendingConnections.Remove(ev.Connection);
                        if (peersByConnection.TryGetValue(ev.Connection, out var peer))
                            DropPeer(peer, ev.Reason);
                    }
                    else
                    {
                        Shutdown($"lost connection to host ({ev.Reason})");
                    }
                    break;

                case TransportEventType.Data:
                    BytesReceived += ev.Data.Length;
                    ReceiveBundle(ev.Connection, ev.Data, ev.Reliable);
                    break;
            }
        }

        if (localInbox.Count > 0)
        {
            var items = localInbox.ToArray();
            localInbox.Clear();
            foreach (var (type, from, obj, reliable, payload) in items)
                Dispatch(type, from, obj, reliable, payload, 0, payload.Length);
        }

        for (int i = pendingDisconnects.Count - 1; i >= 0; i--)
        {
            var (conn, t) = pendingDisconnects[i];
            t -= MainEngine.PreviousFrameDelta > 0 ? MainEngine.PreviousFrameDelta : 1f / 60f;
            if (t <= 0) { transport?.Disconnect(conn); pendingDisconnects.RemoveAt(i); }
            else pendingDisconnects[i] = (conn, t);
        }
    }

    // Envelope: [type][from][to][flags][u32 object][i32 length][payload]
    const int EnvelopeHeader = 1 + 1 + 1 + 1 + 4 + 4;

    static byte[] Envelope(byte type, byte from, byte to, byte flags, uint obj, NetWriter payload)
    {
        int len = payload?.Length ?? 0;
        var buf = new byte[EnvelopeHeader + len];
        buf[0] = type; buf[1] = from; buf[2] = to; buf[3] = flags;
        BitConverter.TryWriteBytes(buf.AsSpan(4), obj);
        BitConverter.TryWriteBytes(buf.AsSpan(8), len);
        if (len > 0) payload.Segment.AsSpan().CopyTo(buf.AsSpan(EnvelopeHeader));
        return buf;
    }

    static void ReceiveBundle(int connection, byte[] data, bool reliable)
    {
        int p = 0;
        while (p + EnvelopeHeader <= data.Length)
        {
            byte type = data[p];
            byte from = data[p + 1];
            byte to = data[p + 2];
            byte flags = data[p + 3];
            uint obj = BitConverter.ToUInt32(data, p + 4);
            int len = BitConverter.ToInt32(data, p + 8);
            int payloadStart = p + EnvelopeHeader;
            if (len < 0 || payloadStart + len > data.Length) { Log("malformed bundle"); return; }
            MessagesReceived++;

            if (IsHost)
            {
                // Pre-slot handshake.
                if (type == NetMsg.Hello)
                {
                    if (!peersByConnection.ContainsKey(connection))
                        HandleHello(connection, new NetReader(data, payloadStart, len));
                    p = payloadStart + len;
                    continue;
                }
                // Trust the connection, not the claimed sender.
                if (!peersByConnection.TryGetValue(connection, out var peer)) { p = payloadStart + len; continue; }
                from = peer.Slot;

                // Relay (star topology: the host forwards client-to-client traffic).
                if (to == ToAll)
                {
                    foreach (var other in Peers)
                    {
                        if (other.Slot == HostSlot || other.Slot == from) continue;
                        Enqueue(other.Connection, data, p, EnvelopeHeader + len, reliable, from);
                    }
                }
                else if (to != HostSlot)
                {
                    var target = peers[to];
                    if (target != null && target.Connection >= 0)
                        Enqueue(target.Connection, data, p, EnvelopeHeader + len, reliable, from);
                    p = payloadStart + len;
                    continue;
                }
            }

            if ((flags & FlagToOwner) != 0 && obj != 0 && !OwnsId(obj))
            {
                // We no longer own the object: forward to whoever does (Dark: netmsg.cpp:849-853).
                byte owner = OwnerOfId(obj);
                if (owner != LocalSlot && owner != from)
                {
                    var payload = new byte[len];
                    Buffer.BlockCopy(data, payloadStart, payload, 0, len);
                    var w = new NetWriter();
                    w.Bytes(payload);
                    SendRaw(type, from, owner, flags, obj, w, reliable);
                    p = payloadStart + len;
                    continue;
                }
            }

            Dispatch(type, from, obj, reliable, data, payloadStart, len);
            p = payloadStart + len;
        }
    }

    static void Dispatch(byte type, byte from, uint obj, bool reliable, byte[] data, int offset, int len)
    {
        var h = handlers[type];
        if (h == null) { Log($"no handler for message {type}"); return; }
        try
        {
            h(new NetMessage(type, from, obj, reliable, new NetReader(data, offset, len)));
        }
        catch (Exception ex)
        {
            Log($"handler {type} from {from} threw: {ex.Message}");
            logFile?.WriteLine(ex.ToString());
        }
    }

    static Outbox GetOutbox(int connection)
    {
        if (!outboxes.TryGetValue(connection, out var o)) outboxes[connection] = o = new Outbox();
        return o;
    }

    static void Enqueue(int connection, byte[] envelope, int offset, int count, bool reliable, byte rewriteFrom = 255)
    {
        if (connection < 0) return;
        var o = GetOutbox(connection);
        if (reliable)
        {
            int start = o.Reliable.Length;
            o.Reliable.Bytes(envelope.AsSpan(offset, count));
            if (rewriteFrom != 255) o.Reliable.Segment.AsSpan()[start + 1] = rewriteFrom;
        }
        else
        {
            var copy = new byte[count];
            Buffer.BlockCopy(envelope, offset, copy, 0, count);
            if (rewriteFrom != 255) copy[1] = rewriteFrom;
            o.Unreliable.Add(copy);
        }
    }

    static void SendRaw(byte type, byte from, byte to, byte flags, uint obj, NetWriter payload, bool reliable)
    {
        if (!Active || transport == null) return;
        MessagesSent++;

        if (to == LocalSlot)
        {
            localInbox.Add((type, from, obj, reliable, payload?.ToArray() ?? Array.Empty<byte>()));
            return;
        }

        var env = Envelope(type, from, to, flags, obj, payload);
        if (IsHost)
        {
            if (to == ToAll)
            {
                foreach (var p in Peers)
                    if (p.Slot != HostSlot && p.Slot != from && p.Connection >= 0) Enqueue(p.Connection, env, 0, env.Length, reliable);
            }
            else
            {
                var p = peers[to];
                if (p != null && p.Connection >= 0) Enqueue(p.Connection, env, 0, env.Length, reliable);
            }
        }
        else
        {
            Enqueue(hostConnection, env, 0, env.Length, reliable);
        }
    }

    /// <summary>Send to one slot, or <see cref="ToAll"/> for a broadcast. Sending to yourself delivers locally.</summary>
    public static void Send(byte type, byte to, uint obj, NetWriter payload, bool reliable)
        => SendRaw(type, LocalSlot, to, 0, obj, payload, reliable);

    public static void Broadcast(byte type, uint obj, NetWriter payload, bool reliable)
        => SendRaw(type, LocalSlot, ToAll, 0, obj, payload, reliable);

    public static void SendToHost(byte type, uint obj, NetWriter payload, bool reliable)
        => SendRaw(type, LocalSlot, HostSlot, 0, obj, payload, reliable);

    /// <summary>Route to whoever owns the object; forwarded if ownership moved in flight.</summary>
    public static void SendToOwner(byte type, uint obj, NetWriter payload, bool reliable)
        => SendRaw(type, LocalSlot, OwnerOfId(obj), FlagToOwner, obj, payload, reliable);

    /// <summary>Bundle and hand everything queued this frame to the transport.</summary>
    public static void Flush()
    {
        if (!Active || transport == null) return;
        foreach (var (conn, o) in outboxes)
        {
            if (o.Reliable.Length > 0)
            {
                var seg = o.Reliable.Segment;
                transport.Send(conn, seg.Array, seg.Offset, seg.Count, true);
                BytesSent += seg.Count;
                o.Reliable.Clear();
            }
            if (o.Unreliable.Count > 0)
            {
                int max = transport.MaxUnreliableSize;
                var bundle = new NetWriter();
                foreach (var msg in o.Unreliable)
                {
                    if (msg.Length > max) continue;
                    if (bundle.Length + msg.Length > max)
                    {
                        var s = bundle.Segment;
                        transport.Send(conn, s.Array, s.Offset, s.Count, false);
                        BytesSent += s.Count;
                        bundle.Clear();
                    }
                    bundle.Bytes(msg);
                }
                if (bundle.Length > 0)
                {
                    var s = bundle.Segment;
                    transport.Send(conn, s.Array, s.Offset, s.Count, false);
                    BytesSent += s.Count;
                }
                o.Unreliable.Clear();
            }
        }
    }
    #endregion

    static void PrintStatus()
    {
        if (!Active) { Log("not in a session (host [port] [map] / connect <ip[:port]>)"); return; }
        Log($"{(IsHost ? "HOST" : "CLIENT")} slot {LocalSlot} '{LocalName}' inWorld={InWorld} transport={transport?.Name}");
        foreach (var p in Peers)
        {
            string conn = IsHost && p.Connection >= 0 ? $"{transport.Describe(p.Connection)} rtt {transport.RoundTripMs(p.Connection):0}ms"
                        : (!IsHost && p.Slot == HostSlot && hostConnection >= 0 ? $"{transport.Describe(hostConnection)} rtt {transport.RoundTripMs(hostConnection):0}ms" : "");
            Log($"  slot {p.Slot} '{p.Name}' {(p.Slot == LocalSlot ? "(you)" : "")} inWorld={p.InWorld} {conn} ghost={(p.AvatarGhost != null ? p.AvatarGhost.NetID.ToString("X8") : "-")}");
        }
        Log($"  sent {BytesSent} B / {MessagesSent} msgs, received {BytesReceived} B / {MessagesReceived} msgs; {registry.Count} networked entities, {CountOwnedElsewhere()} owned elsewhere");
    }
}
