using Microsoft.Xna.Framework;
using System;
using System.IO;
using System.Text;

namespace Engine.Network;

/// <summary>
/// Little-endian message writer. Wraps a growable MemoryStream so messages can be
/// built without knowing their size in advance.
/// </summary>
public sealed class NetWriter
{
    private readonly MemoryStream stream = new MemoryStream(256);
    private readonly BinaryWriter writer;

    public NetWriter() { writer = new BinaryWriter(stream, Encoding.UTF8, true); }

    public int Length => (int)stream.Length;
    public void Clear() { stream.SetLength(0); stream.Position = 0; }
    public byte[] ToArray() => stream.ToArray();
    public ArraySegment<byte> Segment => new ArraySegment<byte>(stream.GetBuffer(), 0, (int)stream.Length);

    public void Byte(byte v) => writer.Write(v);
    public void Bool(bool v) => writer.Write(v);
    public void UShort(ushort v) => writer.Write(v);
    public void Int(int v) => writer.Write(v);
    public void UInt(uint v) => writer.Write(v);
    public void Float(float v) => writer.Write(v);
    public void String(string v) => writer.Write(v ?? string.Empty);
    public void Bytes(ReadOnlySpan<byte> v) => writer.Write(v);
    public void Vec3(Vector3 v) { writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z); }
    public void Quat(Quaternion q) { writer.Write(q.X); writer.Write(q.Y); writer.Write(q.Z); writer.Write(q.W); }
    public void Blob(byte[] v)
    {
        v ??= Array.Empty<byte>();
        writer.Write(v.Length);
        writer.Write(v);
    }
}

/// <summary>Reader counterpart of <see cref="NetWriter"/>.</summary>
public sealed class NetReader
{
    private readonly BinaryReader reader;
    private readonly MemoryStream stream;

    public NetReader(byte[] data, int offset, int count)
    {
        stream = new MemoryStream(data, offset, count, false);
        reader = new BinaryReader(stream, Encoding.UTF8);
    }

    public bool AtEnd => stream.Position >= stream.Length;
    public int Remaining => (int)(stream.Length - stream.Position);

    public byte Byte() => reader.ReadByte();
    public bool Bool() => reader.ReadBoolean();
    public ushort UShort() => reader.ReadUInt16();
    public int Int() => reader.ReadInt32();
    public uint UInt() => reader.ReadUInt32();
    public float Float() => reader.ReadSingle();
    public string String() => reader.ReadString();
    public byte[] Bytes(int count) => reader.ReadBytes(count);
    public Vector3 Vec3() => new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    public Quaternion Quat() => new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    public byte[] Blob()
    {
        int len = reader.ReadInt32();
        return reader.ReadBytes(len);
    }
}
