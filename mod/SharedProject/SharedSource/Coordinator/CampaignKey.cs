// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Идентификатор кампании, вариант А (CLAUDE.md KO39, KO40, ИЗМЕНЕНИЯ J57, J59): секрет 128 бит создаётся с кампанией и
// живёт только в её сейве; наружу (конверт, браузер серверов) уходит лишь отпечаток — 8 байт SHA-256 секрета с префиксом;
// вход узла в координатор — вызов-ответ HMAC-SHA256(секрет, nonce ‖ доказывающий ‖ проверяющий). Секрет по сети не ходит.
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public sealed class CampaignKey
{
    public const int SecretBytes = 16;
    public const int NonceBytes = 16;

    /// <summary>Элемент сейва рядом с журналом; ваниль незнакомый элемент пропускает (EN122) — сейв открывается без мода.</summary>
    public const string XmlName = "CampaignShardsKey";

    private static readonly byte[] FingerprintDomain = Encoding.ASCII.GetBytes("CampaignShards/campaign-fingerprint/v1\0");
    private static readonly byte[] ProofDomain = Encoding.ASCII.GetBytes("CampaignShards/hello-proof/v1\0");

    private readonly byte[] secret;

    private CampaignKey(byte[] secret)
    {
        if (secret.Length != SecretBytes) { throw new ArgumentException($"campaign secret must be {SecretBytes} bytes"); }
        this.secret = secret.ToArray();
        Fingerprint = FingerprintOf(this.secret);
    }

    /// <summary>Новая кампания: криптостойкий ГСЧ.</summary>
    public static CampaignKey Create() => new(RandomNumberGenerator.GetBytes(SecretBytes));

    /// <summary>Из 32 шестнадцатеричных знаков (сейв; самотесты — переменная среды). null — строка не годится.</summary>
    public static CampaignKey? FromHex(string? hex)
    {
        if (hex is null || hex.Length != SecretBytes * 2) { return null; }
        try { return new CampaignKey(Convert.FromHexString(hex)); }
        catch (FormatException) { return null; }
    }

    /// <summary>Из элемента сейва; null — элемента нет или он испорчен.</summary>
    public static CampaignKey? FromXml(XElement? el) => FromHex(el?.Attribute("secret")?.Value);

    public XElement ToXml() => new(XmlName, new XAttribute("v", 1), new XAttribute("secret", Convert.ToHexString(secret)));

    /// <summary>
    /// Ключ кампании из её элемента в сейве; нет (новая кампания или сейв до J59) — новый, <paramref name="created"/> = true.
    /// <paramref name="fresh"/> — чем создать (самотесты дают общий секрет всем шардам), иначе ГСЧ.
    /// </summary>
    public static CampaignKey FromSave(XElement? modeElement, out bool created, CampaignKey? fresh = null)
    {
        var key = FromXml(modeElement?.Element(XmlName));
        created = key is null;
        return key ?? fresh ?? Create();
    }

    /// <summary>В элемент кампании при сохранении: прежний элемент ключа заменяется.</summary>
    public void WriteTo(XElement modeElement)
    {
        modeElement.Element(XmlName)?.Remove();
        modeElement.Add(ToXml());
    }

    /// <summary>
    /// Ответ по просьбе клиента своего шарда (у клиента секрета нет, KO41): только если просящий — сам доказывающий или
    /// проверяющий; иначе null — чужой ответ за другого не получить.
    /// </summary>
    public byte[]? MacFor(ulong requester, byte[] nonce, ulong prover, ulong verifier) =>
        requester != 0 && (requester == prover || requester == verifier) && nonce.Length == NonceBytes && prover != verifier
            ? Mac(nonce, prover, verifier)
            : null;

    /// <summary>Отпечаток — единственное, что уходит наружу; 0 не бывает (0 = «кампании нет»).</summary>
    public ulong Fingerprint { get; }

    public static ulong FingerprintOf(byte[] secret)
    {
        byte[] h = SHA256.HashData([.. FingerprintDomain, .. secret]);
        ulong fp = BinaryPrimitives.ReadUInt64BigEndian(h);
        return fp == 0 ? 1 : fp;
    }

    /// <summary>Ответ на вызов: доказывающий prover отвечает проверяющему verifier на его nonce.</summary>
    public byte[] Mac(byte[] nonce, ulong prover, ulong verifier)
    {
        var msg = new byte[ProofDomain.Length + nonce.Length + 16];
        ProofDomain.CopyTo(msg, 0);
        nonce.CopyTo(msg, ProofDomain.Length);
        BinaryPrimitives.WriteUInt64BigEndian(msg.AsSpan(ProofDomain.Length + nonce.Length), prover);
        BinaryPrimitives.WriteUInt64BigEndian(msg.AsSpan(ProofDomain.Length + nonce.Length + 8), verifier);
        return HMACSHA256.HashData(secret, msg);
    }

    /// <summary>
    /// Ключ шифрования канала прямого IP (J104, FrameSeal): HKDF-SHA256 от секрета. Уходит только клиенту-хосту своего сервера
    /// (у него и так сейв); по нему секрет не восстановить, а допуск в координатор без секрета не пройти (KO41).
    /// </summary>
    public byte[] ChannelKey() => HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, FrameSeal.KeyBytes, [], ChannelKeyInfo);

    private static readonly byte[] ChannelKeyInfo = Encoding.ASCII.GetBytes("CampaignShards/channel-key/v1");

    public static string Hex(ulong fingerprint) => fingerprint.ToString("x16", CultureInfo.InvariantCulture);

    public override string ToString() => "campaign " + Hex(Fingerprint);   // секрет не печатается никогда
}

/// <summary>
/// Чем узел доказывает кампанию и проверяет пира. Ответ может прийти позже (у клиента его считает свой сервер, где сейв),
/// поэтому — обратным вызовом; null — отказ (секрета нет, сервер не ответил).
/// </summary>
public interface ICampaignProof
{
    /// <summary>Отпечаток кампании; 0 — кампании ещё нет.</summary>
    ulong Fingerprint { get; }

    void Mac(byte[] nonce, ulong prover, ulong verifier, Action<byte[]?> done);
}

/// <summary>Секрет в этом же процессе (сервер шарда, самотест, тесты). <paramref name="fingerprint"/> — только для теста самозванца.</summary>
public sealed class LocalCampaignProof(CampaignKey key, ulong? fingerprint = null) : ICampaignProof
{
    public ulong Fingerprint { get; } = fingerprint ?? key.Fingerprint;

    public void Mac(byte[] nonce, ulong prover, ulong verifier, Action<byte[]?> done) => done(key.Mac(nonce, prover, verifier));
}

/// <summary>
/// Просьбы ответа на вызов к ключу в другом процессе (у клиента — сервер шарда) с таймаутом (CLAUDE.md KO53, ИЗМЕНЕНИЯ J75):
/// не ответил за <paramref name="timeout"/> — отказ null и строка в лог; запоздавший ответ отброшен.
/// Время — с <see cref="Tick"/> (тот же отсчёт, что у узла).
/// </summary>
public sealed class PendingProofs(TimeSpan timeout, Action<string> log)
{
    private readonly Dictionary<uint, (Action<byte[]?> Done, TimeSpan Deadline)> pending = new();
    private uint next;
    private TimeSpan now;

    public int Count => pending.Count;

    /// <summary>Новая просьба; номер уходит в кадр и возвращается в ответе.</summary>
    public uint Add(Action<byte[]?> done)
    {
        uint id = ++next;
        pending[id] = (done, now + timeout);
        return id;
    }

    /// <summary>Ответ пришёл; пустой Mac — отказ ключа. Неизвестный номер (уже истёк) — пропуск.</summary>
    public void Complete(uint id, byte[]? mac)
    {
        if (pending.Remove(id, out var p)) { p.Done(mac is { Length: > 0 } ? mac : null); }
    }

    public void Tick(TimeSpan time)
    {
        now = time;
        if (pending.Count == 0) { return; }
        foreach (uint id in pending.Where(p => p.Value.Deadline <= time).Select(p => p.Key).ToList())
        {
            if (!pending.Remove(id, out var p)) { continue; }
            log($"campaign proof request {id}: no answer from the server in {timeout.TotalSeconds:0} s, refused (old mod or server gone)");
            p.Done(null);
        }
    }
}

/// <summary>
/// Отпечаток в браузере серверов (KO40): последней строкой ванильного сообщения сервера (ServerMessageText, EN154) —
/// других свободных полей ваниль наружу не публикует (EN153).
/// </summary>
public static class CampaignTag
{
    private const string Prefix = "[CampaignShards ";

    private static readonly Regex TagRe = new(@"\n?\[CampaignShards ([0-9a-f]{16})\]\s*$", RegexOptions.CultureInvariant);

    public static string Format(ulong fingerprint) => Prefix + CampaignKey.Hex(fingerprint) + "]";

    /// <summary>Отпечаток из сообщения сервера; null — метки нет.</summary>
    public static ulong? Parse(string? message) =>
        message is not null && TagRe.Match(message) is { Success: true } m
            ? ulong.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : null;

    /// <summary>Сообщение без нашей метки.</summary>
    public static string Strip(string? message) => TagRe.Replace(message ?? "", "");

    /// <summary>Сообщение хоста + метка последней строкой; длиннее <paramref name="maxLength"/> — режется текст хоста, метка целая.</summary>
    public static string Apply(string? message, ulong fingerprint, int maxLength)
    {
        string host = Strip(message);
        string tag = Format(fingerprint);
        string sep = host.Length == 0 ? "" : "\n";
        int room = maxLength - tag.Length - sep.Length;
        if (host.Length > room)
        {
            host = host[..Math.Max(0, room)];
            if (host.Length > 0 && char.IsHighSurrogate(host[^1])) { host = host[..^1]; }
        }
        return host.Length == 0 ? tag : host + "\n" + tag;
    }
}
