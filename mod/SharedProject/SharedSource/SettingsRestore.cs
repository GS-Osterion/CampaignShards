// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Возврат имени хоста и сообщения сервера в serversettings.xml после падения процесса (CLAUDE.md SH45, ИЗМЕНЕНИЯ J75; Q69, Q72).
// Ваниль сохраняет настройки посреди кампании с именем шарда и меткой отпечатка (EN152, EN155), а мод возвращал их только
// при нормальном выходе (ProcessExit). Теперь, пока имя или метка наши, рядом с serversettings.xml лежит заметка мода:
// процесс (PID и время старта), имя хоста, имя шарда. Нормальный выход заметку убирает; осталась, а процесса нет — прошлый
// упал: при старте сервера и клиента файл чинится (имя шарда -> имя хоста, метка снята), сервер берёт имя хоста себе.
// Без Harmony: только файлы и ванильные свойства.
using System.Diagnostics;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using CampaignShards.Coordinator;

namespace CampaignShards;

/// <summary>Что мод поменял в настройках сервера и кто (процесс). Original/Applied null — имя не менял.</summary>
public sealed record SettingsMarker(int Pid, long StartTicks, string? Original, string? Applied, bool Tagged)
{
    public static SettingsMarker ForThisProcess(string? original, string? applied, bool tagged)
    {
        using var p = Process.GetCurrentProcess();
        return new SettingsMarker(p.Id, p.StartTime.ToUniversalTime().Ticks, original, applied, tagged);
    }
}

public static class SettingsRestore
{
    /// <summary>Заметка мода — рядом с ванильным serversettings.xml (тот же каталог процесса, EN52).</summary>
    public const string MarkerFile = "campaignshards_serversettings.xml";

    // Имена атрибутов — имена сохраняемых свойств ванили (ServerSettings.ServerName, ServerMessageText; EN152, EN155).
    private const string NameAttr = "ServerName", MessageAttr = "ServerMessageText";

    public static void Save(string markerPath, SettingsMarker m)
    {
        var root = new XElement("campaignshards",
            new XAttribute("pid", m.Pid),
            new XAttribute("start", m.StartTicks.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("tagged", m.Tagged));
        if (m.Original is not null) { root.Add(new XAttribute("original", m.Original)); }
        if (m.Applied is not null) { root.Add(new XAttribute("applied", m.Applied)); }
        new XDocument(root).Save(markerPath);
    }

    public static SettingsMarker? Load(string markerPath)
    {
        if (!File.Exists(markerPath)) { return null; }
        var r = XDocument.Load(markerPath).Root;
        if (r is null) { return null; }
        return new SettingsMarker(
            int.Parse(r.Attribute("pid")?.Value ?? "0", CultureInfo.InvariantCulture),
            long.Parse(r.Attribute("start")?.Value ?? "0", CultureInfo.InvariantCulture),
            r.Attribute("original")?.Value,
            r.Attribute("applied")?.Value,
            bool.TryParse(r.Attribute("tagged")?.Value, out bool t) && t);
    }

    /// <summary>Процесс заметки жив: тот же PID и то же время старта (PID мог достаться другому процессу).</summary>
    public static bool IsAlive(SettingsMarker m)
    {
        try
        {
            using var p = Process.GetProcessById(m.Pid);
            return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == m.StartTicks;
        }
        catch (Exception) { return false; }   // нет процесса или нет доступа к нему — считаем мёртвым
    }

    /// <summary>
    /// Вернуть в файл имя хоста (если там наше имя шарда) и снять метку отпечатка. true — файл изменён.
    /// Имя трогаем только при точном совпадении с тем, что ставил мод: ручную смену хоста не перебиваем.
    /// </summary>
    public static bool RestoreFile(string settingsPath, string? original, string? applied, bool stripTag)
    {
        if (!File.Exists(settingsPath)) { return false; }
        var doc = XDocument.Load(settingsPath);
        bool changed = false;
        var msg = doc.Root?.Attribute(MessageAttr);
        if (stripTag && msg is not null && CampaignTag.Parse(msg.Value) is not null)
        {
            msg.Value = CampaignTag.Strip(msg.Value);
            changed = true;
        }
        var name = doc.Root?.Attribute(NameAttr);
        if (original is not null && applied is not null && name is not null && name.Value == applied)
        {
            name.Value = original;
            changed = true;
        }
        if (!changed) { return false; }
        using var writer = XmlWriter.Create(settingsPath, new XmlWriterSettings { Indent = true, NewLineOnAttributes = true });
        doc.Save(writer);
        return true;
    }

    /// <summary>
    /// При старте процесса: заметка прошлого процесса, который не вышел нормально, -> файл починен, заметка убрана.
    /// Возвращает заметку упавшего (сервер возьмёт из неё имя хоста) или null — чинить нечего / прошлый ещё жив.
    /// Заметки нет, а метка в файле есть (упал мод до J75) — метка снимается: она всегда ставится модом.
    /// </summary>
    public static SettingsMarker? RecoverAfterCrash(string settingsPath, string markerPath, Func<SettingsMarker, bool> isAlive, Action<string> log)
    {
        try
        {
            var m = Load(markerPath);
            if (m is not null && isAlive(m)) { return null; }
            bool fixedFile = RestoreFile(settingsPath, m?.Original, m?.Applied, stripTag: true);
            if (m is not null) { File.Delete(markerPath); }
            if (fixedFile || m is not null)
            {
                log(m is null
                    ? $"server settings: campaign tag left in {settingsPath} removed"
                    : $"server settings: previous process {m.Pid} did not exit cleanly -> {settingsPath}: host's own name \"{m.Original}\" and message back (was \"{m.Applied}\")");
            }
            return m;
        }
        catch (Exception e)
        {
            log($"server settings: could not recover {settingsPath}: {e.Message}");
            return null;
        }
    }
}
