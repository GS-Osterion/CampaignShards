// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Ядро координатора не зависит от игры (собирается и в тестах без сборок Barotrauma).
// Кодирование — полями вручную, little-endian (docs/протокол.md п.4, запасной путь «писать полями вручную»):
// ванильная запись INetSerializableStruct вне IGameNetwork — internal (ИЗМЕНЕНИЯ J30, CLAUDE.md EN50).
using System.Text;

namespace CampaignShards.Coordinator;

public sealed class MalformedFrameException(string message) : Exception(message);

public sealed class WireWriter
{
    private readonly MemoryStream stream = new();
    private readonly BinaryWriter w;

    public WireWriter() => w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

    public void U8(byte v) => w.Write(v);
    public void U16(ushort v) => w.Write(v);
    public void U32(uint v) => w.Write(v);
    public void U64(ulong v) => w.Write(v);
    public void Guid(Guid v) => w.Write(v.ToByteArray());

    /// <summary>Строка UTF-8 с длиной u16 в байтах.</summary>
    public void Str(string v)
    {
        byte[] b = Encoding.UTF8.GetBytes(v);
        if (b.Length > ushort.MaxValue) { throw new ArgumentException("string too long"); }
        U16((ushort)b.Length);
        w.Write(b);
    }

    /// <summary>Блок байтов с длиной u32.</summary>
    public void Bytes(byte[] v)
    {
        U32((uint)v.Length);
        w.Write(v);
    }

    public byte[] ToArray()
    {
        w.Flush();
        return stream.ToArray();
    }
}

public sealed class WireReader(byte[] data)
{
    private int pos;

    public bool AtEnd => pos == data.Length;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || pos + n > data.Length) { throw new MalformedFrameException($"frame truncated at {pos}, need {n}"); }
        var span = new ReadOnlySpan<byte>(data, pos, n);
        pos += n;
        return span;
    }

    public byte U8() => Take(1)[0];
    public ushort U16() => BitConverter.ToUInt16(Take(2));
    public uint U32() => BitConverter.ToUInt32(Take(4));
    public ulong U64() => BitConverter.ToUInt64(Take(8));
    public Guid Guid() => new(Take(16));
    public string Str() => Encoding.UTF8.GetString(Take(U16()));
    public byte[] Bytes() => Take(checked((int)U32())).ToArray();

    public void ExpectEnd()
    {
        if (!AtEnd) { throw new MalformedFrameException($"{data.Length - pos} trailing bytes"); }
    }
}
