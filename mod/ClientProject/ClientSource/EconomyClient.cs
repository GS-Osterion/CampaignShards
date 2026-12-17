// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Журнал операций на клиенте (этап 4; CLAUDE.md KO24–KO31, ИЗМЕНЕНИЯ J45): LedgerService на узле координатора.
// Хост шарда — EconomyHost: посредник между журналом и своей серверной частью (кадры Economy, ★A); журнал — в сейве
// кампании через сервер. Игрок без шарда — журнал в своём файле рядом с ванильными сейвами мультиплеера.
using System.Xml.Linq;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class EconomyClient
{
    private readonly LedgerService ledger;
    private readonly EconomyHost? host;
    private readonly string ownFile;

    public EconomyClient(CoordinatorNode node, ulong epochSeconds, Func<bool> isHot)
    {
        ledger = new LedgerService(node, epochSeconds, Plugin.Log) { IsHot = isHot };
        ownFile = OwnFile(node.Config.Campaign);
        if (node.Config.Self.Role == NodeRole.ShardHost)
        {
            host = new EconomyHost(ledger, f => Plugin.GameNetwork.Send(NetworkHeaders.Economy, new EconomyFrameNet { Payload = f.Encode() }), Plugin.Log);
            host.Start();
            return;
        }
        ledger.Persist = SaveOwnFile;
        if (File.Exists(ownFile))
        {
            int n = ledger.Ledger.Merge(XElement.Load(ownFile));
            Plugin.Log($"journal: {n} entries from {ownFile}");
        }
    }

    public void Tick(TimeSpan now) => ledger.Tick(now);

    public void OnFrame(EconomyFrameNet net) => host?.OnFrame(EconomyFrame.Decode(net.Payload ?? []));

    /// <summary>Игрок: журнал в своём файле (docs/протокол.md п.5 ★A), свой файл на кампанию — по отпечатку (KO39, J59).</summary>
    private static string OwnFile(ulong campaign) =>
        Path.Combine(SaveUtil.DefaultMultiplayerSaveFolder, "CampaignShards", $"journal-{CampaignKey.Hex(campaign)}.xml");

    private void SaveOwnFile(XElement xml)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ownFile)!);
            string tmp = ownFile + ".tmp";
            xml.Save(tmp);
            File.Move(tmp, ownFile, overwrite: true);
        }
        catch (IOException e)
        {
            Plugin.Log($"journal: cannot write {ownFile}: {e.Message}");
        }
    }

    /// <summary>Строки shards_bank — те же в F3 и в окне мода (ModPanel.Journal, J60).</summary>
    public IEnumerable<string> Status() => host?.Status() ?? ModPanel.Journal(ledger, hostReady: null);
}
