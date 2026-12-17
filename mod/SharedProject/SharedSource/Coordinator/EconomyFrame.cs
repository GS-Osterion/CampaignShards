// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Кадры экономики внутри шарда: серверная часть (видит Bank, репутацию, сейв) <-> клиент-хост (узел с журналом).
// Туннель ★A, как ShardFrame этапа 3 (docs/протокол.md п.1): Steam у сервера нет (EN18). CLAUDE.md KO29, ИЗМЕНЕНИЯ J45.
namespace CampaignShards.Coordinator;

public enum EconomyKind : byte
{
    /// <summary>Клиент -> сервер: узел запущен, пришли Loaded (кампания могла загрузиться раньше узла).</summary>
    Hello = 0,
    /// <summary>Сервер -> клиент: кампания загружена (новая или из сейва); Bank сейчас; журнал из сейва.</summary>
    Loaded = 1,
    /// <summary>Сервер -> клиент: банк убыл (трата) и что прибавилось в корзине за тот же тик.</summary>
    Spend = 2,
    /// <summary>Сервер -> клиент: репутация фракции сдвинулась в игре (тысячные).</summary>
    Rep = 3,
    /// <summary>Сервер -> клиент: сейв (граница раунда), доход раунда.</summary>
    Saved = 4,
    /// <summary>Клиент -> сервер: сдвинуть Bank на дельту (перевод, чужая операция, сверка, загрузка).</summary>
    QuotaDelta = 5,
    /// <summary>Клиент -> сервер: сдвинуть репутацию на дельту (чужая операция, сверка).</summary>
    RepDelta = 6,
    /// <summary>Клиент -> сервер: журнал для сейва и номер текущего раунда.</summary>
    Mirror = 7,
    /// <summary>Клиент -> сервер: покупки потерянного раунда — обратно в PurchasedItems недоставленными (EN100).</summary>
    Redeliver = 8,
    /// <summary>Сервер -> клиент: на терминале дальней связи набрали строку. Amount = частота, Text = TerminalText.Pack(кто, текст) (J48).</summary>
    TerminalOut = 9,
    /// <summary>Клиент -> сервер: строка другого шарда. Amount = частота, Round = шард-отправитель, Text = TerminalText.Pack (J48), Xml = номер операции (Q56; пусто — до Q56).</summary>
    TerminalIn = 10,
    /// <summary>Сервер -> клиент: сейв после раунда — черновик WorldDelta (KO44, J68). Round = раунд, Amount = WorldStepCount, Xml = base64 WorldBlob без основы.</summary>
    WorldRound = 11,
    /// <summary>
    /// Клиент -> сервер: слитый мир. Xml = &lt;map&gt;, Text = отпечаток, Amount = ведущий шард, Round = WorldStepCount, IsNew = шарду нужно применить;
    /// Manifest = [(WorldIncluded, шард, его последний раунд в слитом мире)] — сервер не применит мир старше своего черновика (J69).
    /// </summary>
    WorldState = 12,
    /// <summary>Сервер -> клиент: слитый мир с отпечатком Text записан в сейв раунда Round и загружен — отметить в журнале.</summary>
    WorldApplied = 13,
    /// <summary>Сервер -> клиент: шард закрылся обратным слиянием (SH50, J86) — его квоту в пул (LedgerService.Leave, KO14).</summary>
    Leave = 14,
    /// <summary>Сервер -> клиент: на шарде одолели финал (ванильный EndCampaign, SH51). Amount = номер петли после него.</summary>
    CampaignEnd = 15,
    /// <summary>Клиент -> сервер: петля кампании по журналу (SH52). Amount = номер петли; у сервера меньше — EndCampaign на границе раунда.</summary>
    CampaignLoop = 16,
    /// <summary>Сервер -> клиент: своя операция хранилища аванпоста игроков (J95). Xml = base64 StorageWire.</summary>
    StorageOut = 17,
    /// <summary>Клиент -> сервер: операция хранилища другого шарда (J95). Xml = base64 StorageWire.</summary>
    StorageIn = 18,
    /// <summary>Сервер -> клиент: своя заявка неповторяемого события (Q38, J96). Amount = уровень, Text = заявка.</summary>
    ClaimOut = 19,
    /// <summary>Клиент -> сервер: заявка другого шарда (Q38, J96). Amount = уровень, Round = шард, Text = заявка.</summary>
    ClaimIn = 20,
}

/// <summary>Тело кадра: поля по виду; лишние — нули. Одна запись на все виды — проще кодек и тесты.</summary>
public sealed record EconomyFrame(
    EconomyKind Kind,
    long Amount = 0,
    uint Round = 0,
    bool IsNew = false,
    string Text = "",
    string Xml = "",
    IReadOnlyList<ManifestLine>? Manifest = null)
{
    /// <summary>Строка Manifest кадра WorldState: Item — шард, Quantity — его последний раунд, вошедший в слитый мир (J69).</summary>
    public const string WorldIncluded = "world.included";

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8((byte)Kind);
        w.U64(unchecked((ulong)Amount));
        w.U32(Round);
        w.U8(IsNew ? (byte)1 : (byte)0);
        w.Str(Text);
        w.Bytes(System.Text.Encoding.UTF8.GetBytes(Xml));   // журнал длиннее 64 КБ строки Str
        var m = Manifest ?? [];
        w.U16((ushort)m.Count);
        foreach (var l in m) { w.Str(l.Store); w.Str(l.Item); w.U32(unchecked((uint)l.Quantity)); }
        return w.ToArray();
    }

    public static EconomyFrame Decode(byte[] b)
    {
        var r = new WireReader(b);
        var kind = (EconomyKind)r.U8();
        long amount = unchecked((long)r.U64());
        uint round = r.U32();
        bool isNew = r.U8() == 1;
        string text = r.Str();
        string xml = System.Text.Encoding.UTF8.GetString(r.Bytes());
        var m = new List<ManifestLine>();
        for (int i = 0, n = r.U16(); i < n; i++) { m.Add(new ManifestLine(r.Str(), r.Str(), unchecked((int)r.U32()))); }
        r.ExpectEnd();
        return new EconomyFrame(kind, amount, round, isNew, text, xml, m);
    }
}
