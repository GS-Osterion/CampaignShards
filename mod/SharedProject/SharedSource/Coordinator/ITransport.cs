// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Транспорт между узлами координатора. В игре — Steam relay-сокеты клиентской части (docs/протокол.md п.1 ★A,
// ClientSource/SteamChannel.cs через MultiTransport, J104); в тестах — заглушка в памяти. Узел опрашивает транспорт из своего Tick.
namespace CampaignShards.Coordinator;

public interface ITransport
{
    /// <summary>Свой SteamID.</summary>
    ulong LocalId { get; }

    /// <summary>Надёжная упорядоченная отправка кадра пиру; соединение транспорт открывает сам.</summary>
    void Send(ulong peer, byte[] frame);

    /// <summary>Очередной принятый кадр. <paramref name="from"/> — личность, проверенная транспортом (у Steam — SteamID соединения).</summary>
    bool TryReceive(out ulong from, out byte[] frame);
}

/// <summary>Необязательная статистика транспорта для метрик (J50): задержка до пира, если транспорт её знает.</summary>
public interface ITransportStats
{
    /// <summary>Время туда-обратно до пира, мс; null — соединения нет или транспорт не меряет.</summary>
    int? RttMs(ulong peer);
}
