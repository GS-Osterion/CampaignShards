// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Шифрование кадров канала, у которого своего нет (Lidgren UDP; ИЗМЕНЕНИЯ J104, CLAUDE.md KO63). Steam relay шифрует сам — как
// было; здесь — то же для прямого IP: AES-256-GCM, ключ канала = HKDF-SHA256 от секрета кампании (CampaignKey.ChannelKey),
// случайный nonce 12 байт на кадр, в доп. данных — личности отправителя и получателя (кадр не переадресовать и не выдать за чужой).
// Допуск в координатор по-прежнему — вызов-ответ на секрете (KO41): ключ канала лишь шифрует и подписывает кадры.
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CampaignShards.Coordinator;

public sealed class FrameSeal : IDisposable
{
    public const int KeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int Overhead = NonceBytes + TagBytes;

    private readonly AesGcm aes;

    public FrameSeal(byte[] key)
    {
        if (key.Length != KeyBytes) { throw new ArgumentException($"channel key must be {KeyBytes} bytes"); }
        aes = new AesGcm(key, TagBytes);
    }

    /// <summary>AES-GCM есть не на каждой платформе .NET (J102: Windows, Linux, Mac) — без него канал Lidgren не поднимается.</summary>
    public static bool Supported => AesGcm.IsSupported;

    /// <summary>Доп. данные кадра: отправитель и получатель (по 8 байт) и назначение (кадр, приветствие соединения).</summary>
    public static byte[] Aad(byte purpose, ulong from, ulong to)
    {
        var a = new byte[17];
        a[0] = purpose;
        BinaryPrimitives.WriteUInt64BigEndian(a.AsSpan(1), from);
        BinaryPrimitives.WriteUInt64BigEndian(a.AsSpan(9), to);
        return a;
    }

    public byte[] Seal(ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plain)
    {
        var sealedFrame = new byte[Overhead + plain.Length];
        var nonce = sealedFrame.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        aes.Encrypt(nonce, plain, sealedFrame.AsSpan(NonceBytes + TagBytes), sealedFrame.AsSpan(NonceBytes, TagBytes), aad);
        return sealedFrame;
    }

    /// <summary>Открыть кадр; null — испорчен, чужой ключ, чужие отправитель/получатель.</summary>
    public byte[]? Open(ReadOnlySpan<byte> aad, ReadOnlySpan<byte> sealedFrame)
    {
        if (sealedFrame.Length < Overhead) { return null; }
        var plain = new byte[sealedFrame.Length - Overhead];
        try
        {
            aes.Decrypt(sealedFrame[..NonceBytes], sealedFrame[(NonceBytes + TagBytes)..], sealedFrame.Slice(NonceBytes, TagBytes), plain, aad);
            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Dispose() => aes.Dispose();
}
