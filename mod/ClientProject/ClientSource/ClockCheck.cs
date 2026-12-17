// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// J101 (Q107): общие хранилища сверяют время операций разных машин (StorageSync: «из прошлого захода» — старше 60 с).
// Часы Windows обычно сверяются по интернету сами; если сверка выключена — один раз ванильное окно (ID9) с советом.
// Только чтение реестра службы времени Windows (W32Time), один раз за запуск; любой сбой — молча (только лог).
// Не Windows (Linux, Proton) — проверки нет.
using Barotrauma;
using Microsoft.Win32;

namespace CampaignShards;

internal static class ClockCheck
{
    private static bool done;

    /// <summary>Каждый кадр (PluginOnPostUpdate) до первого раза, когда есть экран: проверить и, если надо, показать окно.</summary>
    public static void Update(float _)
    {
        if (done || Screen.Selected is null) { return; }
        done = true;
        try
        {
            if (!OperatingSystem.IsWindows() || SyncEnabled() is not false) { return; }
            Plugin.Log("clock: Windows time sync is off (W32Time NoSync or disabled) — shared outpost storages may lose or double items if clocks drift");
            new GUIMessageBox(TextManager.Get("campaignshards.clock.title"), TextManager.Get("campaignshards.clock.text"));
        }
        catch (Exception ex)
        {
            Plugin.Log($"clock: check skipped: {ex.Message}");
        }
    }

    /// <summary>false — сверка точно выключена; true — включена; null — не понять (нет ключей, нет прав).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool? SyncEnabled()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\W32Time");
        if (service is null) { return null; }
        if (service.GetValue("Start") is int start && start == 4) { return false; }   // служба отключена
        using var parameters = service.OpenSubKey("Parameters");
        if (parameters?.GetValue("Type") is not string type) { return null; }
        return !type.Equals("NoSync", StringComparison.OrdinalIgnoreCase);
    }
}
