Code written by AI: Claude (Anthropic), designed and directed by Lenin40k.

# Code map — where to look

A guide to the code in `mod/` for someone who knows the Barotrauma source. Paths below are relative to `mod/`.
Comments in the code are in Russian; labels like `KO24`, `SH55`, `PE11` point to one-line design facts in
`карта/*.md` (`KO` coordinator, `SH` shards, `PE` transfer, `SV` long-range terminal, `EN` facts about the game
code), and `J<N>` points to a decision in `ИЗМЕНЕНИЯ.md`.

## Concepts in 30 seconds
- **Shard** = one session (one server process) of a campaign. A campaign can run as several shards at once.
- **Coordinator** = peer-to-peer link between the shard hosts. No central server: every host runs a coordinator
  node and talks to the other hosts directly.
- **Where the node lives:** in the *client* of the shard's host (it has Steam for P2P). The server part of the same
  shard talks to it through the vanilla plugin network messages (`IGameNetwork`): game state goes up, decisions
  come down.
- **Ledger** = shared operation log of the campaign (money, reputation, world steps, terminal text, storage).
  Every host keeps a copy; operations carry vector clocks and replay into the same state on every host.
- **Transfer** = moving a character between shards: a two-phase commit of the vanilla `CharacterCampaignData`.
- **Split / merge** = at departure from a station, players who chose to stay become a new shard with the second
  sub; when shards meet at one station again, they merge back.

## Start here
| File | What |
|---|---|
| `SharedProject/SharedSource/Plugin.cs` | Plugin entry point (BaseBaroPlugin template), network message headers between server and client |
| `ServerProject/ServerSource/PluginServer.cs` | Server side: wires up all the agents below, console commands |
| `ClientProject/ClientSource/PluginClient.cs` | Client side: hosts the coordinator node, relays frames to/from its server |
| `ContentPackageBuilder/PluginInfo.xml` | Plugin manifest (Windows, Linux, Mac builds) |

## Coordinator — `SharedProject/SharedSource/Coordinator/` (no game dependencies, unit-tested)
| File | What |
|---|---|
| `CoordinatorNode.cs` | Node core: handshake (Hello/HelloOk), heartbeats, peer availability, routing to sinks |
| `Envelope.cs`, `Wire.cs`, `Messages.cs` | Frame envelope, message type numbers, binary encoding; protocol spec in `docs/протокол.md` |
| `ITransport.cs`, `Channels.cs` | Transport abstraction; several channels per peer with failover |
| `FrameSeal.cs` | Channel encryption: AES-256-GCM, key derived from the campaign secret |
| `CampaignKey.cs` | Campaign secret stored in the save, fingerprint, proof that a peer belongs to the campaign |
| `VectorClock.cs` | Vector clocks for the ledger |
| `Ledger.cs` | Operation log: operation kinds, ordering, state replay, state hash |
| `LedgerService.cs` | Log sync between hosts, money quotas per shard, reconciliation, a shard leaving |
| `EconomyFrame.cs`, `EconomyHost.cs`, `ShardBank.cs` | Money and reputation: frames to the server part, the shard's spendable bank |
| `WorldDelta.cs` | World state between rounds (map, factions, stores, missions) and merging the worlds of several shards |
| `Transfer.cs` | Character transfer: Begin → Accept → Commit/Abort, retries, decided only by the source |
| `TransferPackage.cs`, `TransferJournal.cs` | Transfer payload (vanilla character data, deflate, SHA-256); crash-safe transfer journal on disk |
| `CharacterSeek.cs` | Player joins another shard via the server list: find which shard holds their character, offer to bring it |
| `StorageSync.cs` | Shared outpost storages across shards in the same location |
| `EventClaims.cs` | One-time events: the first shard to finish one claims it for the whole campaign |
| `ShardCards.cs`, `TeamSighting.cs` | What a player sees about the other shards: name, players, location, terminal |
| `JoinPoints.cs`, `PeerBook.cs`, `MoveRefusal.cs` | Where players can connect to a shard; remembered host addresses; reasons a move is refused |
| `TerminalText.cs`, `TerminalShown.cs` | Long-range terminal messages between shards, which lines are already shown |

## Shared game-side code — `SharedProject/SharedSource/`
| File | What |
|---|---|
| `Split.cs` | Split rule: who stays, who leaves, which sub, who becomes the new host |
| `Channels/LidgrenChannel.cs` | LAN/IP channel on the vanilla Lidgren library (besides Steam P2P) |
| `LongRangeTerminal.cs` | The long-range terminal item logic shared by server and client |
| `ModPanel.cs`, `ModCommands.cs` | Live campaign hosts from Steam lobbies; console commands and permissions |
| `ShardServerName.cs`, `SettingsRestore.cs` | Shard server name in the browser; restoring vanilla server settings after a crash |
| `Telemetry/` | Structured logs and metrics |

## Server agents — `ServerProject/ServerSource/`
| File | What |
|---|---|
| `TransferAgent.cs` | Game side of transfer: freeze (GodMode + locked inventory), pack, despawn, spawn on arrival, reconnect the player |
| `SplitAgent.cs` | "Stay at the station" marks and splitting at departure |
| `MergeAgent.cs` | Merging shards that meet at one station |
| `EconomyAgent.cs` | Watches wallet, purchases and reputation each tick, turns them into ledger operations |
| `WorldAgent.cs` | Snapshots the world at round end, applies the merged world |
| `StorageAgent.cs` | Shared outpost storages: put/take become ledger operations |
| `EventClaimAgent.cs`, `FinaleAgent.cs` | One-time events; campaign end for all shards |
| `ServerJoins.cs`, `ServerNameAgent.cs` | Join points and shard cards for players; server name and campaign tag in the browser |
| `TeamsAgent.cs`, `TerminalAgent.cs` | Other crews on the campaign map; long-range terminal in-round |
| `*SelfTest*.cs` | In-game self-tests (run by `tools/run-*-selftest.ps1` on hidden servers) |

## Client — `ClientProject/ClientSource/`
| File | What |
|---|---|
| `ModWindow.cs`, `ModConfirm.cs` | The mod window from the pause menu (ESC) and its confirm dialog; vanilla `GUIMessageBox` only |
| `TransferClient.cs`, `ArrivalClient.cs` | Move to another shard; bring your character when joining another shard |
| `SplitClient.cs` | "Stay at the station" toggle |
| `EconomyClient.cs` | Ledger storage for the node on the client |
| `SteamChannel.cs` | Steam P2P channel for the coordinator (virtual port 27571) |
| `TeamsOnMap.cs` | Other crews drawn on the campaign map (official `PluginCampaignMapDrawLocation` hook) |
| `ClockCheck.cs` | Warns once if Windows time sync is off (storages compare timestamps across machines) |

## Content — `ContentPackageBuilder/`
`Items/longrangeterminal.xml` (terminal item), `Texts/English.xml` and `Texts/Russian.xml` (all visible strings).

## Tests and tools
| Path | What |
|---|---|
| `Tests/CampaignShards.Tests/` | Unit tests of the coordinator and shared logic (`dotnet test`) |
| `tools/ShardLauncher/` | Starts several hidden dedicated servers of one campaign on one machine for demos and self-tests |
| `tools/run-*-selftest.ps1` | One script per self-test: transfer, split, world, economy, storage, terminal, cold shard, crash during transfer, other mods |
| `tools/run-two-shards.ps1` | Two shards of one campaign for manual play |

The scripts take the game folder from `-Game` or the `BAROTRAUMA_DIR` environment variable, and put servers and
logs into `mod/work/` (or `CAMPAIGNSHARDS_WORK`, if set).

## Design documents (Russian)
`ПОСТАНОВКА.md` — original task; `карта/` — design facts by topic; `ИЗМЕНЕНИЯ.md` — decision log;
`docs/протокол.md` — coordinator protocol; `docs/испытания.md` — how to test.
