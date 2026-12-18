using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IrodoriReader;

/// <summary>
/// 棒読みちゃん Socket 連携（TCP 50001）互換の受付サーバー。
/// パケット書式（すべてリトルエンディアン）:
///   Int16 コマンド / Int16 速度 / Int16 音程 / Int16 音量 / Int16 声質 /
///   Byte 文字コード(0=UTF-8, 1=Unicode, 2=Shift-JIS) / Int32 バイト長 / バイト列
/// コマンド: 0x0001 読み上げ / 0x0010 ポーズ / 0x0020 再開 / 0x0030 スキップ
/// （拡張: 0x0000 停止＋クリア。不明なコマンドはログのみ）
/// </summary>
public sealed class BouyomiTcpServer : IDisposable
{
    public const short CmdTalk = 0x0001;
    public const short CmdPause = 0x0010;
    public const short CmdResume = 0x0020;
    public const short CmdSkip = 0x0030;
    public const short CmdStop = 0x0000; // 拡張

    private readonly AppSettings _settings;
    private readonly SpeechEngine _engine;
    private readonly Action<string> _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile bool _disposed;

    public int ActualPort { get; private set; }

    public BouyomiTcpServer(AppSettings settings, SpeechEngine engine, Action<string> log)
    {
        _settings = settings;
        _engine = engine;
        _log = log;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var addr = _settings.BindLoopbackOnly ? IPAddress.Loopback : IPAddress.Any;
        _listener = new TcpListener(addr, _settings.TcpPort);
        _listener.Start();
        ActualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_listener, _cts.Token);
        _log($"TCP 受付開始: {addr}:{ActualPort}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                _log($"TCP 受容エラー: {e.Message}");
                continue;
            }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var ip = client.Client.RemoteEndPoint?.ToString() ?? "?";
            try
            {
                using var stream = client.GetStream();
                client.NoDelay = true;
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    var header = new byte[15];
                    if (!await ReadExactAsync(stream, header, 15, ct)) break;
                    var command = BitConverter.ToInt16(header, 0);
                    var speed = BitConverter.ToInt16(header, 2);
                    var pitch = BitConverter.ToInt16(header, 4);
                    var volume = BitConverter.ToInt16(header, 6);
                    var voice = BitConverter.ToInt16(header, 8);
                    var encoding = header[10];
                    var length = BitConverter.ToInt32(header, 11);

                    if (length < 0 || length > 10 * 1024 * 1024)
                    {
                        _log($"TCP: 不正な長さ {length}（{ip}）");
                        break;
                    }
                    var payload = new byte[length];
                    if (length > 0 && !await ReadExactAsync(stream, payload, length, ct)) break;

                    var text = DecodeText(payload, encoding);
                    // オプション（既定ON）: クライアント声質を無視→メイン画面選択声色を使用
                    var effectiveVoice = _settings.IgnoreRemoteVoiceParam ? _settings.LastVoiceIndex : voice;
                    var voiceNote = _settings.IgnoreRemoteVoiceParam ? $"→{effectiveVoice}(メイン画面の声色)" : "";
                    // オプション（既定ON）: クライアント速度/音量を無視→メイン画面スライダー既定値
                    var effectiveSpeed = _settings.IgnoreRemoteSpeed ? -1 : speed;
                    var effectiveVolume = _settings.IgnoreRemoteVolume ? -1 : volume;
                    var speedNote = _settings.IgnoreRemoteSpeed ? $"→{_settings.DefaultSpeed}" : "";
                    var volNote = _settings.IgnoreRemoteVolume ? $"→{_settings.DefaultVolume}" : "";
                    _log($"TCP 受信 [{ip}] cmd=0x{command:X4} voice={voice}{voiceNote} speed={speed}{speedNote} vol={volume}{volNote} len={length} text={Truncate(text)}");

                    switch (command)
                    {
                        case CmdTalk:
                            _engine.Enqueue(new TalkItem
                            {
                                Text = text,
                                Speed = effectiveSpeed,
                                Pitch = pitch,
                                Volume = effectiveVolume,
                                VoiceIndex = effectiveVoice,
                                Source = "TCP",
                            });
                            break;
                        case CmdPause:
                            _engine.Pause();
                            break;
                        case CmdResume:
                            _engine.Resume();
                            break;
                        case CmdSkip:
                            _engine.Skip();
                            break;
                        case CmdStop:
                            _engine.StopAll();
                            break;
                        default:
                            _log($"TCP: 不明なコマンド 0x{command:X4}");
                            break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception e)
            {
                _log($"TCP 接続処理エラー [{ip}]: {e.Message}");
            }
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct);
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }

    private static string DecodeText(byte[] data, byte encoding)
    {
        try
        {
            return encoding switch
            {
                1 => Encoding.Unicode.GetString(data),          // UTF-16LE
                2 => Encoding.GetEncoding(932).GetString(data), // Shift-JIS
                _ => Encoding.UTF8.GetString(data),             // 0: UTF-8（その他もUTF-8扱い）
            };
        }
        catch
        {
            return Encoding.UTF8.GetString(data);
        }
    }

    private static string Truncate(string s, int max = 60)
    {
        var oneLine = s.Replace('\r', ' ').Replace('\n', ' ');
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    public void Dispose()
    {
        _disposed = true;
        _cts?.Cancel();
        _listener?.Stop();
        _cts?.Dispose();
    }
}