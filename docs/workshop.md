<!-- Код написан ИИ: Claude (Anthropic) по постановке Lenin40k. -->
<!-- Черновик описания мода для Steam Workshop [Claude, 08.12.2026; обновлён 15.12.2026 под J109–J112, J113]. Публикация — только по слову владельца.
     Ниже два блока BBCode (Steam понимает [h1] [b] [list]) — RU и EN; копировать блок целиком в поле описания.
     Слова — по словарю PL24 (сервер кампании, владелец сервера / campaign server, host). Не утверждать непроверенное: строка «Статус» правится после испытаний (Q22 — Steam relay на двух машинах). -->

# Описание для Steam Workshop

## RU

```
[h1]CampaignShards — одна кампания, несколько мест сразу[/h1]

Экипажу одной кампании больше не нужно сидеть в одной подлодке. Часть команды ждёт на аванпосте, часть ушла в рейс — и это одна кампания с общим банком, репутацией и миром. Каждое место — свой сервер кампании, его держит один из игроков. Серверы синхронизируются теми же способами связи, что и обычная сетевая игра: через Steam или напрямую по IP (локальная сеть, в том числе виртуальная).

Главный принцип — [b]ваниль первой[/b]: мод опирается на механики игры и почти ничего не добавляет от себя. Сохранение кампании открывается и без мода.

[h1]Что уже есть[/h1]
[list]
[*][b]Переход между серверами кампании[/b] — персонаж идёт со всем инвентарём, ранами и навыками. Игра сама переподключает вас к другому серверу и сама вводит в раунд. Попросили посреди раунда — уйдёте в конце раунда, на ванильном сохранении; на дружественном аванпосте можно «Уйти сейчас». Боты, которым вы отдали приказ, идут с вами; бота можно отправить в резерв другой команды.
[*][b]Разделение на станции[/b] — отметьте «Остаюсь на станции», и при отплытии экипаж делится: одни уплывают, другие остаются на своём новом сервере кампании (ванильная загрузка сохранения). Новый сервер сам связывается с прежним. Потом команды снова сходятся; конец кампании — у всех сразу.
[*][b]Аванпост игроков (DLC Home & Harbor)[/b] — все хранилища общие для всех команд в локации: положили — видят все, взяли — пропало у всех; двое схватили одну вещь — достаётся первому, второй видит сообщение. Фабрикатор и разборщик у каждой команды свои.
[*][b]Разовые события[/b] — событие, которое уровень даёт один раз, отыгранное одной командой, другим там больше не выпадает.
[*][b]Общий банк кампании[/b] — у каждого сервера своя квота, траты в её пределах, без двойного списания; продажа — в личный кошелёк, как в ванили.
[*][b]Общая репутация[/b] у фракций и аванпостов.
[*][b]Журнал операций[/b] — сервер, который был выключен, при возвращении догоняет всё пропущенное.
[*][b]Терминал дальней связи[/b] — новый предмет на ванильных ассетах (магазин аванпоста, фабрикатор): текстовая связь между серверами на частотах 0–10000; сообщение выключенному серверу ждёт его, как почта. С терминалом на борту две команды видят друг друга на карте кампании, текст идёт и в гарнитуры.
[*][b]Логи и метрики[/b] для отладки: ServerLogs\CampaignShards в папке игры, графики в простом HTML-просмотрщике.
[/list]

[h1]Как играть[/h1]
[olist]
[*]Все включают мод.
[*]Каждый владелец сервера: «Играть по сети» → «Создать сервер», публиковать в списке серверов не обязательно. Первый начинает кампанию, остальные загружают копию её сохранения.
[*]Серверы кампании находят друг друга сами: в локальной сети, по запомненным адресам, по списку серверов Steam, а скрытые — через любой сервер кампании, с которым они уже связаны. Сервер в другой сети без Steam: владелец один раз вводит его ip:порт или SteamID64 в окне мода. Windows при первом запуске может спросить разрешение брандмауэра (UDP 27571) — разрешите частные сети.
[*]Переход: ESC → «Серверы кампании» → «Перейти» у нужного сервера. Права не нужны. Если у сервера пароль — введите его в ванильном окне «Нужен пароль».
[*]Зашли на сервер кампании из списка серверов, а ваш персонаж на другом — окно «Перенести: <имя>» или «Новый персонаж»; если персонаж есть и здесь — «Играть: <имя>» или «Поменяться на <имя>».
[*]Всё подтверждается ванильными окнами «Да/Нет». Для владельца сервера в консоли F3: [b]shards_status[/b], [b]shards_bank[/b], [b]shards_window[/b], [b]shards_connect <ip:порт | SteamID64>[/b].
[/olist]

[h1]Статус[/h1]
Экспериментальная сборка. Проверено на одной машине и на двух машинах локальной сети (общий банк и журнал); связь через Steam между двумя машинами проходит первые испытания. Если у Windows выключена сверка времени по интернету, мод один раз предложит её включить. Пока нет: прибытия на челноке возрождения, общего экземпляра аванпоста (у каждой команды свой, общие только хранилища аванпоста игроков), голосовой дальней связи, передачи сервера другому игроку кнопкой (как в ванили: владелец ушёл — сервер закрылся, кампания поднимается из сохранения).
Ожидайте ошибок и присылайте логи из ServerLogs\CampaignShards.

[h1]Требования[/h1]
Barotrauma v1.15.38.1; Windows, Linux и Mac (сборки всех трёх, вживую проверена Windows). LuaCs не нужен — мод работает на официальной системе плагинов. У всех игроков одна и та же версия мода. Моды предметов, персонажей и подлодок совместимы: всё переносится ванильным сохранением, своих списков предметов у мода нет (проверено с Trolleys, Junk and Stuff, Trashcan Armor).

[h1]Правовое[/h1]
[b]Изменённое ПО.[/b] Это модификация игры Barotrauma, а не оригинальная игра.
Barotrauma — Copyright © FakeFish Ltd 2017-2026, Undertow Games. Все права на игру принадлежат её правообладателям. Мод распространяется бесплатно и некоммерчески.

[b]Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.[/b]
```

## EN

```
[h1]CampaignShards — one campaign, many places at once[/h1]

Your crew no longer has to stick to one sub. Some of you can wait at an outpost while the rest head out on a mission — and it's still the same campaign, with a shared bank, reputation and world. Each place is its own campaign server, hosted by one of the players. The servers stay in sync over the same connections as regular multiplayer: Steam, or direct IP (LAN, including virtual LANs).

The golden rule is [b]vanilla first[/b]: the mod builds on the game's own mechanics and adds very little of its own. Your campaign save still loads without the mod.

[h1]Features[/h1]
[list]
[*][b]Move between campaign servers[/b] — your character keeps their inventory, injuries and skills. The game reconnects you to the other server and joins the round for you. Ask mid-round and you leave when the round ends, at the vanilla save; at a friendly outpost you can "Leave now". Bots following your orders come with you, and you can send a bot to another crew's reserve bench.
[*][b]Split up at a station[/b] — tick "Stay at the station", and when the sub departs the crew splits: some sail off, the rest stay behind on their own new campaign server (vanilla save loading). The new server links up with the old one by itself. Crews can meet up again later, and the campaign ends for everyone at once.
[*][b]Player outpost (Home & Harbor DLC)[/b] — every storage at the location is shared by all crews: put something in and everyone sees it, take it out and it's gone for everyone. If two players grab the same item, the first one gets it and the other gets a message. Each crew keeps its own fabricator and deconstructor.
[*][b]One-time events[/b] — an event a level only offers once, once played by one crew, won't come up for the others there.
[*][b]Shared campaign bank[/b] — each server gets a quota, spending stays within it, nothing is charged twice; sales go to your personal wallet, as in vanilla.
[*][b]Shared reputation[/b] with factions and outposts.
[*][b]Operation journal[/b] — a server that was offline catches up on everything it missed when it comes back.
[*][b]Long-range terminal[/b] — a new item made from vanilla assets (outpost store, fabricator): text messages between servers on channels 0–10000; a message to an offline server waits for it like mail. With a terminal aboard, two crews can see each other on the campaign map, and messages also go out over headsets.
[*][b]Logs and metrics[/b] for debugging: ServerLogs\CampaignShards in the game folder, with graphs in a simple HTML viewer.
[/list]

[h1]How to play[/h1]
[olist]
[*]Everyone enables the mod.
[*]Each host: "Multiplayer" → "Host Server" (no need to list it publicly). The first host starts the campaign; the others load a copy of its save.
[*]Campaign servers find each other on their own: over LAN, by remembered addresses, through the Steam server list — and unlisted ones through any campaign server they're already linked to. For a server on another network without Steam, the host enters its ip:port or SteamID64 in the mod window once. Windows may ask for firewall access the first time (UDP 27571) — allow private networks.
[*]To move: ESC → "Campaign servers" → "Move" next to the server you want. No permissions needed. If the server has a password, enter it in the vanilla "Password required" box.
[*]Joined a campaign server from the server list while your character is on another one? You'll be offered "Bring <name>" or "New character"; if you already have a character here too — "Play <name>" or "Swap with <name>".
[*]Everything is confirmed with vanilla Yes/No dialogs. For hosts, in the F3 console: [b]shards_status[/b], [b]shards_bank[/b], [b]shards_window[/b], [b]shards_connect <ip:port | SteamID64>[/b].
[/olist]

[h1]Status[/h1]
Experimental. Tested on one machine and on two machines over LAN (shared bank and journal); Steam between two machines is in early testing. If Windows internet time sync is off, the mod suggests turning it on once. Not yet: arriving on the respawn shuttle, a single shared outpost (each crew has its own; only player outpost storage is shared), long-range voice, handing your server over to another player from a menu (as in vanilla, the server closes when the host leaves; the campaign resumes from the save).
Expect bugs — please send logs from ServerLogs\CampaignShards.

[h1]Requirements[/h1]
Barotrauma v1.15.38.1 on Windows, Linux or Mac (builds for all three; tested live on Windows). No LuaCs needed — the mod uses the official plugin system. All players need the same mod version. Mods that add items, characters and subs are compatible: everything travels through the vanilla save, and the mod keeps no item lists of its own (tested with Trolleys, Junk and Stuff, Trashcan Armor).

[h1]Legal[/h1]
[b]Modified Software.[/b] This is a modification of Barotrauma and is not the original software.
Barotrauma — Copyright © FakeFish Ltd 2017-2026, Undertow Games. All rights to the game belong to their respective owners. The mod is free and non-commercial.

[b]Code written by AI: Claude (Anthropic), designed by Lenin40k.[/b]
```
