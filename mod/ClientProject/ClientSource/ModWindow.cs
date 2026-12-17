// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Окно мода (PL12, J60; формат — J109): кнопка в ванильном меню паузы (ESC) открывает окно.
// Как ваниль: меню паузы — GUI.TogglePauseMenu строит заново при каждом открытии (EN157); официальной точки «добавить кнопку»
// нет, но GUI.PauseMenu публичный, а хук PluginOnPostUpdate идёт каждый шаг после GUI.Update — новый экземпляр меню получает
// нашу кнопку до отрисовки, без Harmony. Окно — ванильный GUIMessageBox со списком (как BulkDownloader), закрывается
// ванильной кнопкой «Закрыть» и ESC (хук PluginHandleEscapeKey, EN158); открыто всегда одно.
// J109 (Lenin40k, 15.12: «процесс перехода от сервера к серверу был удобным, и с минимизацией действий от игроков»): сверху —
// шарды кампании от своего сервера (имя, кто там, локация) с кнопкой «Перейти» на каждом; ниже — только то, что сейчас к месту
// (боты, разделение на станции, команды на карте); разделы хоста (связь хостов, банк, логи) — только тем, у кого есть право
// соответствующей команды F3 (GameClient.HasConsoleCommandPermission, EN159), остальным они не показываются вовсе.
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal sealed class ModWindow(ClientCoordinator coordinator, SplitClient split, TransferClient transfer)
{
    private const string T = "campaignshards.window.";

    private GUIFrame? seenPauseMenu;
    private GUIMessageBox? box;
    private GameClient? openedFor;
    private GUIListBox? list;
    private float refreshIn;
    // J114: прокрутка окна, закрытого кнопкой действия, — «Назад» из подтверждения открывает его там же.
    private float? reopenScroll;

    // Текст разделов, который меняется на месте раз в секунду.
    private readonly Dictionary<string, GUITextBlock> bodies = new();
    // Состав строк с кнопками (шарды, боты, права): сменился — окно строится заново.
    private string layoutKey = "";
    // Ввод держим вне элементов: пересборка окна не теряет набранное.
    private string addressInput = "";

    private static LocalizedString Tx(string tag) => TextManager.Get(T + tag);

    private static LocalizedString Tx(string tag, params (string, string)[] vars) => TextManager.GetWithVariables(T + tag, vars);

    // ---------------- Кнопка в меню паузы ----------------

    public void Update(float deltaTime)
    {
        if (GUI.PauseMenuOpen && GUI.PauseMenu is { } menu && menu != seenPauseMenu)
        {
            seenPauseMenu = menu;
            AddPauseMenuButton(menu);
        }
        ModConfirm.Update();
        if (box is { Closed: true }) { Forget(); }
        // Окно — про этот сервер: сменился клиент (переподключение, выход в меню) — закрыть.
        if (box is not null && GameMain.Client != openedFor) { Close(); }
        if (box is null) { return; }
        refreshIn -= deltaTime;
        if (refreshIn > 0) { return; }
        refreshIn = 1.0f;
        Refresh();
    }

    /// <summary>
    /// Кнопка «Окно мода» третьей — после «Продолжить» и «Настройки»; размер меню — той же формулой, что ваниль считает
    /// после своих кнопок (gh:Barotrauma/BarotraumaClient/ClientSource/GUI/GUI.cs:2733-2739).
    /// </summary>
    private void AddPauseMenuButton(GUIFrame menu)
    {
        var buttons = menu.GetAllChildren<GUILayoutGroup>().FirstOrDefault();
        if (buttons?.Parent is not GUIFrame inner) { Plugin.Log("mod window: pause menu layout not recognized, use F3 shards_window"); return; }
        var button = new GUIButton(new RectTransform(new Vector2(1.0f, 0.1f), buttons.RectTransform), Tx("button"))
        {
            ToolTip = Tx("tooltip"),
            OnClicked = (_, _) =>
            {
                if (GUI.PauseMenuOpen) { GUI.TogglePauseMenu(); }
                Open();
                return true;
            },
        };
        button.RectTransform.RepositionChildInHierarchy(Math.Min(2, buttons.CountChildren - 1));
        buttons.Recalculate();
        GUITextBlock.AutoScaleAndNormalize(buttons.Children.OfType<GUIButton>().Select(b => b.TextBlock));
        inner.RectTransform.MinSize = new Point(
            inner.RectTransform.MinSize.X,
            Math.Max(
                (int)(buttons.Children.Sum(c => c.Rect.Height + buttons.AbsoluteSpacing) / buttons.RectTransform.RelativeSize.Y),
                inner.RectTransform.MinSize.X));
    }

    // ---------------- Окно ----------------

    /// <summary>
    /// Открыть окно; уже открыто — ничего (одно окно, J109). J114: открыто подтверждение — оно закрывается, как «Назад»:
    /// игрок звал окно мода, двух окон мода на экране не бывает.
    /// </summary>
    public void Open()
    {
        if (box is { Closed: false }) { return; }
        ModConfirm.Close();
        openedFor = GameMain.Client;
        box = new GUIMessageBox(Tx("title"), "", [TextManager.Get("Close")], relativeSize: new Vector2(0.45f, 0.7f), minSize: new Point(640, 480));
        box.Buttons[0].OnClicked = box.Close;
        list = new GUIListBox(new RectTransform(new Vector2(1.0f, 0.82f), box.Content.RectTransform)) { Spacing = GUI.IntScale(4) };
        Build();
        if (reopenScroll is { } scroll && openedFor == scrollFor) { list.BarScroll = scroll; }
        reopenScroll = null;
    }

    private GameClient? scrollFor;

    /// <summary>Закрыть окно мода и его окно подтверждения (переподключение, выгрузка мода).</summary>
    public void Close()
    {
        ModConfirm.Close();
        box?.Close();
        Forget();
    }

    /// <summary>
    /// J114 (Lenin40k, 15.12: «Все кнопки должны закрывать окно мода, и переводить на "подтверждение", а оттуда уже туда, куда
    /// надо. Или обратно или в игру.»): кнопка действия закрывает окно мода (прокрутка запоминается) и открывает подтверждение.
    /// </summary>
    private Action Confirmed(Action confirm) => () =>
    {
        reopenScroll = list?.BarScroll;
        scrollFor = openedFor;
        box?.Close();
        Forget();
        confirm();
    };

    private void Forget()
    {
        box = null;
        list = null;
        bodies.Clear();
        layoutKey = "";
    }

    /// <summary>ESC: сначала закрывает окно подтверждения, потом окно мода, а не открывает меню паузы поверх (EN158).</summary>
    public bool OnEscape()
    {
        if (ModConfirm.OnEscape()) { return true; }
        if (box is not { Closed: false } b || GUIMessageBox.VisibleBox != b) { return false; }
        Close();
        return true;
    }

    private void Refresh()
    {
        if (LayoutKey() != layoutKey) { Build(); return; }
        foreach (var (key, block) in bodies) { SetBody(block, BodyText(key)); }
    }

    /// <summary>PE33: право ванильного резерва (ManageHires, CampaignMode.AllowedToManageCampaign); без сервера — можно.</summary>
    private static bool ManageHires => GameMain.Client is null || CampaignMode.AllowedToManageCampaign(ClientPermissions.ManageHires);

    /// <summary>Право на команду хоста — как у консоли: без сервера всё можно, на сервере — разрешённые ему команды (EN159).</summary>
    private static bool Allowed(string command) =>
        GameMain.Client is not { } client || client.HasConsoleCommandPermission(command.ToIdentifier());

    private static readonly string[] HostCommands = ["shards_connect", "shards_find", "shards_status", "shards_bank", "shards_log_client", "shards_metrics_client"];

    private string LayoutKey()
    {
        var hosts = coordinator.Found?.Hosts.Select(h => h.HostId) ?? [];
        string cards = string.Join(";", transfer.Shards().Select(c => $"{c}|{transfer.Actions(c)}"));
        string rights = string.Concat(HostCommands.Select(c => Allowed(c) ? "1" : "0"));
        string splitKey = split.Status is { } ss ? $"{ss.AtStation}/{ss.Stay}/{ss.Sub}/{ss.Candidates}" : "-";
        string transferKey = transfer.Status is { } ts ? $"{ts.Pending}/{ts.Answer}/{ts.Reserve}/{ts.Bots}/{ManageHires}/{transfer.MovingTo}" : "-";
        return $"{cards}|{string.Join(",", hosts)}|{rights}|{Tm.Sink?.Verbose}|{splitKey}|{transferKey}|{coordinator.VisibleTeams.Count}";
    }

    private void Build()
    {
        if (list is null) { return; }
        float scroll = list.BarScroll;
        list.ClearChildren();
        bodies.Clear();
        layoutKey = LayoutKey();

        Body("campaign");
        BuildShards();
        BuildReserve();
        BuildSplit();
        if (coordinator.VisibleTeams.Count > 0)
        {
            // J72 (PL18): команды других шардов, которых видно на карте кампании (терминал дальней связи у обеих команд).
            Heading("teams");
            Body("teams");
        }
        BuildHost();

        list.RecalculateChildren();
        list.UpdateScrollBarSize();
        list.BarScroll = scroll;
    }

    /// <summary>
    /// J109 (PE48): другие шарды кампании от своего сервера — по строке на шард и одна кнопка; что будет — окном подтверждения
    /// (TransferClient.ConfirmMove). Игрок ничего не вводит и не ищет: шард без публикации в списке серверов здесь тоже есть.
    /// </summary>
    private void BuildShards()
    {
        Heading("shards");
        // J110: отказ — кодом от сервера (MoveRefusal), текст — на языке игрока.
        if (MoveRefusal.Unpack(transfer.Status?.Answer) is { } refusal)
        {
            Text(RefusalText(refusal.Code, refusal.Shard).Value, GUIStyle.Red);
        }
        var cards = transfer.Shards();
        ushort? moving = transfer.MovingTo;
        foreach (var c in cards)
        {
            var a = transfer.Actions(c);
            string line = ShardLine(c);
            if (moving == c.Shard)
            {
                // J110: состояние ожидания — что сейчас идёт и сколько ждать; кнопки нет, переподключение — само.
                Text(Tx("shard.moving", ("[line]", line)).Value, GUIStyle.Green);
            }
            else if (a.HasFlag(MoveActions.Cancel))
            {
                Row(Tx("cancel"), Confirmed(() => transfer.ConfirmCancel(c.Shard)), Text(Tx("shard.pending", ("[line]", line)).Value, GUIStyle.Green), null);
            }
            else
            {
                Row(Tx("move"), a == MoveActions.None || moving is not null ? null : Confirmed(() => transfer.ConfirmMove(c)),
                    Text(c.Reachable ? line : Tx("shard.noroute", ("[line]", line)).Value, c.Reachable ? (Color?)null : GUIStyle.TextColorDim),
                    c.Reachable ? null : Tx("shard.noroute.tip"));
            }
        }
        if (transfer.Status is null) { Text(Tx("shards.nomod").Value); }
        else if (cards.Count == 0) { Text(Tx(coordinator.IsShardHost ? "shards.none.host" : "shards.none").Value); }
        else { Text(Tx("shards.note").Value); }
    }

    /// <summary>Отказ перехода на языке игрока (J110) — в окне мода и окном отказа после подтверждения (J114).</summary>
    public static LocalizedString RefusalText(string code, ushort shard) => Tx("answer." + code, ("[shard]", TransferClient.Title(shard)));

    /// <summary>«Humpback 0002 · Аванпост · игроки: Вася, Петя» (J110: номер шарда уже в имени сервера, неизвестная локация — без «?»).</summary>
    private static string ShardLine(ShardCard c)
    {
        string who = c.Players == 0 ? Tx("shard.empty").Value
            : c.PlayerNames.Length > 0 ? Tx("shard.players", ("[players]", c.PlayerNames)).Value
            : Tx("shard.count", ("[count]", c.Players.ToString())).Value;
        return string.Join(" · ", new[] { TransferClient.Title(c), c.Location, who }.Where(x => x.Length > 0));
    }

    /// <summary>J90 (PE33): бот — в резерв экипажа другой команды на сохранении в конце раунда; шард выбирается в окне подтверждения.</summary>
    private void BuildReserve()
    {
        var reserve = transfer.Reserve().ToList();
        var bots = transfer.Bots().Where(b => reserve.All(r => r.Id != b.Id)).ToList();
        var targets = transfer.Shards();
        if (!ManageHires || (bots.Count == 0 && reserve.Count == 0) || (targets.Count == 0 && reserve.Count == 0)) { return; }
        Heading("reserve");
        foreach (var (id, name) in bots)
        {
            Row(Tx("reserve.move"), Confirmed(() => transfer.ConfirmReserve(id, name, targets)), Text(name), null);
        }
        foreach (var (id, name, shard) in reserve)
        {
            string to = TransferClient.Title(shard);
            Row(Tx("cancel"), Confirmed(() => transfer.ConfirmCancelReserve(id, name, shard)), Text(Tx("reserve.pending", ("[bot]", name), ("[shard]", to)).Value, GUIStyle.Green), null);
        }
        Text(Tx("reserve.note").Value);
    }

    /// <summary>J86 (SH47–SH48): разделение на станции — отметка «остаюсь» и подлодка оставшихся; только у станции.</summary>
    private void BuildSplit()
    {
        if (split.Status is not { AtStation: true } st) { return; }
        Heading("split");
        var stayRow = RowFrame();
        // J115: без второй подлодки отметку не поставить — галочка недоступна, подсказка — та же строка «купите вторую подлодку».
        bool canStay = st.Stay || st.Candidates.Length > 0;
        new GUITickBox(new RectTransform(Vector2.One, stayRow.RectTransform), Tx("split.stay"))
        {
            Selected = st.Stay,
            Enabled = canStay,
            ToolTip = canStay ? (LocalizedString)"" : Tx("split.nosubs"),
            // ID9: «остаюсь» и снятие отметки — только после окна подтверждения (J114: окно мода закрывается; «Назад» откроет его
            // заново по статусу сервера, отметка — как была).
            OnSelected = tb =>
            {
                bool stay = tb.Selected;
                Confirmed(() => split.ConfirmStay(st, stay))();
                return true;
            },
        };
        foreach (string sub in st.Candidates.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string s = sub;
            Row(Tx(s == st.Sub ? "split.chosen" : "split.choose"), s == st.Sub ? null : Confirmed(() => split.ConfirmSub(st, s)), Text(s));
        }
        Body("split");
    }

    /// <summary>Разделы хоста: только с правом соответствующей команды F3 (у владельца сервера — все); у игрока их нет совсем.</summary>
    private void BuildHost()
    {
        if (!HostCommands.Any(Allowed)) { return; }
        Heading("host");
        if (Allowed("shards_status")) { Body("status"); }
        if (Allowed("shards_find"))
        {
            Row(Tx("find"), () => coordinator.Find(coordinator.LastStatus?.Campaign ?? 0), Body("find", inRow: true));
            foreach (var h in coordinator.Found?.Hosts ?? [])
            {
                Row(Tx("connect"), h.SteamId is { } id && Allowed("shards_connect") ? Confirmed(() => ConfirmLink(h.ServerName, () => coordinator.Connect(id))) : null,
                    Text($"{h.ServerName} · {h.Players}/{h.MaxPlayers}"));
            }
        }
        if (Allowed("shards_connect"))
        {
            // J104: SteamID64 хоста (Steam P2P) или «ip:порт» его узла (прямой IP: ЛВС, VPN); J109: узел запомнит адрес.
            InputRow(Tx("address"), addressInput, s => addressInput = s, Tx("connect"), Confirmed(ConfirmAddress));
        }
        if (Allowed("shards_bank"))
        {
            Heading("bank");
            Body("bank");
        }
        if (Allowed("shards_log_client"))
        {
            var row = RowFrame();
            new GUITickBox(new RectTransform(Vector2.One, row.RectTransform), Tx("verbose"))
            {
                Selected = Tm.Sink?.Verbose == true,
                Enabled = Tm.Sink is not null,
                OnSelected = tb =>
                {
                    Plugin.Log(TelemetrySetup.LogCommand([tb.Selected ? "on" : "off"]));
                    return true;
                },
            };
        }
        if (Allowed("shards_metrics_client"))
        {
            Heading("logs");
            Body("logs");
        }
        Heading("recent");
        Body("recent");
    }

    /// <summary>J114: связь хостов — тоже окном подтверждения (раздел владельца).</summary>
    private static void ConfirmLink(string server, Action link) =>
        ModConfirm.Show(Tx("link.title", ("[server]", server)), Tx("link.text"), (Tx("connect"), link));

    private void ConfirmAddress()
    {
        string address = (addressInput ?? "").Trim();
        if (!NodeAddress.TryParse(address, out _)) { ModConfirm.Notice(Tx("address.bad.title"), Tx("address.bad.text", ("[address]", address))); return; }
        ConfirmLink(address, () => coordinator.ConnectCommand([address]));
    }

    /// <summary>Текст раздела — те же строки, что печатают команды F3 (ModPanel).</summary>
    private string BodyText(string key)
    {
        var s = coordinator.LastStatus;
        return key switch
        {
            // J110: игроку — имя его сервера, как в списке серверов; отпечаток кампании — только в разделе владельца (status).
            "campaign" => s is not { Campaign: not 0, ShardId: not 0 } ? Tx("campaign.none").Value
                : Tx(coordinator.IsShardHost ? "campaign.host" : "campaign.player", ("[server]", OwnServerName(s.Value.ShardId))).Value,
            "find" => coordinator.Searching ? Tx("searching").Value
                : coordinator.Found is { } f ? Tx("found", ("[count]", f.Hosts.Count.ToString())).Value
                : "",
            "status" => Lines(coordinator.StatusLines()),
            "bank" => Lines(coordinator.BankLines()),
            "logs" => Lines([TelemetrySetup.LogCommand([]), .. TelemetrySetup.Summary()]),
            "recent" => Lines(ModPanel.Recent()),
            "split" => SplitText(),
            "teams" => Lines(coordinator.VisibleTeams.Select(t => Tx("teams.line", ("[shard]", TransferClient.Title(t.Shard)), ("[location]", t.Location.Length > 0 ? t.Location : "—")).Value)),
            _ => "",
        };
    }

    /// <summary>Имя своего сервера (ванильное имя сервера клиента); пусто — «Сервер кампании N».</summary>
    private static string OwnServerName(ushort shard) =>
        GameMain.Client?.ServerName is { Length: > 0 } n ? n
        : TextManager.GetWithVariables(T + "shard.n", ("[shard]", shard.ToString())).Value;

    /// <summary>Раздел строится только у станции (BuildSplit), поэтому «нет мода» и «не у станции» здесь не нужны (J110).</summary>
    private string SplitText()
    {
        if (split.Status is not { } s) { return ""; }
        if (s.Candidates.Length == 0) { return Tx("split.nosubs").Value; }
        string stayers = s.Stayers.Length == 0 ? "-" : s.Stayers.Replace("\n", ", ");
        return Tx("split.state", ("[stayers]", stayers), ("[sub]", s.Sub.Length == 0 ? "-" : s.Sub)).Value;
    }

    private static string Lines(IEnumerable<string> lines) => string.Join("\n", lines);

    // ---------------- Строительные блоки (ванильные элементы) ----------------

    private void Heading(string tag)
    {
        new GUITextBlock(new RectTransform(new Vector2(1.0f, 0.0f), list!.Content.RectTransform), Tx(tag), font: GUIStyle.SubHeadingFont)
        {
            CanBeFocused = false,
        };
    }

    private GUITextBlock Body(string key, bool inRow = false)
    {
        GUITextBlock block = inRow
            ? new GUITextBlock(new RectTransform(Vector2.One, list!.Content.RectTransform), "", font: GUIStyle.SmallFont)
            : new GUITextBlock(new RectTransform(new Vector2(1.0f, 0.0f), list!.Content.RectTransform), " ", font: GUIStyle.SmallFont, wrap: true);
        block.CanBeFocused = false;
        bodies[key] = block;
        SetBody(block, BodyText(key));
        return block;
    }

    private void SetBody(GUITextBlock block, string text)
    {
        if (block.Text.SanitizedValue == text) { return; }
        block.Text = text;
        if (!block.Wrap) { return; }
        block.CalculateHeightFromText();
        list?.RecalculateChildren();
        list?.UpdateScrollBarSize();
    }

    private GUITextBlock Text(string text, Color? color = null)
    {
        var block = new GUITextBlock(new RectTransform(new Vector2(1.0f, 0.0f), list!.Content.RectTransform), text, textColor: color, font: GUIStyle.SmallFont, wrap: true)
        {
            CanBeFocused = false,
        };
        return block;
    }

    private GUILayoutGroup RowFrame() =>
        new(new RectTransform(new Point(list!.Content.Rect.Width, GUI.IntScale(32)), list.Content.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            Stretch = true,
            RelativeSpacing = 0.02f,
        };

    /// <summary>Строка «подпись | кнопка». Подпись — уже созданный элемент списка; она переезжает в строку. action null — кнопка неактивна.</summary>
    private void Row(LocalizedString buttonText, Action? action, GUITextBlock label, LocalizedString? disabledTip = null)
    {
        var row = RowFrame();
        label.RectTransform.Parent = row.RectTransform;
        label.RectTransform.RelativeSize = new Vector2(0.72f, 1.0f);
        label.Wrap = false;
        label.CanBeFocused = true;
        var button = new GUIButton(new RectTransform(new Vector2(0.26f, 1.0f), row.RectTransform), buttonText)
        {
            Enabled = action is not null,
            OnClicked = (_, _) => { action?.Invoke(); refreshIn = 0; return true; },
        };
        // J110: длинная подпись не лезет под кнопку — режется «...» по ширине, как имена в ванильном списке серверов
        // (ToolBox.LimitString); полный текст — в подсказке. Подпись кнопки ужимается по ширине (AutoScaleHorizontal).
        button.TextBlock.AutoScaleHorizontal = true;
        row.Recalculate();
        string full = label.Text.SanitizedValue;
        label.Text = ToolBox.LimitString(full, label.Font, (int)(label.Rect.Width - label.Padding.X - label.Padding.Z));
        label.ToolTip = action is null && disabledTip is not null ? full + "\n\n" + disabledTip.Value : full;
        if (action is null && disabledTip is not null) { button.ToolTip = disabledTip; }
    }

    private void InputRow(LocalizedString hint, string value, Action<string> changed, LocalizedString buttonText, Action action)
    {
        var row = RowFrame();
        var input = new GUITextBox(new RectTransform(new Vector2(0.72f, 1.0f), row.RectTransform), value)
        {
            ToolTip = hint,
            OverflowClip = true,
        };
        input.OnTextChanged += (_, text) => { changed(text); return true; };
        var button = new GUIButton(new RectTransform(new Vector2(0.26f, 1.0f), row.RectTransform), buttonText)
        {
            OnClicked = (_, _) => { action(); refreshIn = 0; return true; },
        };
        button.TextBlock.AutoScaleHorizontal = true;
    }
}
