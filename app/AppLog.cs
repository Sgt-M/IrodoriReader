namespace IrodoriReader;

/// <summary>アプリ全体の簡易ログ（UI・コンソール・ファイルへ分散）。</summary>
public static class AppLog
{
    private static readonly object FileLock = new();
    private static readonly long MaxLogBytes = 5 * 1024 * 1024;

    public static event Action<string>? Message;

    public static string LogPath =>
        Path.Combine(AppContext.BaseDirectory, "logs", "app.log");

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        try { Console.Error.WriteLine(line); } catch { }
        WriteFile(line);
        Message?.Invoke(line);
    }

    public static void Info(string message) => Write(message);

    private static void WriteFile(string line)
    {
        try
        {
            lock (FileLock)
            {
                var dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                {
                    // 5MB超えたら .old に退避して作り直す
                    try { File.Move(LogPath, LogPath + ".old", true); } catch { }
                }
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
        }
        catch
        {
            // ログ失敗でアプリを落とさない
        }
    }
}