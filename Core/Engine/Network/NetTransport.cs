using System;
using System.Collections.Generic;

namespace Engine.Network;

public enum TransportEventType
{
    Connected,
    Disconnected,
    Data,
}

public struct TransportEvent
{
    public TransportEventType Type;
    public int Connection;
    public byte[] Data;
    public bool Reliable;
    public string Reason;
}

/// <summary>
/// The wire under the session layer. Two channels per connection: an ordered
/// reliable one and a fire-and-forget unreliable one. The dev build uses
/// <see cref="UdpTransport"/>; the shipping build puts Steam networking behind
/// this same interface (docs/netcode-plan.md, layer 1).
/// </summary>
public interface INetTransport : IDisposable
{
    string Name { get; }

    /// <summary>Largest payload <see cref="Send"/> accepts on the unreliable channel.</summary>
    int MaxUnreliableSize { get; }

    bool StartHost(string bindAddress, out string error);
    /// <summary>Begins connecting. A <see cref="TransportEventType.Connected"/> event follows on success.</summary>
    bool StartClient(string address, out string error);

    void Send(int connection, byte[] data, int offset, int count, bool reliable);
    void Disconnect(int connection);

    /// <summary>Pumps the socket, resends and timeouts. Appends what happened to <paramref name="events"/>.</summary>
    void Update(List<TransportEvent> events);

    string Describe(int connection);
    float RoundTripMs(int connection);
}
