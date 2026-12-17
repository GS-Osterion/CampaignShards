Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.

# CampaignShards — мультисессии кампании Barotrauma

**Изменённое ПО / Modified Software.** Это модификация игры Barotrauma, а не оригинальная игра. This is a
modification of Barotrauma and is not the original software (EULA п.1.5).

Barotrauma — Copyright © FakeFish Ltd 2017-2026, Undertow Games. Все права на игру принадлежат её правообладателям
(EULA п.2.2.6). Мод распространяется только некоммерчески (EULA п.1.4, п.1.6).

Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.

## Что это
Одна кампания на нескольких серверах сразу. Команда может разделиться на станции: часть уплывает, часть остаётся
со второй подлодкой на своём сервере той же кампании. Общие деньги, репутация и карта; персонажи переходят между
серверами со всеми вещами, ранами и навыками.

- **Переход** — ESC → «Серверы кампании» → «Перейти». Между раундами — сразу, во время раунда — в его конце.
  Переподключение и вход в раунд — автоматически.
- **Терминал дальней связи** — разговор с командами на других серверах кампании.
- **Мод нужен** на сервере и у каждого игрока; сохранение кампании открывается и без мода.

## What it is
One campaign on several servers at once. The crew can split up at a station: some sail on, others stay with a second
sub on their own server of the same campaign. Shared money, reputation and map; characters move between servers with
all their items, wounds and skills.

- **Moving** — ESC → "Campaign servers" → "Move". Between rounds — right away, during a round — at its end.
  Reconnecting and joining the round are automatic.
- **Long-range terminal** — talk to crews on other servers of the campaign.
- **The mod is needed** on the server and by every player; the campaign save also opens without the mod.

## Сборка
`dotnet build CampaignShards.slnx -c Release` — пакет мода появится в `bin/LocalMods/CampaignShards`.
`dotnet test CampaignShards.slnx` — тесты, сверка локалей (TextsTests) и проверка метки ИИ.
