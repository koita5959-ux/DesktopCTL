using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

namespace DesktopCTL;

/// <summary>
/// Windows の記録（イベントログ）の新しい分を、3秒ごとに自分の記録へ写す。利用者の権限の記録役（SystemLogRecorder）と、
/// 管理者の権限の記録役（AdminRecorder）が、読むものを分けて使う。
/// </summary>
internal sealed class EventLogCopier
{
    public delegate void Writer(string category, string message, bool warn = false, DateTime? at = null);

    private readonly (string Log, string Filter)[] _logs;
    private readonly string _cursorPath;
    private readonly Writer _write;
    private Dictionary<string, long> _cursors = new();
    private readonly Dictionary<string, int> _failedLogs = new();
    private readonly Dictionary<string, string> _accounts = new();

    /// <summary>1回写し終えるたびに行うこと。</summary>
    public Action? AfterRound { get; set; }
    /// <summary>写すものを選ぶ（なければ全部）。選ばなかったものも、読み終わったことにする。</summary>
    public Func<EventRecord, bool>? Accept { get; set; }
    /// <summary>写す前に古い分が消えていたら、想定と違うこととして書くか。間にほかの人が使っていれば、ふつうに起きる。</summary>
    public bool WarnGap { get; set; } = true;

    public EventLogCopier((string Log, string Filter)[] logs, string cursorPath, Writer write)
    {
        _logs = logs;
        _cursorPath = cursorPath;
        _write = write;
        LoadCursors();
    }

    private void Write(string category, string message, bool warn = false, DateTime? at = null) => _write(category, message, warn, at);

    private void Irregular(string category, string what, string expected, string actual, string handled) =>
        Write(category, ExecutionLogger.IrregularText(what, expected, actual, handled), warn: true);

    private static string OneLine(string text, int max) => SystemFacts.OneLine(text, max);

    public void Loop(WaitHandle stop)
    {
        do
        {
            foreach (var (log, filter) in _logs)
            {
                int failed = _failedLogs.GetValueOrDefault(log);
                if (failed >= 10) continue;
                try
                {
                    CopyEvents(log, filter);
                    _failedLogs.Remove(log);
                }
                catch (Exception ex)
                {
                    // 一時的な失敗かもしれないので、続けて10回失敗するまでは読みなおす。
                    _failedLogs[log] = failed + 1;
                    if (failed is 0 or 9)
                        Irregular("Windows", $"Windows の記録を読めなかった log={log}", "読める", ex.Message,
                            failed == 9 ? "10回続いたため、以後は読まない" : "次の回にまた読む");
                }
            }
            SaveCursors();
            AfterRound?.Invoke();
        } while (!stop.WaitOne(3000));
    }

    private void CopyEvents(string log, string filter)
    {
        long newest = EdgeRecordId(log, newest: true);
        if (!_cursors.TryGetValue(log, out long last))
        {
            // 新しい記録は、始めたときから。
            _cursors[log] = newest;
            return;
        }
        if (newest == last) return;
        if (newest < last)
        {
            Write("Windows", $"もとの記録が消されて、番号が最初に戻った log={log}", warn: true);
            last = 0;
        }
        else if (WarnGap && EdgeRecordId(log, newest: false) > last + 1)
        {
            Irregular("Windows", $"写す前に、もとの記録の古い分が消えていた log={log}", "すべて写せる", "一部が抜けた", "残っている分から写す");
        }

        string select = $"EventRecordID>{last}" + (filter.Length > 0 ? $" and ({filter})" : string.Empty);
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[{select}]]"));
        while (reader.ReadEvent() is { } record)
        {
            using (record)
            {
                if (record.RecordId is { } id && id > last)
                    last = id;
                if (Accept?.Invoke(record) != false)
                    WriteEvent(log, record);
                _cursors[log] = last;
            }
        }
        _cursors[log] = Math.Max(last, newest);
    }

    private static long EdgeRecordId(string log, bool newest)
    {
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName) { ReverseDirection = newest });
        using var record = reader.ReadEvent();
        return record?.RecordId ?? 0;
    }

    private void WriteEvent(string log, EventRecord record)
    {
        // 突き合わせのため、写した時刻ではなく、起きた時刻で書く。
        var at = record.TimeCreated ?? DateTime.Now;
        if (log.StartsWith("Microsoft-Windows-AppLocker/", StringComparison.Ordinal))
        {
            var data = XDocument.Parse(record.ToXml()).Descendants().ToLookup(e => e.Name.LocalName, e => e.Value);
            string? target = data["Package"].FirstOrDefault() ?? data["FullFilePath"].FirstOrDefault(s => s.Length > 0) ?? data["FilePath"].FirstOrDefault();
            bool stopped = record.Id is 8004 or 8007 or 8022 or 8025;
            // 記録だけのモードで、止まるはずだったもの（実際には動いている）。
            bool wouldStop = record.Id is 8003 or 8006 or 8021 or 8024;
            if (target != null)
            {
                // どの行で通したか・止めたか。許可と禁止を見直すときの元になる。
                string? rule = data["RuleName"].FirstOrDefault();
                Write("制限", $"{(stopped ? "止めた" : wouldStop ? "止まるはず（記録だけのモード）" : "通した")} {target} id={record.Id} " +
                              $"pid={data["TargetProcessId"].FirstOrDefault() ?? "-"} だれ={AccountOf(data["TargetUser"].FirstOrDefault())} " +
                              $"ルール={(string.IsNullOrWhiteSpace(rule) || rule == "-" ? "なし（どの許可にも当たらない）" : rule)}", stopped || wouldStop, at);
                return;
            }
        }
        string? text = null;
        try { text = record.FormatDescription(); }
        catch { }
        if (string.IsNullOrWhiteSpace(text))
            text = "値=[" + string.Join(", ", record.Properties.Select(p => p.Value?.ToString())) + "]";
        string name = log.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? log["Microsoft-Windows-".Length..] : $"{log}/{record.ProviderName}";
        Write("Windows", $"{name} id={record.Id} だれ={OwnerOf(record.UserId?.Value)} {OneLine(text, 500)}", record.Level is 1 or 2 or 3, at);
    }

    /// <summary>
    /// だれの分か。Windows 自身の名で残ったものは、サインインしている全員の記録に入るため、本人の出来事に見えないように「PC全体」と書く
    /// （2026-12-29利用者合意。消すと、原因を探す手がかりまで失うため、残して印を付ける）。
    /// </summary>
    private string OwnerOf(string? sid) =>
        sid != null && sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) ? AccountOf(sid) : "PC全体";

    /// <summary>識別子（SID）をアカウントの名前にする。分からなければ識別子のまま。</summary>
    private string AccountOf(string? sid)
    {
        if (string.IsNullOrEmpty(sid)) return "-";
        if (_accounts.TryGetValue(sid, out var known)) return known;
        string name = sid;
        try { name = Path.GetFileName(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value); }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException) { }
        return _accounts[sid] = name;
    }

    private void LoadCursors()
    {
        try
        {
            if (File.Exists(_cursorPath))
                _cursors = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(_cursorPath)) ?? new();
        }
        catch (Exception ex)
        {
            Write("Windows", $"前に読み終わった位置が分からないため、今から写す {ex.Message}", warn: true);
        }
    }

    private void SaveCursors()
    {
        try
        {
            string temp = _cursorPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_cursors));
            File.Move(temp, _cursorPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 3秒ごとに試すため、続いている間は1回だけ書く。
            if (!_cursorSaveFailed)
                Irregular("Windows", "どこまで写したかを保存できない", "保存できる", ex.Message, "次の回にまた試す（この間に記録役が止まると、写しが重なることがある）");
            _cursorSaveFailed = true;
            return;
        }
        if (_cursorSaveFailed)
            Write("Windows", "どこまで写したかを、また保存できた");
        _cursorSaveFailed = false;
    }

    private bool _cursorSaveFailed;
}
