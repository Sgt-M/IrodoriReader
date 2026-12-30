using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace IrodoriReader;

/// <summary>
/// Irodori-TTS-Server（OpenAI互換 /v1/audio/speech）のクライアント。
/// SSE チャンクストリーミング（stream_format:"sse"）で一文ごとに WAV を受け取る。
/// </summary>
public sealed class IrodoriTtsClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    private sealed record SseChunk(string AudioBase64, string Format, long? Seed);

    /// <summary>直近の合成で使用されたシード（SSE audio_chunk の seed）。再現用。</summary>
    public long? LastSeed { get; private set; }

    /// <summary>true = リクエストへ speed を送らない（アプリ側ストレッチで速度変更）。SpeechEngine が設定から設定する。</summary>
    public bool SuppressSpeedParam { get; set; }

    /// <summary>一括合成（全チャンク完成後に返す）。</summary>
    public async Task<byte[]> SynthesizeAsync(
        string serverUrl, TalkItem item, VoiceProfile? voice, bool allowVoiceCaption, CancellationToken ct)
    {
        var payload = BuildPayload(serverUrl, item, voice, allowVoiceCaption, stream: false, SuppressSpeedParam);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl.TrimEnd('/')}/v1/audio/speech");
        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>SSE ストリーミング合成。audio_chunk ごとに WAV バイト列を順に yield する。</summary>
    public async IAsyncEnumerable<byte[]> StreamAsync(
        string serverUrl, TalkItem item, VoiceProfile? voice, bool allowVoiceCaption,
        [EnumeratorCancellation] CancellationToken ct)
    {
        LastSeed = null;
        var payload = BuildPayload(serverUrl, item, voice, allowVoiceCaption, stream: true, SuppressSpeedParam);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl.TrimEnd('/')}/v1/audio/speech");
        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = resp.Content.ReadAsStream(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? eventType = null;
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            ct.ThrowIfCancellationRequested();
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventType = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var data = line["data:".Length..].Trim();
                if (string.IsNullOrEmpty(data)) continue;
                switch (eventType)
                {
                    case "audio_chunk":
                        var chunk = ParseChunk(data);
                        if (chunk != null)
                        {
                            // 使用されたシードを記録（再現用: 同じ seed なら同じ音）
                            if (chunk.Seed is long usedSeed && LastSeed == null) LastSeed = usedSeed;
                            if (chunk.Format.Equals("wav", StringComparison.OrdinalIgnoreCase))
                                yield return Convert.FromBase64String(chunk.AudioBase64);
                        }
                        break;
                    case "done":
                        yield break;
                    case "error":
                        throw new InvalidOperationException($"TTS サーバーエラー: {data}");
                }
            }
        }
    }

    private static SseChunk? ParseChunk(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var b64 = root.TryGetProperty("audio_base64", out var b) ? b.GetString() : null;
            var fmt = root.TryGetProperty("format", out var f) ? f.GetString() : "wav";
            long? seed = null;
            if (root.TryGetProperty("seed", out var s) && s.ValueKind == JsonValueKind.Number
                && s.TryGetInt64(out var sv))
                seed = sv;
            if (string.IsNullOrEmpty(b64)) return null;
            return new SseChunk(b64, fmt ?? "wav", seed);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, object?> BuildPayload(
        string serverUrl, TalkItem item, VoiceProfile? voice, bool allowVoiceCaption, bool stream, bool suppressSpeed)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = "irodori-tts",
            ["input"] = item.Text,
            ["response_format"] = "wav",
        };

        // 棒読みちゃん速度（50〜300、100=標準）→ Irodori speed（0.25〜4.0）
        // suppressSpeed（既定）= 送らない: 1.0x 合成 → アプリ側 WSOLA で伸縮（モデル側長さ強制の切り詰め回避）
        if (item.Speed > 0 && !suppressSpeed)
        {
            var speed = Math.Clamp(item.Speed / 100.0, 0.25, 4.0);
            payload["speed"] = Math.Round(speed, 3);
        }

        var voiceId = voice?.VoiceId;
        if (!string.IsNullOrWhiteSpace(voiceId) && !voiceId.Equals("none", StringComparison.OrdinalIgnoreCase))
            payload["voice"] = voiceId.Trim();
        else
            payload["voice"] = "none"; // 参照音声なし（Voice caption 声デザイン、または無制約）

        var irodori = new Dictionary<string, object?>();
        // MeanFlow（高速）モデルは voice caption で蒸留されていないため、
        // 高速モードでは voice_caption を一切送らない（参照音声または無条件で話者を決める）。
        // 高品質（RF）モードでは voice_caption 声デザイン / caption 制御クローンとして使う。
        if (allowVoiceCaption && !string.IsNullOrWhiteSpace(voice?.VoiceCaption))
            irodori["voice_caption"] = voice!.VoiceCaption.Trim();
        if (!string.IsNullOrWhiteSpace(voice?.StyleCaption))
            irodori["style_caption"] = voice!.StyleCaption.Trim();
        // 固定シード（null=ランダム）。同じテキスト+シードなら再現可能な音になる
        if (voice?.Seed is long seed && seed >= 0)
            irodori["seed"] = seed;
        // サンプリングステップ数（高品質モードRFのみ。0=送らない→サーバー既定(40)）
        if (item.NumSteps > 0)
            irodori["num_steps"] = item.NumSteps;
        if (irodori.Count > 0)
            payload["irodori"] = irodori;

        if (stream)
            payload["stream_format"] = "sse";

        return payload;
    }

    public void Dispose() => _http.Dispose();
}