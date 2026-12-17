Code written by AI: Claude (Anthropic), designed and directed by Lenin40k.

# CampaignShards — split the crew within one Barotrauma campaign

**Modified Software.** This is a modification of Barotrauma and is not the original software (EULA 1.5).
Barotrauma — Copyright © FakeFish Ltd 2017-2026, Undertow Games. All rights to the game belong to its owners
(EULA 2.2.6). The mod is distributed on a non-commercial basis only (EULA 1.4, 1.6).

## The idea
Players in one multiplayer campaign don't have to stay together. Part of the crew can stay at a station while
others sail on, or everyone can go together. The campaign stays shared either way: each group plays in its own
session, and the groups can merge back later.

- **Splitting and merging:** one campaign runs as several sessions (servers) at once, with shared money,
  reputation and map.
- **Transfer:** characters move between sessions and keep their items, wounds and skills.
- **Vanilla first:** all interaction goes through vanilla dialogs, the mod uses the official plugin system,
  and the save still loads without the mod.

Why it matters: players depend on each other less, and nobody has to wait for the whole crew. It also opens the
way to "dedicated servers" for many people: one persistent campaign that a large community plays in parallel.

**To FakeFish:** please treat the idea, the design and the code as yours. Use any of it freely and at no cost,
including in the commercial game.

## Where things are
A file-by-file guide to the code: [`CODE_MAP.md`](CODE_MAP.md).

| Path | What |
|---|---|
| `mod/` | The mod itself (C#, official plugin system): build, install and usage in [`mod/README.md`](mod/README.md) (RU + EN) |
| `mod/SharedProject/SharedSource/Coordinator/` | Coordinator: shared campaign state between sessions |
| `mod/ServerProject/ServerSource/TransferAgent.cs` | Character transfer between sessions |
| `mod/Tests/` | Tests and self-tests |
| `docs/протокол.md` | Coordinator protocol (Russian) |
| `docs/workshop.md` | Workshop description (Russian and English) |
| `карта/` | Design notes by topic: shards, coordinator, transfer, engine facts (Russian) |
| `ИЗМЕНЕНИЯ.md` | Decision log J1…J115: every decision with reason and consequences (Russian) |
| `ПОСТАНОВКА.md` | Original task statement (Russian) |

Most design notes are in Russian. Questions are welcome: happy to explain any part in English.

## Build
`dotnet build mod/CampaignShards.slnx -c Release` (.NET SDK; references the official
`Barotrauma.ReferenceAssemblies` NuGet packages). Details in [`mod/README.md`](mod/README.md).
