using System.Threading.Channels;
using NAudio.Wave;

namespace IrodoriReader;

public enum EngineState
{
    Idle,
    Speaking,
    Paused,
}

/// <summary>
/// 読み上げキュー管理。受信 → Irodori-TTS-Server 合成（SSEストリーム）→ PCM 変換 → WASAPI 再生。
/// ポーズ/再開/スキップ/停止に対応。スキップは「世代」を進めて進行中リクエストを中断する。
/// </summary>
public sealed class SpeechEngine : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Action<string> _log;
    private readonly IrodoriTtsClient _tts = new();

    /// <summary>CPU モードの worker バックエンド（irodori-cpu・JSONL プロトコル）。null = HTTP サーバー経路のみ。</summary>
    public IrodoriCpuWorker? CpuWorker { get; set; }
    private readonly Channel<TalkItem> _channel = Channel.CreateUnbounded<TalkItem>();
    private readonly CancellationTokenSource _workerCts = new();
    private readonly Task _workerTask;
    private readonly object _playLock = new();
    private readonly SemaphoreSlim _pauseGate = new(0);

    private WasapiOut? _out;
    private StreamingPcmProvider? _provider;
    private int _generation;
    private CancellationTokenSource? _requestCts;
    private volatile bool _paused;
    private readonly HashSet<string> WarnedVoiceCaptions = new();

    public event Action<EngineState>? StateChanged;
    /// <summary>1件処理完了時に呼ばれる（UI ログ用）。</summary>
    public event Action<TalkItem, int>? ItemFinished;

    /// <summary>
    /// 各項目の合成前に呼ばれる待機処理（TTSサーバーの起動/読み込み完了待ち）。
    /// null の場合は何もしない（外部サーバー運用）。
    /// </summary>
    public Func<CancellationToken, Task>? EnsureServerAsync { get; set; }

    public EngineState State { get; private set; } = EngineState.Idle;
    public int QueueCount => _channel.Reader.Count;
    public bool IsPaused => _paused;

    public SpeechEngine(AppSettings settings, Action<string> log)
    {
        _settings = settings;
        _log = log;
        _tts.SuppressSpeedParam = settings.StretchSpeedOnClient;
        _workerTask = Task.Run(() => WorkerLoopAsync(_workerCts.Token));
    }

    public void Enqueue(TalkItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Text)) return;
        // 発音辞書: 表記→読みを置換（最長一致・ASCII大小区別なし）。辞書ダイアログの変更は即時反映
        item.Text = PronunciationDictionary.Apply(item.Text, out _);
        _channel.Writer.TryWrite(item);
    }

    public void Pause()
    {
        if (_paused) return;
        _paused = true;
        lock (_playLock) { try { _out?.Pause(); } catch (Exception e) { _log($"ポーズ失敗: {e.Message}"); } }
        SetState(EngineState.Paused);
        _log("ポーズ");
    }

    public void Resume()
    {
        if (!_paused) return;
        _paused = false;
        lock (_playLock)
        {
            try
            {
                if (_out != null && _out.PlaybackState != NAudio.Wave.PlaybackState.Playing)
                    _out.Play();
            }
            catch (Exception e) { _log($"再開失敗: {e.Message}"); }
        }
        _pauseGate.Release();
        SetState(QueueCount > 0 || _requestCts != null ? EngineState.Speaking : EngineState.Idle);
        _log("再開");
    }

    /// <summary>現在の読み上げを中断し、次の件へ進む。</summary>
    public void Skip()
    {
        var gen = Interlocked.Increment(ref _generation);
        _provider?.DiscardOlderThan(gen);
        lock (_playLock)
        {
            try { _requestCts?.Cancel(); } catch { }
        }
        _log("スキップ");
    }

    /// <summary>キューと再生をすべて破棄して停止する。</summary>
    public void StopAll()
    {
        Interlocked.Increment(ref _generation);
        while (_channel.Reader.TryRead(out _)) { }
        _provider?.Stop();
        lock (_playLock)
        {
            try { _requestCts?.Cancel(); } catch { }
            try { _out?.Stop(); } catch { }
        }
        SetState(EngineState.Idle);
        _log("停止＋クリア");
    }

    private void SetState(EngineState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(ct))
            {
                try
                {
                    // ポーズ中はここで待機（再生中の音声は WasapiOut.Pause で止まる）
                    while (_paused && !ct.IsCancellationRequested)
                        await _pauseGate.WaitAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    EnsurePlayer();
                    var gen = Volatile.Read(ref _generation);

                    using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (_playLock) { _requestCts = itemCts; }

                    // CPUモード+workerバックエンド → irodori-cpu worker の起動/準備待ち、
                    // それ以外 → HTTPサーバーの起動/読み込み完了待ち（モード切替中はキュー保留）
                    var useWorker = _settings.UseCpuMode && _settings.CpuBackend == "worker" && CpuWorker != null;
                    if (useWorker)
                    {
                        try { await CpuWorker!.EnsureReadyAsync(itemCts.Token); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception e) { _log($"CPU worker 待機失敗: {e.Message}"); }
                    }
                    else if (EnsureServerAsync != null)
                    {
                        try { await EnsureServerAsync(itemCts.Token); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception e) { _log($"サーバー待機失敗: {e.Message}"); }
                    }

                    // 停止済みプロバイダの復帰
                    _provider!.ResumeAfterStop();
                    lock (_playLock)
                    {
                        try
                        {
                            if (_out != null && _out.PlaybackState != NAudio.Wave.PlaybackState.Playing)
                                _out.Play();
                        }
                        catch { }
                    }

                    SetState(EngineState.Speaking);
                    // 速度指定なし（-1/0）= 現在の既定値を適用（メイン画面スライダー／設定ダイアログの「デフォルト速度」）
                    if (item.Speed <= 0) item.Speed = Math.Clamp(_settings.DefaultSpeed, 50, 300);
                    var voice = item.DirectProfile ?? _settings.ResolveVoice(item.VoiceIndex);
                    // voice_captionはMeanFlow系（高速/CPUモード）では非蒸留 → 送らない。
                    // さらにRFモデルはサーバー側仕様で voice_caption×参照音声が排他（同時指定は400拒否）→
                    // 両方設定のプロファイルでは参照音声（サンプル音声）を優先し、captionを自動除外する
                    var meanFlow = _settings.UseFastMode || _settings.UseCpuMode;
                    var hasReference = !string.IsNullOrWhiteSpace(voice?.VoiceId)
                        && !voice.VoiceId.Equals("none", StringComparison.OrdinalIgnoreCase);
                    // worker+v5/PDD4 は voice_caption 対応（BuildRequest が voice=none 時に送信）→ 警告対象外。
                    // worker+MF は非対応 → 警告対象（HTTP 経路の meanFlow 除外と同じ扱い）
                    var allowVoiceCaption = (useWorker && IrodoriCpuWorker.ModelKind(_settings) != "mf")
                        || (!meanFlow && !hasReference);
                    if (!allowVoiceCaption && !string.IsNullOrWhiteSpace(voice?.VoiceCaption)
                        && WarnedVoiceCaptions.Add(voice!.Name))
                    {
                        var reason = meanFlow
                            ? "高速/CPUモード（MeanFlow）は voice caption 非対応"
                            : "参照音声（サンプル音声）と併用不可（参照音声を優先）";
                        _log($"注意: {reason}のため「{voice.Name}」の声説明を無視します（style caption と参照音声は使用可）。");
                    }
                    var volumeFactor = ResolveVolume(item) / 100.0;
                    var serverUrl = _settings.ResolveServerUrl();
                    // ステップ数: 高品質(RF)=QualityNumSteps、高速/CPU(MeanFlow)=FastNumSteps（0=モデル既定: RF40/MF4）
                    var stepsCfg = meanFlow ? _settings.FastNumSteps : _settings.QualityNumSteps;
                    item.NumSteps = stepsCfg > 0 ? Math.Min(stepsCfg, 200) : 0;
                    var started = DateTime.Now;
                    var chunks = 0;
                    var firstChunkMs = -1L;
                    var wavBuffer = _settings.SaveWavReads ? new List<byte>() : null;
                    // 速度: StretchSpeedOnClient（既定）= 合成は常に 1.0x で行い、アプリ側 WSOLA で
                    // ピッチ保持のまま時間伸縮する。モデルへ speed を送ると予測長÷speed を強制され、
                    // 参照音声が文中で発話終了/末尾無音になる切り詰めの実測がある（worker は検知しない）。
                    PcmWsolaStretcher? stretcher = null;
                    if (_settings.StretchSpeedOnClient && item.Speed > 0)
                    {
                        double sf = Math.Clamp(item.Speed / 100.0, 0.25, 4.0);
                        if (Math.Abs(sf - 1.0) > 0.005) stretcher = new PcmWsolaStretcher(sf);
                    }
                    // HTTP サーバー経路の speed 送信抑止も設定の現在値を毎回反映（ダイアログ変更を再起動なしで有効化）
                    _tts.SuppressSpeedParam = _settings.StretchSpeedOnClient;

                    // バックエンド選択: CPU+worker = irodori-cpu（WAVラップ済みチャンク）/ それ以外 = HTTPサーバー（SSE）
                    IAsyncEnumerable<byte[]> source = useWorker
                        ? CpuWorker!.StreamAsync(item, voice, itemCts.Token)
                        : _tts.StreamAsync(serverUrl, item, voice, allowVoiceCaption, itemCts.Token);
                    await foreach (var wav in source)
                    {
                        if (Volatile.Read(ref _generation) != gen) break; // スキップ済み
                        chunks++;
                        var pcm = WavToPcm16(wav, volumeFactor);
                        if (stretcher != null)
                        {
                            pcm = stretcher.Process(pcm);
                            if (pcm.Length == 0) continue; // ストレッチ入力がフレーム未満
                        }
                        wavBuffer?.AddRange(pcm);
                        if (firstChunkMs < 0) firstChunkMs = (long)(DateTime.Now - started).TotalMilliseconds;
                        _provider.Enqueue(gen, pcm);
                    }
                    // ストレッチ残余の確定（スキップ済みなら再生・保存とも打ち切りなので Flush しない）
                    if (stretcher != null && Volatile.Read(ref _generation) == gen)
                    {
                        var tail = stretcher.Flush();
                        if (tail.Length > 0)
                        {
                            wavBuffer?.AddRange(tail);
                            _provider.Enqueue(gen, tail);
                        }
                    }
                    // 再生の追いつきを待つ: クライアント（Speech Cast SP の棒読みちゃん声など）は
                    // 合成ではなく音声の聞こえ方に合わせて字幕を進めたいので、完了報告をここより後にする。
                    // スキップ／停止は itemCts で抜ける。
                    while (!_provider.WaitDrained(200))
                    {
                        if (itemCts.IsCancellationRequested) break;
                        if (Volatile.Read(ref _generation) != gen) break;
                    }
                    // WAV保存（設定 SaveWavReads・既定ON）: スキップでなくPCM蓄積ありなら wavフォルダへ書き出し
                    if (_settings.SaveWavReads && wavBuffer != null && wavBuffer.Count > 0
                        && Volatile.Read(ref _generation) == gen)
                    {
                        try { SaveWavFile(wavBuffer, item.Text); }
                        catch (Exception e) { _log($"WAV保存失敗: {e.Message}"); }
                    }
                    var lastSeed = useWorker ? CpuWorker!.LastSeed : _tts.LastSeed;
                    var seedInfo = lastSeed is long usedSeed ? $"、seed={usedSeed}" : "";
                    // steps 表示: worker = 実際に送信した値（v5=QualityNumSteps / PDD4=送信なし / MF=item 値）
                    var stepsShown = useWorker ? CpuWorker!.LastStepsSent : item.NumSteps;
                    var stepsInfo = stepsShown > 0 ? $"、steps={stepsShown}" : "";
                    var voiceInfo = voice is null ? "" : $"、声色「{voice.Name}」(id={voice.VoiceId})";
                    var stretchInfo = stretcher != null ? "(stretch)" : "";
                    _log($"読み上げ完了: {chunks} チャンク{voiceInfo}、初発話 {firstChunkMs} ms、speed={item.Speed / 100.0:F2}x{stretchInfo}{stepsInfo}{seedInfo}");
                    ItemFinished?.Invoke(item, chunks);
                }
                catch (OperationCanceledException) { /* skip/stop */ }
                catch (Exception e)
                {
                    _log($"読み上げエラー: {e}");
                }
                finally
                {
                    lock (_playLock)
                    {
                        if (_requestCts != null) { _requestCts.Dispose(); _requestCts = null; }
                    }
                    if (!ct.IsCancellationRequested)
                        SetState(_paused ? EngineState.Paused : (QueueCount > 0 ? EngineState.Speaking : EngineState.Idle));
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetState(EngineState.Idle);
        }
    }

    private void EnsurePlayer()
    {
        lock (_playLock)
        {
            if (_out != null) return;
            _provider = new StreamingPcmProvider();
            var wasapi = new WasapiOut(); // 既定デバイス / 共有モード / 200ms ラテンシ
            wasapi.Init(_provider);
            _out = wasapi;
            _log($"WASAPI 再生準備完了: {StreamingPcmProvider.TargetFormat.SampleRate}Hz/{StreamingPcmProvider.TargetFormat.BitsPerSample}bit/{StreamingPcmProvider.TargetFormat.Channels}ch");
        }
    }

    private int ResolveVolume(TalkItem item)
    {
        if (item.Volume >= 0) return Math.Clamp(item.Volume, 0, 100);
        return Math.Clamp(_settings.DefaultVolume, 0, 100);
    }

    /// <summary>蓄積PCM（48kHz/16bit/ステレオ）を exe隣の wav フォルダへWAV書き出し。ファイル名=時刻＋本文断片・衝突時連番。</summary>
    private void SaveWavFile(List<byte> pcm, string text)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "wav");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var snip = SanitizeWavName(text);
        var path = Path.Combine(dir, $"{stamp}_{snip}.wav");
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(dir, $"{stamp}_{snip}_{n}.wav");
        using (var w = new WaveFileWriter(path, StreamingPcmProvider.TargetFormat))
            w.Write(pcm.ToArray(), 0, pcm.Count);
        var secs = pcm.Count / (double)StreamingPcmProvider.TargetFormat.AverageBytesPerSecond;
        _log($"WAV保存: {Path.GetFileName(path)}（{secs:F1}秒）");
    }

    private static string SanitizeWavName(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(text.Where(c => Array.IndexOf(invalid, c) < 0).ToArray());
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        if (s.Length > 16) s = s[..16];
        return s.Length == 0 ? "audio" : s;
    }

    /// <summary>WAV バイト列を 48kHz/16bit/ステレオ PCM に変換し、音量を適用する。</summary>
    private static byte[] WavToPcm16(byte[] wav, double volumeFactor)
    {
        using var ms = new MemoryStream(wav);
        WaveFileReader? pcmReader = null;
        MediaFoundationReader? mfReader = null;
        MediaFoundationResampler? resampler = null;
        string? tmpFile = null;
        IWaveProvider source;
        try
        {
            try
            {
                pcmReader = new WaveFileReader(ms);
                source = pcmReader;
            }
            catch
            {
                // PCM 以外（float WAV 等）は MediaFoundation に逃がす
                tmpFile = Path.Combine(Path.GetTempPath(), $"irodori_{Guid.NewGuid():N}.wav");
                File.WriteAllBytes(tmpFile, wav);
                mfReader = new MediaFoundationReader(tmpFile);
                source = mfReader;
            }

            if (source.WaveFormat != StreamingPcmProvider.TargetFormat)
            {
                resampler = new MediaFoundationResampler(source, StreamingPcmProvider.TargetFormat);
                source = resampler;
            }

            using var outMs = new MemoryStream();
            var buffer = new byte[65536];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                outMs.Write(buffer, 0, read);

            var pcm = outMs.ToArray();
            if (Math.Abs(volumeFactor - 1.0) > 0.001)
                ScalePcm16(pcm, volumeFactor);
            return pcm;
        }
        finally
        {
            // 必ず「ラッパー → 元プロバイダ」の順で解放する
            resampler?.Dispose();
            pcmReader?.Dispose();
            mfReader?.Dispose();
            if (tmpFile != null)
            {
                try { File.Delete(tmpFile); } catch { }
            }
        }
    }

    private static void ScalePcm16(byte[] pcm, double factor)
    {
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            var scaled = (int)Math.Round(sample * factor);
            scaled = Math.Clamp(scaled, short.MinValue, short.MaxValue);
            pcm[i] = (byte)(scaled & 0xFF);
            pcm[i + 1] = (byte)((scaled >> 8) & 0xFF);
        }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _workerCts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
        // 重要: プロバイダを先にStop（EOF）してから WasapiOut を止める。
        // さもすると再生スレッドが provider.Read の Monitor.Wait にparkしたまま
        // WasapiOut.Stop() が永久ハングする（実測で再現・修正経路も検証済み）。
        _provider?.Stop();
        lock (_playLock)
        {
            // タイムアウト保険: 万一ハングしてもアプリ終了をブロックしない
            // （サーバーはプロセス終了時に Job Object が必ず回収する）
            try
            {
                var t = Task.Run(() =>
                {
                    try { _out?.Stop(); } catch { }
                    try { _out?.Dispose(); } catch { }
                });
                if (!t.Wait(TimeSpan.FromSeconds(5)))
                    AppLog.Write("WASAPI 終了がタイムアウトしました（続行します）");
            }
            catch { }
            _out = null;
        }
        _tts.Dispose();
        _workerCts.Dispose();
        _pauseGate.Dispose();
    }
}