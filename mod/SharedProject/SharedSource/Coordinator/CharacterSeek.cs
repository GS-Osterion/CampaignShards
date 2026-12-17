// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Вход игрока в другой шард из списка серверов (ИЗМЕНЕНИЯ J105, J106; CLAUDE.md PE39–PE44): где персонажи игрока, выбор «перенести /
// новый» и «играть здешним / поменять местами». Ваниль держит одного персонажа на аккаунт в сейве (SetClientCharacterData
// сначала удаляет прежние, gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:534) ->
// меню персонажей не нужно, два персонажа одного игрока — только в разных шардах.
// J106: игрок без аккаунта — по адресу подключения, как ваниль (MatchesClient, CharacterCampaignData.cs:112); адрес не уникален ->
// не угадывать: окно со списком найденных (имя, шард); отказ держателя -> то же окно с причиной; ответа нет — ванильный новый
// без ожидания; шард, вышедший на связь позже, — окно между раундами или при перезаходе (Дополнение дирижёра 4).
// Кадр MsgType.CharacterSeek (протокол 8) идёт тем же туннелем к серверу шарда, что Transfer* (KO22).
namespace CampaignShards.Coordinator;

public enum SeekKind : byte
{
    /// <summary>Шард входа -> держателю: «есть ли у вас персонаж этого игрока?» (Shard = кто спрашивает).</summary>
    Ask = 1,
    /// <summary>Держатель -> спросившему: «есть, вот имя» (Shard = держатель).</summary>
    Here = 2,
    /// <summary>Шард входа -> держателю: «отдай персонажа сюда» переносом на сейве держателя (Shard = куда).</summary>
    Pull = 3,
    /// <summary>Держатель -> вытягивающему: «не отдам» (Shard = держатель, Name = код причины SeekRefusal; полная — в логе держателя).</summary>
    Refuse = 4,
}

/// <summary>Коды причин отказа: игроку — текст по коду (campaignshards.arrival.error.*), в лог — полная причина.</summary>
public static class SeekRefusal
{
    /// <summary>Персонажа уже вытягивает другой шард.</summary>
    public const string Busy = "busy";
    /// <summary>Персонажа у держателя больше нет (погиб, ушёл, игрок вошёл туда).</summary>
    public const string Gone = "gone";
    /// <summary>Держатель не смог начать перенос.</summary>
    public const string Failed = "failed";
    /// <summary>Обмен: здешний персонаж не смог уйти (только у шарда входа).</summary>
    public const string Left = "left";
    /// <summary>Перенос начался, но сорвался — персонаж остался у держателя (только у шарда входа).</summary>
    public const string Lost = "lost";

    public static bool Known(string code) => code is Busy or Gone or Failed or Left or Lost;
}

public sealed record CharacterSeekBody(SeekKind Kind, string Account, ushort Shard, string Name = "")
{
    public const int MaxText = 256;

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8((byte)Kind);
        w.Str(Account);
        w.U16(Shard);
        w.Str(Name);
        return w.ToArray();
    }

    public static CharacterSeekBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var kind = (SeekKind)r.U8();
        if (kind is not (SeekKind.Ask or SeekKind.Here or SeekKind.Pull or SeekKind.Refuse)) { throw new MalformedFrameException($"character seek: kind {(byte)kind}"); }
        string account = r.Str();
        ushort shard = r.U16();
        string name = r.Str();
        if (account.Length is 0 or > MaxText || name.Length > MaxText) { throw new MalformedFrameException("character seek: bad text length"); }
        if (kind == SeekKind.Refuse && !SeekRefusal.Known(name)) { throw new MalformedFrameException($"character seek: refusal '{name}'"); }
        r.ExpectEnd();
        return new CharacterSeekBody(kind, account, shard, name);
    }
}

/// <summary>Какое окно показать игроку, когда его персонаж нашёлся в другом шарде.</summary>
public enum ArrivalOffer : byte
{
    /// <summary>Здесь персонажа нет: «Перенести &lt;имя&gt; из шарда N» или «Новый персонаж» (ванильное создание).</summary>
    BringOrNew = 1,
    /// <summary>Персонаж есть и здесь, и там (PE41, бывший Q99): «Играть здешним» или «Поменять местами».</summary>
    LocalOrSwap = 2,
}

public enum SeekAction : byte
{
    /// <summary>Ничего: ванильный вход (новый персонаж или здешний).</summary>
    None,
    /// <summary>Попросить держателя отдать персонажа сюда (Pull).</summary>
    Pull,
    /// <summary>Обмен: сначала здешний уходит к держателю (без переподключения игрока), после его ухода — Pull.</summary>
    LeaveThenPull,
}

/// <summary>Найденный персонаж игрока: в каком шарде и как зовут.</summary>
public sealed record SeekCandidate(ushort Shard, string Name);

/// <summary>Окно игроку: найденные персонажи, вид окна; Error — код отказа (пусто — первое окно), ErrorShard — чей отказ.</summary>
public sealed record SeekOffer(string Account, IReadOnlyList<SeekCandidate> Candidates, ArrivalOffer Kind, string Error = "", ushort ErrorShard = 0)
{
    /// <summary>Список для ванильной сериализации окна (строки через \n, как SplitStatusNet): шарды и имена.</summary>
    public (string Shards, string Names) Pack() =>
        (string.Join("\n", Candidates.Select(c => c.Shard)), string.Join("\n", Candidates.Select(c => c.Name.Replace('\n', ' ').Replace('\r', ' '))));

    public static List<SeekCandidate> Unpack(string shards, string names)
    {
        string[] s = shards.Split('\n', StringSplitOptions.RemoveEmptyEntries), n = names.Split('\n');
        var list = new List<SeekCandidate>();
        for (int i = 0; i < s.Length && i < n.Length && list.Count < CharacterSeek.MaxCandidates; i++)
        {
            if (ushort.TryParse(s[i], out ushort shard) && shard != 0) { list.Add(new SeekCandidate(shard, n[i])); }
        }
        return list;
    }
}
/// <summary>
/// Планировщик шарда входа (чистая логика, без игры; J105, J106 по Дополнению 4). Вопрос — каждому шарду на связи, по разу за
/// подключение, и шардам, вышедшим на связь позже. Ответы собираются CollectFor от первого и показываются одним окном: сразу —
/// если первый ответ пришёл в пределах InitialFor после входа (иначе ванильный новый персонаж без ожидания), позже — только
/// между раундами (конец раунда возвращает всех в лобби) или при перезаходе. Отказ держателя открывает то же окно с причиной;
/// обмен — двумя переносами по очереди (здешний ушёл -> только тогда Pull: цель не примет второго, пока жив первый — CanReceive).
/// </summary>
public sealed class CharacterSeek
{
    /// <summary>Ответ в этих пределах после входа — окно сразу; позже — между раундами (Дополнение 4 п.2).</summary>
    public static readonly TimeSpan InitialFor = TimeSpan.FromSeconds(10);
    /// <summary>Сколько ждать других ответов после первого — чтобы показать одно окно со всеми найденными.</summary>
    public static readonly TimeSpan CollectFor = TimeSpan.FromSeconds(2);
    /// <summary>Кнопок в ванильном окне — не больше.</summary>
    public const int MaxCandidates = 8;
    public const string AddressPrefix = "addr:";

    private sealed class Entry(TimeSpan since)
    {
        public readonly TimeSpan Since = since;
        public readonly HashSet<ushort> Asked = new();
        /// <summary>Найденные, ещё не показанные.</summary>
        public readonly List<SeekCandidate> Pending = new();
        public TimeSpan? FirstHere;
        /// <summary>Показанное окно: кандидаты и вид; Open — ждёт ответа; Chosen — выбранный шард, пока выбор не сбылся.</summary>
        public List<SeekCandidate> Window = new();
        public ArrivalOffer Kind;
        public bool Open;
        /// <summary>Был ли у игрока персонаж здесь при входе (первый Due); не было — здешний сейчас только временный (Дополнение 4 п.3).</summary>
        public bool? LocalAtJoin;
        public ushort Chosen;
    }

    private readonly ushort self;
    private readonly Dictionary<string, Entry> entries = new();
    private readonly Dictionary<string, ushort> swaps = new();
    private readonly HashSet<string> ambiguous = new();

    public CharacterSeek(ushort self) => this.self = self;

    /// <summary>Ключи, общие для нескольких подключённых сейчас (один адрес без аккаунта): их не спрашивают — не угадывать.</summary>
    public IReadOnlyCollection<string> Ambiguous => ambiguous;

    public static bool ByAddress(string key) => key.StartsWith(AddressPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Такт: connected — ключи всех подключённых (с повторами); eligible — можно ли начинать спрашивать (не прибывает переносом, не
    /// в переносе); ready — шарды на связи. Возвращает вопросы: кому и что. Ушедшие и неоднозначные забываются (обмен — нет).
    /// </summary>
    public List<(ushort To, CharacterSeekBody Ask)> Tick(IEnumerable<string> connected, Func<string, bool> eligible, IEnumerable<ushort> ready, TimeSpan now)
    {
        var counts = new Dictionary<string, int>();
        foreach (string k in connected) { counts[k] = counts.GetValueOrDefault(k) + 1; }
        ambiguous.Clear();
        foreach (var (k, n) in counts) { if (n > 1) { ambiguous.Add(k); } }
        foreach (string gone in entries.Keys.Where(k => counts.GetValueOrDefault(k) != 1).ToList()) { entries.Remove(gone); }

        var asks = new List<(ushort, CharacterSeekBody)>();
        ushort[] shards = ready.Where(s => s != 0 && s != self).Distinct().ToArray();
        foreach (var (key, n) in counts)
        {
            if (n != 1) { continue; }
            if (!entries.TryGetValue(key, out var e))
            {
                if (!eligible(key)) { continue; }
                entries[key] = e = new Entry(now);
            }
            foreach (ushort s in shards)
            {
                if (e.Asked.Add(s)) { asks.Add((s, new CharacterSeekBody(SeekKind.Ask, key, self))); }
            }
        }
        return asks;
    }

    public static ArrivalOffer OfferFor(bool hasLocal) => hasLocal ? ArrivalOffer.LocalOrSwap : ArrivalOffer.BringOrNew;

    /// <summary>
    /// Здешний был при входе — обмен; здешнего не было, а теперь есть — это временный (ваниль дала нового, пока ответа не было):
    /// «Перенести» — прежний сменит его, вещи временного перейдут прежнему, сам временный удалится (Дополнение 4 п.3, PE46).
    /// </summary>
    private static ArrivalOffer KindFor(Entry e, bool hasLocal) => OfferFor(hasLocal && e.LocalAtJoin != false);

    /// <summary>Ответ держателя: принят, только если его спрашивали об этом игроке (и этот шард ещё не в окне).</summary>
    public bool OnHere(CharacterSeekBody here, TimeSpan now)
    {
        if (here.Kind != SeekKind.Here || here.Shard == self || !entries.TryGetValue(here.Account, out var e) || !e.Asked.Contains(here.Shard)) { return false; }
        if (e.Window.Any(c => c.Shard == here.Shard)) { return false; }
        e.Pending.RemoveAll(c => c.Shard == here.Shard);
        if (e.Pending.Count >= MaxCandidates) { return false; }
        e.Pending.Add(new SeekCandidate(here.Shard, here.Name));
        e.FirstHere ??= now;
        return true;
    }

    /// <summary>
    /// Окна, которые пора показать: CollectFor от первого непоказанного ответа; ответ в InitialFor после входа — сразу, иначе
    /// только betweenRounds. Пока прошлое окно открыто или выбор не сбылся — ждут.
    /// </summary>
    public List<SeekOffer> Due(TimeSpan now, Func<string, bool> hasLocal, bool betweenRounds)
    {
        var due = new List<SeekOffer>();
        foreach (var (key, e) in entries)
        {
            e.LocalAtJoin ??= hasLocal(key);
            if (e.Open || e.Chosen != 0 || e.Pending.Count == 0 || e.FirstHere is not { } first || now - first < CollectFor) { continue; }
            if (first - e.Since > InitialFor && !betweenRounds) { continue; }
            e.Window = e.Pending.OrderBy(c => c.Shard).ToList();
            e.Pending.Clear();
            e.FirstHere = null;
            e.Kind = KindFor(e, hasLocal(key));
            e.Open = true;
            due.Add(new SeekOffer(key, e.Window, e.Kind));
        }
        return due;
    }

    /// <summary>
    /// Выбор игрока: take — «Перенести» / «Поменять местами» персонажа из шарда shard (он должен быть в окне, иначе — чужой или
    /// старый ответ, окно остаётся открытым); не take — ванильный вход. Отвеченное окно второй раз не действует.
    /// </summary>
    public SeekAction OnAnswer(string account, ushort shard, bool take)
    {
        if (!entries.TryGetValue(account, out var e) || !e.Open) { return SeekAction.None; }
        if (!take)
        {
            e.Open = false;
            return SeekAction.None;
        }
        if (!e.Window.Any(c => c.Shard == shard)) { return SeekAction.None; }
        e.Open = false;
        e.Chosen = shard;
        if (e.Kind == ArrivalOffer.LocalOrSwap)
        {
            swaps[account] = shard;
            return SeekAction.LeaveThenPull;
        }
        return SeekAction.Pull;
    }

    /// <summary>Выбор сбылся (персонаж пришёл): следующие найденные покажутся своим окном.</summary>
    public void Arrived(string account)
    {
        if (entries.TryGetValue(account, out var e)) { e.Chosen = 0; }
    }

    /// <summary>
    /// Выбор не удался (отказ держателя, здешний не ушёл, перенос сорвался): то же окно снова — с причиной code. null — игрок уже
    /// не здесь или выбирал не этот шард (старый отказ).
    /// </summary>
    public SeekOffer? Reoffer(string account, ushort shard, string code, bool hasLocal)
    {
        if (swaps.TryGetValue(account, out ushort s) && s == shard) { swaps.Remove(account); }
        if (!entries.TryGetValue(account, out var e) || e.Open || e.Chosen != shard) { return null; }
        e.Chosen = 0;
        e.Open = true;
        e.Kind = KindFor(e, hasLocal);
        return new SeekOffer(account, e.Window, e.Kind, code, shard);
    }

    /// <summary>Здешний персонаж ушёл (Release источника) в шард <paramref name="to"/>: это обмен -> теперь Pull.</summary>
    public CharacterSeekBody? OnLocalLeft(string account, ushort to) =>
        swaps.TryGetValue(account, out ushort s) && s == to && swaps.Remove(account) ? new CharacterSeekBody(SeekKind.Pull, account, self) : null;

    /// <summary>Уход в шард <paramref name="to"/> — половина обмена: игрока НЕ переподключать, он остаётся здесь.</summary>
    public bool IsSwap(string account, ushort to) => swaps.TryGetValue(account, out ushort s) && s == to;

    /// <summary>Обмен сорвался (уход здешнего отказан или отменён): второй половины не будет.</summary>
    public void CancelSwap(string account) => swaps.Remove(account);

    public CharacterSeekBody PullBody(string account) => new(SeekKind.Pull, account, self);

    /// <summary>
    /// Ответ держателя на Ask: персонаж есть, игрока здесь нет (иначе он играет тут), аккаунт не в переносе -> Here; иначе молчать
    /// (молчание всех = персонажа нигде нет -> ванильное создание без окна).
    /// </summary>
    public static CharacterSeekBody? Answer(CharacterSeekBody ask, ushort holder, string? name, bool playerHere, bool busy) =>
        ask.Kind != SeekKind.Ask || ask.Shard == holder || name is null || playerHere || busy ? null
            : new CharacterSeekBody(SeekKind.Here, ask.Account, holder, name);

    public static CharacterSeekBody Refuse(string account, ushort holder, string code) => new(SeekKind.Refuse, account, holder, code);

    /// <summary>
    /// Чьи данные кампании (инвариант J106: персонажей разных игроков не путать). Ключ с аккаунтом — только данные с тем же
    /// аккаунтом; ключ «addr:» — только данные БЕЗ аккаунта с тем же адресом. Ваниль сверяет адрес и у данных с аккаунтом, если у
    /// клиента его нет (MatchesClient) — этот путь закрыт: персонаж игрока со Steam не отдаётся вошедшему без аккаунта.
    /// </summary>
    public static bool Owns(string key, string? dataAccount, string? dataAddress) =>
        ByAddress(key)
            ? string.IsNullOrEmpty(dataAccount) && !string.IsNullOrEmpty(dataAddress) && key == AddressPrefix + dataAddress
            : !string.IsNullOrEmpty(dataAccount) && key == dataAccount;
}
