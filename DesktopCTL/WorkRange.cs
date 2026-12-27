using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopCTL;

/// <summary>「仕事の範囲」で人が決めたこと。記録から分かることは入れず、毎回計算しなおす（WorkRangePlan）。</summary>
internal sealed class WorkRange
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RangeBuilder.Strength Strength { get; set; }
    /// <summary>人が扱いを変えた場所と、足した場所（自動のものは入れない）。</summary>
    public List<RangePlace> Places { get; set; } = new();
    /// <summary>見てよいサイトのうち、人が足したもの（ホスト名。記録した画面のサイトは入れない）。</summary>
    public List<string> AddedSites { get; set; } = new();
    /// <summary>記録した画面にないサイトを見る。</summary>
    public bool CanSeeOtherSites { get; set; } = true;
    public bool CanDownload { get; set; } = true;
    public bool CanUseUsb { get; set; } = true;
    /// <summary>許可がなくても動く Windows の中のアプリのうち、使えなくするもの（AllowedApp.Key と同じ形）。</summary>
    public List<string> DeniedApps { get; set; } = new();
    /// <summary>入口だけ閉じるのをやめた、別の Windows のドライブ。</summary>
    public List<string> OpenWindowsDrives { get; set; } = new();
    /// <summary>保存したときにあった内蔵ドライブ。増えたら知らせる。</summary>
    public List<string> KnownDrives { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this);
    public WorkRange Copy() => JsonSerializer.Deserialize<WorkRange>(ToJson())!;
}

internal sealed class RangePlace
{
    public string Path { get; set; } = string.Empty;
    /// <summary>None＝使える、ReadOnly＝見るだけ、Forbid＝開けない。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ProhibitionJudge.Level Level { get; set; }
}
