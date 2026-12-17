// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Транспорт-заглушка: узлы в одном процессе, кадры — через очереди в памяти. Можно «обрезать» узел — его кадры теряются.
using CampaignShards.Coordinator;

namespace CampaignShards.Tests;

public sealed class InMemoryNetwork
{
    private readonly Dictionary<ulong, Queue<(ulong, byte[])>> mailboxes = new();
    private readonly HashSet<ulong> cut = new();

    public int Sent { get; private set; }
    public int Dropped { get; private set; }

    /// <summary>Выборочный обрыв: кадр, для которого функция вернула true, теряется (тесты переноса).</summary>
    public Func<ulong, ulong, byte[], bool>? DropIf { get; set; }

    public InMemoryTransport Join(ulong id)
    {
        mailboxes[id] = new Queue<(ulong, byte[])>();
        return new InMemoryTransport(this, id);
    }

    /// <summary>Узел пропал из сети: всё от него и к нему теряется.</summary>
    public void Cut(ulong id) => cut.Add(id);
    public void Heal(ulong id) => cut.Remove(id);

    /// <summary>Подбросить кадр, будто он пришёл от <paramref name="claimedFrom"/> (личность транспорта).</summary>
    public void Inject(ulong to, ulong claimedFrom, byte[] frame) => mailboxes[to].Enqueue((claimedFrom, frame));

    internal void Deliver(ulong from, ulong to, byte[] frame)
    {
        Sent++;
        if (cut.Contains(from) || cut.Contains(to) || !mailboxes.TryGetValue(to, out var box) || DropIf?.Invoke(from, to, frame) == true)
        {
            Dropped++;
            return;
        }
        box.Enqueue((from, frame));
    }

    internal bool Take(ulong id, out ulong from, out byte[] frame)
    {
        if (mailboxes[id].TryDequeue(out var item))
        {
            (from, frame) = item;
            return true;
        }
        from = 0;
        frame = [];
        return false;
    }
}

public sealed class InMemoryTransport(InMemoryNetwork net, ulong id) : ITransport
{
    public ulong LocalId => id;
    public void Send(ulong peer, byte[] frame) => net.Deliver(id, peer, frame);
    public bool TryReceive(out ulong from, out byte[] frame) => net.Take(id, out from, out frame);
}
