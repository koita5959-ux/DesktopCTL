using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesktopCTL;

/// <summary>
/// 流れの記録の1行（2026-12-30利用者合意）。止まったもの1つにつき1行で、何を開いたか・何がそれを呼んだかを一緒に残す。止まらなかったものは残さない。
/// 指示の全文は残さない（パスワードが入ることがあるため）。
/// </summary>
internal sealed class FlowLine
{
    public DateTime At { get; set; }
    public int Pid { get; set; }
    /// <summary>そのもの → 呼び出し元 → … の順。エクスプローラーから開かれたものなら、最後がその開かれたプログラム。</summary>
    public List<string> Chain { get; set; } = new();
    /// <summary>エクスプローラーから開かれたものまで、たどれたか。</summary>
    public bool Rooted { get; set; }
    public int RootPid { get; set; }
    public DateTime RootAt { get; set; }
    /// <summary>開かれたファイル（なければ空）。</summary>
    public string Opened { get; set; } = string.Empty;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static FlowLine? FromJson(string line)
    {
        try { return JsonSerializer.Deserialize<FlowLine>(line, JsonOptions); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// プログラムの始まりと終わりの知らせから、だれがだれを呼んだかをたどる。時刻の近さではなく番号でつなぐため、
/// 同じころに裏で動いていたものが混ざらない。番号は使い回されるので、呼んだ側は、始まったときに生きていたものから決める。
/// </summary>
internal sealed class FlowTree
{
    /// <summary>Windows が「決まりで止めた」ときの終わり方。</summary>
    private const uint StoppedByPolicy = 0xC0000364;
    private const int MaxChain = 12;

    private sealed record Node(int Pid, string Path, DateTime At, bool AlreadyRunning, int ParentPid, string? Sid, string Opened)
    {
        public Node? Parent;
        public bool IsExplorer => System.IO.Path.GetFileName(Path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    private readonly string _sid;
    private readonly Dictionary<int, Node> _alive = new();

    /// <param name="sid">見る相手のアカウント。ほかの人の分は、呼び出し元をたどるためだけに持ち、記録しない。</param>
    public FlowTree(string sid) => _sid = sid;

    public void Started(DateTime at, int pid, int parentPid, string? sid, string path, string commandLine, bool alreadyRunning)
    {
        var parent = ParentOf(parentPid, alreadyRunning);
        var node = new Node(pid, path, at, alreadyRunning, parentPid, sid, parent?.IsExplorer == true ? OpenedFile(commandLine) : string.Empty) { Parent = parent };
        _alive[pid] = node;
    }

    public FlowLine? Ended(int pid, uint code) =>
        _alive.Remove(pid, out var node) && code == StoppedByPolicy && IsTarget(node) ? Line(node) : null;

    private bool IsTarget(Node node) => string.Equals(node.Sid, _sid, StringComparison.OrdinalIgnoreCase);

    private Node? ParentOf(int pid, bool childWasRunning) =>
        _alive.TryGetValue(pid, out var p) && (!childWasRunning || p.AlreadyRunning) ? p : null;

    private FlowLine Line(Node node)
    {
        var line = new FlowLine { At = node.At, Pid = node.Pid };
        for (var n = node; n != null && !n.IsExplorer && line.Chain.Count < MaxChain; n = n.Parent)
        {
            line.Chain.Add(n.Path);
            // 記録役より先に動いていたものは、知らせの順によって、まだつながっていないことがある。
            n.Parent ??= n.AlreadyRunning ? ParentOf(n.ParentPid, true) : null;
            if (n.Parent is not { IsExplorer: true }) continue;
            (line.Rooted, line.RootPid, line.RootAt, line.Opened) = (true, n.Pid, n.At, n.Opened);
        }
        return line;
    }

    private static readonly Regex Quoted = new("\"((?:[A-Za-z]:\\\\|\\\\\\\\)[^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex Plain = new(@"(?<=\s)((?:[A-Za-z]:\\|\\\\)[^\s""]+)", RegexOptions.Compiled);

    /// <summary>指示の中から、開かれたファイルの場所だけを取り出す。先頭はプログラム自身なので除く。</summary>
    internal static string OpenedFile(string commandLine)
    {
        string text = commandLine.Trim();
        int end = text.StartsWith('"') ? text.IndexOf('"', 1) + 1 : text.IndexOf(' ');
        if (end <= 0 || end >= text.Length) return string.Empty;
        string rest = text[end..];
        return (Quoted.Match(rest) is { Success: true } q ? q : Plain.Match(rest)) is { Success: true } m && Path.GetExtension(m.Groups[1].Value).Length is > 1 and <= 12
            ? m.Groups[1].Value.Trim() : string.Empty;
    }
}
