using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace Engine.Network;

/// <summary>
/// Plain UDP development transport (docs/netcode-plan.md, layer 1), so two
/// instances can run on one machine without Steam.
///
/// Reliable channel: the payload is framed with a length prefix and cut into
/// sequenced chunks. Every packet carries a cumulative ack (the next chunk
/// sequence we expect), and unacked chunks are resent on a timer, in the
/// spirit of Quake's netchan (quake/QW/client/net_chan.c). Received
/// chunks are reassembled in order, so arbitrarily large reliable messages
/// (the join snapshot) work.
///
/// Unreliable channel: one datagram per send, no ordering.
/// </summary>
public sealed class UdpTransport : INetTransport
{
    const uint Magic = 0x314E4353; // "SCN1"
    const int ChunkSize = 1100;
    const int MaxPacket = 1400;
    const double ResendSeconds = 0.2;
    const double TimeoutSeconds = 15;
    const double KeepAliveSeconds = 0.5;
    const double ConnectRetrySeconds = 0.5;
    const double ConnectGiveUpSeconds = 10;
    const int SendWindowChunks = 512;
    const int MaxChunksPerUpdate = 96;

    enum Kind : byte { Connect = 1, Accept = 2, Data = 3, Disconnect = 4 }

    /// <summary>Fraction of outgoing data packets to drop (net_fakeloss), for testing.</summary>
    public static float FakeLoss;

    sealed class Chunk
    {
        public uint Seq;
        public byte[] Data;
        public double LastSent = double.NegativeInfinity;
    }

    sealed class Conn
    {
        public int Id;
        public IPEndPoint EndPoint;
        public bool Established;
        public double Created;
        public double LastReceive;
        public double LastSend;
        public double LastConnectAttempt = double.NegativeInfinity;

        public uint NextSendSeq;
        public readonly List<Chunk> Unacked = new();

        public uint NextRecvSeq;
        public readonly Dictionary<uint, byte[]> OutOfOrder = new();
        public byte[] Stream = new byte[4096];
        public int StreamCount;

        public double RttSeconds = 0.1;
    }

    public string Name => "udp";
    public int MaxUnreliableSize => ChunkSize;

    Socket socket;
    bool isHost;
    int nextConnId = 1;
    readonly Dictionary<int, Conn> conns = new();
    readonly Dictionary<IPEndPoint, Conn> byEndPoint = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly byte[] recvBuffer = new byte[65536];
    readonly Random random = new Random();
    readonly List<TransportEvent> pendingEvents = new();

    double Now => clock.Elapsed.TotalSeconds;

    void OpenSocket(IPEndPoint bind)
    {
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Blocking = false;
        if (OperatingSystem.IsWindows())
        {
            // Stop ICMP "port unreachable" replies from surfacing as ConnectionReset on receive.
            const int SIO_UDP_CONNRESET = -1744830452;
            try { socket.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        }
        socket.Bind(bind);
    }

    public bool StartHost(string bindAddress, out string error)
    {
        error = null;
        try
        {
            var ep = ParseEndPoint(bindAddress, IPAddress.Any);
            OpenSocket(ep);
            isHost = true;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool StartClient(string address, out string error)
    {
        error = null;
        try
        {
            var ep = ParseEndPoint(address, IPAddress.Loopback);
            OpenSocket(new IPEndPoint(IPAddress.Any, 0));
            isHost = false;
            var c = AddConn(ep);
            c.Established = false;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    static IPEndPoint ParseEndPoint(string text, IPAddress defaultAddress)
    {
        text = (text ?? "").Trim();
        int port = Net.DefaultPort;
        string host = null;

        int colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            host = text[..colon];
            port = int.Parse(text[(colon + 1)..]);
        }
        else if (int.TryParse(text, out int onlyPort))
        {
            port = onlyPort;
        }
        else if (text.Length > 0)
        {
            host = text;
        }

        IPAddress addr = defaultAddress;
        if (!string.IsNullOrEmpty(host) && host != "*")
        {
            if (!IPAddress.TryParse(host, out addr))
                addr = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        return new IPEndPoint(addr, port);
    }

    Conn AddConn(IPEndPoint ep)
    {
        var c = new Conn { Id = nextConnId++, EndPoint = ep, Created = Now, LastReceive = Now };
        conns[c.Id] = c;
        byEndPoint[ep] = c;
        return c;
    }

    void RemoveConn(Conn c)
    {
        conns.Remove(c.Id);
        byEndPoint.Remove(c.EndPoint);
    }

    public void Send(int connection, byte[] data, int offset, int count, bool reliable)
    {
        if (!conns.TryGetValue(connection, out var c)) return;

        if (!reliable)
        {
            if (count > ChunkSize) throw new ArgumentException($"Unreliable payload {count} exceeds {ChunkSize} bytes");
            var pkt = new byte[4 + 1 + 4 + 1 + 2 + count];
            int p = WriteHeader(pkt, Kind.Data, c);
            pkt[p++] = 0; // no reliable chunks
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(p), (ushort)count); p += 2;
            Buffer.BlockCopy(data, offset, pkt, p, count);
            SendRaw(c, pkt, pkt.Length, true);
            return;
        }

        // Frame: [u32 length][payload], then cut into chunks.
        var framed = new byte[4 + count];
        BinaryPrimitives.WriteInt32LittleEndian(framed, count);
        Buffer.BlockCopy(data, offset, framed, 4, count);

        for (int pos = 0; pos < framed.Length; pos += ChunkSize)
        {
            int len = Math.Min(ChunkSize, framed.Length - pos);
            var chunk = new byte[len];
            Buffer.BlockCopy(framed, pos, chunk, 0, len);
            c.Unacked.Add(new Chunk { Seq = c.NextSendSeq++, Data = chunk });
        }
    }

    int WriteHeader(byte[] pkt, Kind kind, Conn c)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(pkt, Magic);
        pkt[4] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(5), c?.NextRecvSeq ?? 0);
        return 9;
    }

    void SendRaw(Conn c, byte[] pkt, int len, bool canDrop)
    {
        c.LastSend = Now;
        if (canDrop && FakeLoss > 0 && random.NextDouble() < FakeLoss) return;
        try { socket.SendTo(pkt, 0, len, SocketFlags.None, c.EndPoint); }
        catch (SocketException) { }
    }

    void SendControl(Conn c, Kind kind)
    {
        var pkt = new byte[9];
        WriteHeader(pkt, kind, c);
        SendRaw(c, pkt, pkt.Length, false);
    }

    public void Disconnect(int connection)
    {
        if (!conns.TryGetValue(connection, out var c)) return;
        FlushReliable(c, force: true);
        for (int i = 0; i < 3; i++) SendControl(c, Kind.Disconnect);
        RemoveConn(c);
    }

    public void Update(List<TransportEvent> events)
    {
        if (socket == null) return;
        double now = Now;

        Receive(now);

        foreach (var c in conns.Values.ToArray())
        {
            if (!c.Established)
            {
                if (!isHost)
                {
                    if (now - c.Created > ConnectGiveUpSeconds)
                    {
                        RemoveConn(c);
                        pendingEvents.Add(new TransportEvent { Type = TransportEventType.Disconnected, Connection = c.Id, Reason = "connection attempt timed out" });
                        continue;
                    }
                    if (now - c.LastConnectAttempt > ConnectRetrySeconds)
                    {
                        c.LastConnectAttempt = now;
                        SendControl(c, Kind.Connect);
                    }
                }
                continue;
            }

            if (now - c.LastReceive > TimeoutSeconds)
            {
                RemoveConn(c);
                pendingEvents.Add(new TransportEvent { Type = TransportEventType.Disconnected, Connection = c.Id, Reason = "timed out" });
                continue;
            }

            FlushReliable(c, force: false);

            if (now - c.LastSend > KeepAliveSeconds)
            {
                // Empty data packet: keeps the connection alive and carries our ack.
                var pkt = new byte[9 + 1 + 2];
                int p = WriteHeader(pkt, Kind.Data, c);
                pkt[p] = 0;
                SendRaw(c, pkt, pkt.Length, false);
            }
        }

        events.AddRange(pendingEvents);
        pendingEvents.Clear();
    }

    void FlushReliable(Conn c, bool force)
    {
        if (c.Unacked.Count == 0) return;
        double now = Now;
        double rto = Math.Max(ResendSeconds, c.RttSeconds * 1.5);

        var due = new List<Chunk>();
        int limit = Math.Min(c.Unacked.Count, SendWindowChunks);
        for (int i = 0; i < limit && due.Count < MaxChunksPerUpdate; i++)
        {
            var ch = c.Unacked[i];
            if (force || now - ch.LastSent >= rto) due.Add(ch);
        }
        if (due.Count == 0) return;

        var pkt = new byte[MaxPacket + 64];
        int idx = 0;
        while (idx < due.Count)
        {
            int p = WriteHeader(pkt, Kind.Data, c);
            int countPos = p++;
            byte n = 0;
            while (idx < due.Count && n < 255)
            {
                var ch = due[idx];
                if (p + 6 + ch.Data.Length + 2 > MaxPacket && n > 0) break;
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(p), ch.Seq); p += 4;
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(p), (ushort)ch.Data.Length); p += 2;
                Buffer.BlockCopy(ch.Data, 0, pkt, p, ch.Data.Length); p += ch.Data.Length;
                ch.LastSent = now;
                n++;
                idx++;
            }
            pkt[countPos] = n;
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(p), 0); p += 2; // no unreliable part
            SendRaw(c, pkt, p, true);
        }
    }

    void Receive(double now)
    {
        while (true)
        {
            int len;
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                if (socket.Available <= 0) break;
                len = socket.ReceiveFrom(recvBuffer, ref from);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                break;
            }

            if (len < 9) continue;
            if (BinaryPrimitives.ReadUInt32LittleEndian(recvBuffer) != Magic) continue;
            var kind = (Kind)recvBuffer[4];
            uint ack = BinaryPrimitives.ReadUInt32LittleEndian(recvBuffer.AsSpan(5));
            var ep = (IPEndPoint)from;

            byEndPoint.TryGetValue(ep, out var c);

            switch (kind)
            {
                case Kind.Connect:
                    if (!isHost) break;
                    if (c == null)
                    {
                        c = AddConn(ep);
                        c.Established = true;
                        pendingEvents.Add(new TransportEvent { Type = TransportEventType.Connected, Connection = c.Id });
                    }
                    c.LastReceive = now;
                    SendControl(c, Kind.Accept);
                    break;

                case Kind.Accept:
                    if (c == null || isHost) break;
                    c.LastReceive = now;
                    if (!c.Established)
                    {
                        c.Established = true;
                        c.RttSeconds = Math.Max(0.01, now - c.LastConnectAttempt);
                        pendingEvents.Add(new TransportEvent { Type = TransportEventType.Connected, Connection = c.Id });
                    }
                    break;

                case Kind.Disconnect:
                    if (c == null) break;
                    RemoveConn(c);
                    pendingEvents.Add(new TransportEvent { Type = TransportEventType.Disconnected, Connection = c.Id, Reason = "closed by remote" });
                    break;

                case Kind.Data:
                    if (c == null || !c.Established) break;
                    c.LastReceive = now;
                    HandleAck(c, ack, now);
                    ParseData(c, len);
                    break;
            }
        }
    }

    void HandleAck(Conn c, uint ack, double now)
    {
        int removed = 0;
        while (removed < c.Unacked.Count && c.Unacked[removed].Seq < ack)
        {
            var ch = c.Unacked[removed];
            if (!double.IsNegativeInfinity(ch.LastSent))
            {
                double sample = now - ch.LastSent;
                c.RttSeconds = c.RttSeconds * 0.875 + sample * 0.125;
            }
            removed++;
        }
        if (removed > 0) c.Unacked.RemoveRange(0, removed);
    }

    void ParseData(Conn c, int len)
    {
        int p = 9;
        if (p >= len) return;
        int n = recvBuffer[p++];
        for (int i = 0; i < n; i++)
        {
            if (p + 6 > len) return;
            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(recvBuffer.AsSpan(p)); p += 4;
            int clen = BinaryPrimitives.ReadUInt16LittleEndian(recvBuffer.AsSpan(p)); p += 2;
            if (p + clen > len) return;

            if (seq == c.NextRecvSeq)
            {
                AppendStream(c, recvBuffer, p, clen);
                c.NextRecvSeq++;
                while (c.OutOfOrder.Remove(c.NextRecvSeq, out var next))
                {
                    AppendStream(c, next, 0, next.Length);
                    c.NextRecvSeq++;
                }
                DrainStream(c);
            }
            else if (seq > c.NextRecvSeq && seq - c.NextRecvSeq < 8192 && !c.OutOfOrder.ContainsKey(seq))
            {
                var copy = new byte[clen];
                Buffer.BlockCopy(recvBuffer, p, copy, 0, clen);
                c.OutOfOrder[seq] = copy;
            }
            p += clen;
        }

        if (p + 2 > len) return;
        int ulen = BinaryPrimitives.ReadUInt16LittleEndian(recvBuffer.AsSpan(p)); p += 2;
        if (ulen > 0 && p + ulen <= len)
        {
            var data = new byte[ulen];
            Buffer.BlockCopy(recvBuffer, p, data, 0, ulen);
            pendingEvents.Add(new TransportEvent { Type = TransportEventType.Data, Connection = c.Id, Data = data, Reliable = false });
        }
    }

    static void AppendStream(Conn c, byte[] src, int offset, int count)
    {
        if (c.StreamCount + count > c.Stream.Length)
        {
            var bigger = new byte[Math.Max(c.Stream.Length * 2, c.StreamCount + count)];
            Buffer.BlockCopy(c.Stream, 0, bigger, 0, c.StreamCount);
            c.Stream = bigger;
        }
        Buffer.BlockCopy(src, offset, c.Stream, c.StreamCount, count);
        c.StreamCount += count;
    }

    void DrainStream(Conn c)
    {
        int p = 0;
        while (c.StreamCount - p >= 4)
        {
            int msgLen = BinaryPrimitives.ReadInt32LittleEndian(c.Stream.AsSpan(p));
            if (c.StreamCount - p - 4 < msgLen) break;
            var data = new byte[msgLen];
            Buffer.BlockCopy(c.Stream, p + 4, data, 0, msgLen);
            pendingEvents.Add(new TransportEvent { Type = TransportEventType.Data, Connection = c.Id, Data = data, Reliable = true });
            p += 4 + msgLen;
        }
        if (p > 0)
        {
            Buffer.BlockCopy(c.Stream, p, c.Stream, 0, c.StreamCount - p);
            c.StreamCount -= p;
        }
    }

    public string Describe(int connection) => conns.TryGetValue(connection, out var c) ? c.EndPoint.ToString() : "?";
    public float RoundTripMs(int connection) => conns.TryGetValue(connection, out var c) ? (float)(c.RttSeconds * 1000) : 0;

    public void Dispose()
    {
        foreach (var c in conns.Values.ToArray()) Disconnect(c.Id);
        socket?.Dispose();
        socket = null;
    }
}
