using System.Net;
using System.Text;
using System.Text.Json;

namespace IrodoriReader;

/// <summary>
/// 棒読みちゃん HTTP 連携（既定ポート 50080）互換の受付サーバー。
///   GET /talk?text=...[&amp;voice=1&amp;speed=100&amp;pitch=100&amp;volume=100]  読み上げ
/// 拡張コマンド（棒読みちゃん本体には無いが利便のため追加）:
///   GET /pause  /resume  /skip  /stop  /clear  /status
/// </summary>
public sealed class BouyomiHttpServer : IDisposable
{
    private readonly AppSettings _settings;
    private readonly SpeechEngine _engine;
    private readonly Action<string> _log;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile bool _disposed;

    /// <summary>/exit 受信時に呼ばれる（UIスレッドへmarshallingは呼び出し側で）。</summary>
    public Action? ExitRequested { get; set; }

    public int ActualPort { get; private set; }

    public BouyomiHttpServer(AppSettings settings, SpeechEngine engine, Action<string> log)
    {
        _settings = settings;
        _engine = engine;
        _log = log;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        var host = _settings.BindLoopbackOnly ? "127.0.0.1" : "+";
        _listener.Prefixes.Add($"http://{host}:{_settings.HttpPort}/");
        try
        {
            if (_settings.BindLoopbackOnly)
                _listener.Prefixes.Add($"http://localhost:{_settings.HttpPort}/");
            _listener.Start();
        }
        catch (HttpListenerException e)
        {
            _listener.Close();
            throw new InvalidOperationException(
                $"HTTP 受付を開始できません（ポート {_settings.HttpPort}）: {e.Message}");
        }
        ActualPort = _settings.HttpPort;
        _ = ListenLoopAsync(_cts.Token);
        _log($"HTTP 受付開始: http://127.0.0.1:{ActualPort}/talk?text=...");
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed && _listener != null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (Exception) { break; }
            _ = HandleAsync(ctx, ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var req = ctx.Request;
            var path = req.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? "/";
            var query = req.Url?.Query ?? "";

            switch (path)
            {
                case "/talk":
                {
                    var text = GetParam(query, "text");
                    if (string.IsNullOrEmpty(text))
                    {
                        await RespondAsync(ctx, 400, "text parameter required");
                        break;
                    }
                    var reqVoice = IntParam(query, "voice", 0);
                    var reqSpeed = IntParam(query, "speed", -1);
                    var reqVolume = IntParam(query, "volume", -1);
                    var effectiveVoice = _settings.IgnoreRemoteVoiceParam ? _settings.LastVoiceIndex : reqVoice;
                    var effectiveSpeed = _settings.IgnoreRemoteSpeed ? -1 : reqSpeed;
                    var effectiveVolume = _settings.IgnoreRemoteVolume ? -1 : reqVolume;
                    var item = new TalkItem
                    {
                        Text = text,
                        Speed = effectiveSpeed,
                        Pitch = IntParam(query, "pitch", -1),
                        Volume = effectiveVolume,
                        VoiceIndex = effectiveVoice,
                        Source = "HTTP",
                    };
                    var voiceNote = _settings.IgnoreRemoteVoiceParam ? $"→{effectiveVoice}(メイン画面の声色)" : "";
                    var speedNote = _settings.IgnoreRemoteSpeed ? $"→{_settings.DefaultSpeed}" : "";
                    var volNote = _settings.IgnoreRemoteVolume ? $"→{_settings.DefaultVolume}" : "";
                    _log($"HTTP 受信 voice={reqVoice}{voiceNote} speed={reqSpeed}{speedNote} vol={reqVolume}{volNote} text={Truncate(text)}");
                    _engine.Enqueue(item);
                    await RespondAsync(ctx, 200, "ok");
                    break;
                }
                case "/pause":
                    _log($"HTTP /pause ← {DescribeClient(ctx)}");
                    _engine.Pause();
                    await RespondAsync(ctx, 200, "ok");
                    break;
                case "/resume":
                    _log($"HTTP /resume ← {DescribeClient(ctx)}");
                    _engine.Resume();
                    await RespondAsync(ctx, 200, "ok");
                    break;
                case "/skip":
                    _log($"HTTP /skip ← {DescribeClient(ctx)}");
                    _engine.Skip();
                    await RespondAsync(ctx, 200, "ok");
                    break;
                case "/stop":
                case "/clear":
                    _log($"HTTP {ctx.Request.Url?.AbsolutePath ?? "?"} ← {DescribeClient(ctx)}");
                    _engine.StopAll();
                    await RespondAsync(ctx, 200, "ok");
                    break;
                case "/exit":
                    // 拡張: アプリの完全終了（graceful）。StopServerOnExit 設定に従いサーバーも停止
                    _log("/exit 受信: アプリ終了を要求されました");
                    ExitRequested?.Invoke();
                    await RespondAsync(ctx, 200, "ok");
                    break;
                case "/status":
                {
                    var json = JsonSerializer.Serialize(new
                    {
                        state = _engine.State.ToString(),
                        queue_count = _engine.QueueCount,
                        mode = _settings.UseCpuMode ? "cpu" : _settings.UseFastMode ? "fast" : "quality",
                        server = _settings.ResolveServerUrl(),
                    });
                    await RespondAsync(ctx, 200, json, "application/json");
                    break;
                }
                default:
                    await RespondAsync(ctx, 404, "not found");
                    break;
            }
        }
        catch (Exception e)
        {
            _log($"HTTP 処理エラー: {e.Message}");
            try { await RespondAsync(ctx, 500, "error"); } catch { }
        }
    }

    private static async Task RespondAsync(HttpListenerContext ctx, int status, string body, string contentType = "text/plain; charset=utf-8")
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static string? GetParam(string query, string name)
    {
        // HttpListener はクエリをデコード済み
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            var key = part[..idx];
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(idx + 1)..].Replace('+', ' '));
        }
        return null;
    }

    private static int IntParam(string query, string name, int fallback)
    {
        var v = GetParam(query, name);
        return int.TryParse(v, out var n) ? n : fallback;
    }

    private static string Truncate(string s, int max = 60)
    {
        var oneLine = s.Replace('\r', ' ').Replace('\n', ' ');
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    /// <summary>制御系エンドポイント（/stop /clear /skip /pause /resume）の発生源。
    /// 「停止＋クリア」が誰から来たか（リーダの再接続/破棄ロジック等）を切り分けるため。</summary>
    private static string DescribeClient(HttpListenerContext ctx)
    {
        var ua = ctx.Request.Headers["User-Agent"];
        if (string.IsNullOrWhiteSpace(ua)) ua = "(UAなし)";
        return $"{ctx.Request.RemoteEndPoint}｜{ua}";
    }

    public void Dispose()
    {
        _disposed = true;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _cts?.Dispose();
    }
}