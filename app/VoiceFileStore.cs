namespace IrodoriReader;

/// <summary>
/// サーバーの voices/ フォルダでの参照音声ファイル管理。
/// Irodori-TTS-Server は合成リクエストごとに voices/ をスキャンするため、
/// ファイルを置くだけで（サーバーの再起動なしに）参照音声として利用できるようになる。
/// </summary>
public static class VoiceFileStore
{
    /// <summary>サーバーが受け付ける参照音声の拡張子（サーバー側 voices.py の VOICE_EXTENSIONS と同じ）。</summary>
    public static readonly string[] AllowedExtensions =
        { ".wav", ".flac", ".mp3", ".m4a", ".ogg", ".opus", ".aac", ".webm" };

    /// <summary>voice ID に使える文字（サーバー API の VOICE_ID_PATTERN と同じ: 英数字と _ -）。</summary>
    public static bool IsValidVoiceId(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-');

    /// <summary>入力（ファイル名やID）から拡張子を取り除き、使える文字だけを残す。</summary>
    public static string SanitizeVoiceId(string raw)
    {
        var stem = Path.GetFileNameWithoutExtension(raw.Trim());
        var chars = stem.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray();
        return new string(chars);
    }

    /// <summary>voices/ フォルダのパスを解決する（存在しなければ作成）。</summary>
    public static bool TryGetVoicesDir(AppSettings settings, out string dir, out string error)
    {
        if (!TtsServerManager.TryResolveServerDir(settings, out var serverDir, out error))
        {
            dir = "";
            return false;
        }
        dir = Path.Combine(serverDir, "voices");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception e)
        {
            error = $"voices フォルダを作成できません: {e.Message}";
            dir = "";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>指定 voice ID の登録済みファイルを探す（拡張子は任意）。無ければ null。</summary>
    public static string? FindRegisteredFile(string voicesDir, string voiceId)
    {
        foreach (var ext in AllowedExtensions)
        {
            var p = Path.Combine(voicesDir, voiceId + ext);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>指定 voice ID の登録ファイルを削除する（拡張子の違う旧ファイルも除去）。</summary>
    public static void DeleteRegisteredFiles(string voicesDir, string voiceId)
    {
        foreach (var ext in AllowedExtensions)
        {
            try { File.Delete(Path.Combine(voicesDir, voiceId + ext)); }
            catch { /* 無ければ無視 */ }
        }
    }

    /// <summary>
    /// サンプル音声をサーバーの voices/ に登録する。
    /// 同一 voice ID の旧ファイル（拡張子が違うもの含む）は削除して置き換える。
    /// 戻り値は登録先のフルパス。失敗時は例外。
    /// </summary>
    public static string RegisterFile(AppSettings settings, string sourceFile, string voiceId)
    {
        if (!TryGetVoicesDir(settings, out var voicesDir, out var error))
            throw new InvalidOperationException(error);
        var ext = Path.GetExtension(sourceFile).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
            throw new InvalidOperationException(
                $"未対応の拡張子です: {ext}（対応: {string.Join(", ", AllowedExtensions)}）");
        if (!File.Exists(sourceFile))
            throw new InvalidOperationException($"ファイルが見つかりません: {sourceFile}");
        DeleteRegisteredFiles(voicesDir, voiceId);
        var dest = Path.Combine(voicesDir, voiceId + ext);
        File.Copy(sourceFile, dest, overwrite: true);
        return dest;
    }
}