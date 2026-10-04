using System.Text.Json;

namespace Resume;

/// <summary>
/// ReDesktopの記録（state.json＝PC終了・PC再起動の直前、snapshot.json＝定例状態）の読み書き。
/// 中身はStartFormのプロフィールと同じ形（Profile、camelCase）で保存し、
/// StartForm側でも同じ読み方で照合できるようにする。
/// 旧版はProfileEntryの配列（PascalCase）を直接保存していたため、読み込みでは
/// 配列も受け付ける（項目名は旧版と共通のものだけが読み込まれる）。
/// </summary>
internal static class RestoreStateStore
{
    // 記録の名前。復元時の進行記録・最終位置記録のファイル名にも使われる。
    internal const string ShutdownProfileName = "PC終了時の記録";
    internal const string SnapshotProfileName = "定例状態";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void Save(string path, Profile profile)
    {
        profile.UpdatedAt = DateTime.Now;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 書き込み途中で終了しても前回の記録を壊さないよう、一時ファイルへ書いてから置き換える。
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(profile, JsonOptions));
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>記録を読む。無い・読めない場合はnull（理由はログへ残す）。</summary>
    public static Profile? Load(string path, string profileName)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var json = File.ReadAllText(path).TrimStart('﻿', ' ', '\r', '\n', '\t');
            if (json.StartsWith('['))
            {
                var entries = JsonSerializer.Deserialize<List<ProfileEntry>>(json, LegacyJsonOptions)
                    ?? new List<ProfileEntry>();
                ExecutionLogger.Info($"RestoreStateStore: 旧形式の記録を読み込み path={path} entries={entries.Count}");
                return new Profile
                {
                    ProfileName = profileName,
                    CreatedAt = File.GetLastWriteTime(path),
                    UpdatedAt = File.GetLastWriteTime(path),
                    Entries = entries
                };
            }

            var profile = JsonSerializer.Deserialize<Profile>(json, JsonOptions);
            if (profile != null)
                profile.ProfileName = profileName;
            return profile;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"RestoreStateStore: 記録の読み込みに失敗 path={path}", ex);
            return null;
        }
    }
}
