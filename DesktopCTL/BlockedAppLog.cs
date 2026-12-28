using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using System.Xml.Linq;

namespace DesktopCTL;

/// <summary>
/// Windows の実行判定（AppLocker）の記録から、起動アカウントで止まったものを読む（設定状況の画面用。読むだけ）。
/// 8004・8022＝止めた、8003・8021＝記録だけのモードで「止まるはずだった」もの。
/// </summary>
internal static class BlockedAppLog
{
    private const int MaxEvents = 5000;

    public sealed record Item(string Name, string Target, bool IsPackage, bool Stopped, int Count, DateTime Last);

    public sealed record Result(List<Item> Items, string? Error);

    private static readonly Dictionary<string, string> PackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.ScreenSketch"] = "Snipping Tool（画面の切り取り）",
        ["Microsoft.WindowsNotepad"] = "メモ帳",
        ["Microsoft.WindowsCalculator"] = "電卓",
        ["Microsoft.Windows.Photos"] = "フォト",
        ["Microsoft.WindowsStore"] = "Microsoft Store",
        ["Microsoft.StorePurchaseApp"] = "Microsoft Store の購入の部品",
        ["Microsoft.WidgetsPlatformRuntime"] = "ウィジェットの部品",
        ["Microsoft.YourPhone"] = "スマートフォン連携",
        ["Microsoft.MicrosoftOfficeHub"] = "Microsoft 365 Copilot",
        ["windows.immersivecontrolpanel"] = "Windowsの設定"
    };

    private sealed class Tally
    {
        public string Target = string.Empty;
        public bool IsPackage;
        public bool Stopped;
        public int Count;
        public DateTime Last;
    }

    public static Result Read(string account, AdminPolicy? policy)
    {
        string sid;
        try
        {
            sid = new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (Exception ex)
        {
            return new Result(new(), $"{account} の識別子を読めませんでした（{ex.Message}）。");
        }

        var found = new Dictionary<(string, bool), Tally>();
        var errors = new List<string>();
        foreach (var (log, query) in new[]
                 {
                     ("Microsoft-Windows-AppLocker/EXE and DLL", "*[System[(EventID=8003 or EventID=8004)]]"),
                     ("Microsoft-Windows-AppLocker/Packaged app-Execution", "*[System[(EventID=8021 or EventID=8022)]]")
                 })
        {
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query) { ReverseDirection = true });
                for (int n = 0; n < MaxEvents; n++)
                {
                    using var record = reader.ReadEvent();
                    if (record == null) break;
                    var data = XDocument.Parse(record.ToXml()).Descendants().ToLookup(e => e.Name.LocalName, e => e.Value);
                    if (!string.Equals(data["TargetUser"].FirstOrDefault(), sid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string? package = data["Package"].FirstOrDefault();
                    string? target = package ?? data["FullFilePath"].FirstOrDefault(s => s.Length > 0) ?? data["FilePath"].FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(target)) continue;
                    bool stopped = record.Id is 8004 or 8022;
                    var key = (target.ToUpperInvariant(), stopped);
                    if (!found.TryGetValue(key, out var tally))
                    {
                        // 新しい順に読むため、最初に見つけた日時が最後に止まった日時。
                        found[key] = tally = new Tally
                        {
                            Target = target,
                            IsPackage = package != null,
                            Stopped = stopped,
                            Last = record.TimeCreated ?? DateTime.MinValue
                        };
                    }
                    tally.Count++;
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"BlockedAppLog: Windows の記録を読めなかった log={log}", ex);
                errors.Add(ex.Message);
            }
        }

        var items = found.Values
            .Select(t => new Item(NameOf(t.Target, t.IsPackage, policy), t.Target, t.IsPackage, t.Stopped, t.Count, t.Last))
            .OrderByDescending(i => i.Last)
            .ToList();
        ExecutionLogger.Info($"BlockedAppLog: account={account} items={items.Count} errors={errors.Count}");
        return new Result(items, errors.Count == 0
            ? null
            : "Windows の記録の一部を読めませんでした（" + string.Join(" / ", errors.Distinct()) + "）。");
    }

    /// <summary>今のアカウントで、その間に止まったもの（古い順）。「試して直す」が、試しの終わりに読む。</summary>
    public static List<(DateTime At, string Target)> ReadBetween(DateTime from, DateTime to)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User!.Value;
        var result = new List<(DateTime At, string Target)>();
        string time = $"TimeCreated[@SystemTime>='{from.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}' and @SystemTime<='{to.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']";
        foreach (var (log, id) in new[] { ("Microsoft-Windows-AppLocker/EXE and DLL", 8004), ("Microsoft-Windows-AppLocker/Packaged app-Execution", 8022) })
        {
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[(EventID={id}) and {time}]]"));
                while (result.Count < MaxEvents && reader.ReadEvent() is { } record)
                    using (record)
                    {
                        var data = XDocument.Parse(record.ToXml()).Descendants().ToLookup(e => e.Name.LocalName, e => e.Value);
                        if (!string.Equals(data["TargetUser"].FirstOrDefault(), sid, StringComparison.OrdinalIgnoreCase)) continue;
                        string? target = data["Package"].FirstOrDefault() ?? data["FullFilePath"].FirstOrDefault(s => s.Length > 0) ?? data["FilePath"].FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(target)) result.Add((record.TimeCreated ?? from, target));
                    }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"BlockedAppLog: Windows の記録を読めなかった log={log}", ex);
            }
        }
        return result.OrderBy(b => b.At).ToList();
    }

    internal static string NameOf(string target, bool isPackage, AdminPolicy? policy)
    {
        if (isPackage)
        {
            if (PackageNames.TryGetValue(target, out var known)) return known;
            return policy?.Apps.FirstOrDefault(a =>
                AppCatalog.FamilyOf(a.Key)?.StartsWith(target + "_", StringComparison.OrdinalIgnoreCase) == true)?.Name ?? target;
        }
        var app = policy?.Apps.FirstOrDefault(a => a.Key.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (app != null) return app.Name;
        try
        {
            string? description = File.Exists(target) ? FileVersionInfo.GetVersionInfo(target).FileDescription : null;
            if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
        }
        catch { }
        return Path.GetFileName(target);
    }
}
