// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Окно подтверждения действий окна мода (J114). Lenin40k, 15.12: «Все кнопки должны закрывать окно мода, и переводить на
// "подтверждение", а оттуда уже туда, куда надо. Или обратно или в игру.» Кнопка действия окна мода закрывает окно и открывает
// здесь одно ванильное окно (ID9; тип Warning, как подтверждения ванили Wizard.cs:104): вариант действия — выполнить и остаться
// в игре; «Назад» и ESC — снова окно мода. Отказ сервера после подтверждения — тем же окном с кнопками «Назад» и «ОК».
// Открыто всегда одно: новое закрывает прежнее.
using Barotrauma;
using Barotrauma.Networking;

namespace CampaignShards;

internal static class ModConfirm
{
    private static GUIMessageBox? box;
    private static GameClient? shownFor;
    private static Action? onEscape;

    /// <summary>Открыть окно мода снова — «Назад»; задаёт ModWindow.</summary>
    public static Action? ReopenWindow { get; set; }

    public static bool IsOpen => box is { Closed: false };

    /// <summary>Подтверждение: варианты действия, «Назад» последней; ESC — тоже «Назад».</summary>
    public static void Show(LocalizedString title, LocalizedString text, params (LocalizedString Label, Action Act)[] choices) =>
        Open(title, text, [.. choices, (TextManager.Get("Back"), Back)], Back);

    /// <summary>Отказ или ошибка после подтверждения: «Назад» — в окно мода, «ОК» и ESC — в игру.</summary>
    public static void Notice(LocalizedString title, LocalizedString text) =>
        Open(title, text, [(TextManager.Get("Back"), Back), (TextManager.Get("OK"), () => { })], null);

    private static void Back() => ReopenWindow?.Invoke();

    private static void Open(LocalizedString title, LocalizedString text, (LocalizedString Label, Action Act)[] buttons, Action? escape)
    {
        Close();
        // Без размера: ширина вида Warning — ванильная (1.5 обычной), высоту ваниль подгоняет под текст и столбец кнопок (GUIMessageBox.cs:112).
        var b = new GUIMessageBox(title, text, buttons.Select(x => x.Label).ToArray(), type: GUIMessageBox.Type.Warning);
        for (int i = 0; i < buttons.Length; i++)
        {
            Action act = buttons[i].Act;
            b.Buttons[i].OnClicked = (_, _) =>
            {
                Close();
                act();
                return true;
            };
        }
        box = b;
        shownFor = GameMain.Client;
        onEscape = escape;
    }

    /// <summary>Закрыть без действия (переподключение, выгрузка мода, окно мода открыто заново).</summary>
    public static void Close()
    {
        if (box is { Closed: false } b) { b.Close(); }
        box = null;
        onEscape = null;
    }

    /// <summary>Окно — про этот сервер: сменился клиент (переподключение, выход в меню) — закрыть.</summary>
    public static void Update()
    {
        if (box is { Closed: true }) { box = null; }
        if (box is not null && GameMain.Client != shownFor) { Close(); }
    }

    /// <summary>ESC при открытом подтверждении: «Назад» (у отказа — «ОК»), а не меню паузы поверх (EN158).</summary>
    public static bool OnEscape()
    {
        if (box is not { Closed: false } b || GUIMessageBox.VisibleBox != b) { return false; }
        var escape = onEscape;
        Close();
        escape?.Invoke();
        return true;
    }
}
