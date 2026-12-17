using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IrodoriReader;

/// <summary>発音辞書の1エントリ（表記 → 読み）。合成前にテキストへ置換される。</summary>
public class DictionaryEntry
{
    /// <summary>表記（テキスト内に現れる語句）。マッチングはASCII大小区別なし。</summary>
    public string Surface { get; set; } = "";

    /// <summary>読み（置換後のテキスト。通常はかな）。例: "ASCII" → "アスキー"</summary>
    public string Yomi { get; set; } = "";
}

/// <summary>
/// 発音辞書（表記→読み）。読み上げ合成の前にテキストを置換し、TTSが指定読みで読むようにする。
/// exeと同じフォルダの dictionary.json に保存。追加・変更・削除は即時、後続の読み上げに反映される。
/// マッチング: 部分一致（部分文字列）置換、長いエントリ優先、ASCIIは大小区別なし。
/// </summary>
public static class PronunciationDictionary
{
    private static readonly object Lock = new();
    private static List<DictionaryEntry> _entries = new();
    private static List<DictionaryEntry> _sorted = new(); // 長さ順（長い順・安定ソート）

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DictionaryPath =>
        Path.Combine(AppContext.BaseDirectory, "dictionary.json");

    /// <summary>全エントリ数。</summary>
    public static int Count
    {
        get { lock (Lock) return _entries.Count; }
    }

    /// <summary>全エントリ一覧（UI表示用。表記の順序で整列）。</summary>
    public static List<DictionaryEntry> Entries
    {
        get
        {
            lock (Lock)
                return _entries.OrderBy(e => e.Surface, StringComparer.CurrentCulture).ToList();
        }
    }

    /// <summary>起動時に読み込む。壊れたファイルは空として扱う。</summary>
    public static void Load()
    {
        lock (Lock)
        {
            try
            {
                if (File.Exists(DictionaryPath))
                {
                    var json = File.ReadAllText(DictionaryPath);
                    _entries = JsonSerializer.Deserialize<List<DictionaryEntry>>(json) ?? new();
                    _entries = _entries
                        .Where(e => !string.IsNullOrWhiteSpace(e.Surface) && !string.IsNullOrWhiteSpace(e.Yomi))
                        .ToList();
                }
                else
                {
                    _entries = new();
                }
            }
            catch
            {
                _entries = new(); // 壊れた辞書は空として続行
            }
            RebuildSorted();
        }
    }

    public static void Save()
    {
        List<DictionaryEntry> snapshot;
        lock (Lock) snapshot = _entries.ToList();
        try
        {
            File.WriteAllText(DictionaryPath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch (Exception e)
        {
            AppLog.Write($"辞書の保存に失敗しました: {e.Message}");
        }
    }

    /// <summary>新規登録。同じ表記（大小区別なし）が既にある場合は false。</summary>
    public static bool Add(string surface, string yomi)
    {
        var s = surface.Trim();
        var y = yomi.Trim();
        if (s.Length == 0 || y.Length == 0) return false;
        lock (Lock)
        {
            if (_entries.Any(e => e.Surface.Equals(s, StringComparison.OrdinalIgnoreCase)))
                return false;
            _entries.Add(new DictionaryEntry { Surface = s, Yomi = y });
            RebuildSorted();
        }
        Save();
        return true;
    }

    /// <summary>既存エントリを更新（旧表記で特定）。新しい表記が他と重複する場合は false。</summary>
    public static bool Update(string oldSurface, string newSurface, string yomi)
    {
        var s = newSurface.Trim();
        var y = yomi.Trim();
        if (s.Length == 0 || y.Length == 0) return false;
        lock (Lock)
        {
            var idx = _entries.FindIndex(e => e.Surface.Equals(oldSurface.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            // 新しい表記が「更新対象自身以外」と重複するか
            var dup = _entries.FindIndex(e => e.Surface.Equals(s, StringComparison.OrdinalIgnoreCase));
            if (dup >= 0 && dup != idx) return false;
            _entries[idx] = new DictionaryEntry { Surface = s, Yomi = y };
            RebuildSorted();
        }
        Save();
        return true;
    }

    /// <summary>削除（表記で特定）。見つからなければ false。</summary>
    public static bool Remove(string surface)
    {
        lock (Lock)
        {
            var idx = _entries.FindIndex(e => e.Surface.Equals(surface.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            _entries.RemoveAt(idx);
            RebuildSorted();
        }
        Save();
        return true;
    }

    /// <summary>
    /// テキストに辞書を適用する（部分文字列を読みへ置換）。
    /// 長いエントリを優先（「東京」と「東京都」なら「東京都」にマッチ）、ASCIIは大小区別なし。
    /// replacements は置換回数。
    /// </summary>
    public static string Apply(string text, out int replacements)
    {
        replacements = 0;
        if (string.IsNullOrEmpty(text)) return text;
        lock (Lock)
        {
            if (_sorted.Count == 0) return text;
            var sb = new StringBuilder(text.Length + 16);
            var i = 0;
            while (i < text.Length)
            {
                var matched = false;
                foreach (var e in _sorted)
                {
                    var len = e.Surface.Length;
                    if (len == 0 || i + len > text.Length) continue;
                    if (string.Compare(text, i, e.Surface, 0, len, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        sb.Append(e.Yomi);
                        i += len;
                        replacements++;
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    sb.Append(text[i]);
                    i++;
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// CSVインポート（1行目 = 表記,読み — 最初のカンマで分割。読み内にカンマ可）。
    /// 空行・#コメント・重複表記・不正行はスキップ。追加数を返す。UTF-8推奨。
    /// </summary>
    public static int ImportCsv(string path)
    {
        var added = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var comma = line.IndexOf(',');
            if (comma <= 0) continue;
            var surface = line[..comma].Trim();
            var yomi = line[(comma + 1)..].Trim();
            if (surface.Length == 0 || yomi.Length == 0) continue;
            if (Add(surface, yomi)) added++;
        }
        return added;
    }

    /// <summary>CSVエクスポート（UTF-8 BOM付き）。書き出した数を返す。</summary>
    public static int ExportCsv(string path)
    {
        string[] lines;
        lock (Lock) lines = _entries.Select(e => $"{e.Surface},{e.Yomi}").ToArray();
        File.WriteAllLines(path, lines, new UTF8Encoding(true));
        return lines.Length;
    }

    private static void RebuildSorted()
        // 長さの降順・安定ソート（同じ長さは挿入順を維持）
        => _sorted = _entries.OrderByDescending(e => e.Surface.Length).ToList();
}