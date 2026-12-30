using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace IrodoriReader;

/// <summary>
/// CPUモードのバックエンド: irodori-cpu worker プロセス統合（JSON Lines プロトコル・speech.cpp 互換・protocol 4）。
///
/// stdin  → {"type":"synthesize","id",...} リクエスト（UTF-8・フラットオプション: voice/seed/steps/speed/instructions/voice_caption）
/// stdout ← chunk 行（base64 PCM16 mono 48kHz・≤1秒/行）→ WAVラップ → yield
///          end 行（seed/samples）/ error / cancelled / fatal
/// スキップ/停止 = {"type":"cancel","id"} プロトコル（chunk 受信中の取消）→ cancelled でドレイン。
/// 参照音声プロファイルは `voice` サブコマンドで .voice.gguf 変換（キャッシュ）→ --add-voice 登録。
///   （voice ファイルは codec エンコーダが全モデル共通ためモデル横断で再利用可 — options.md）
///
/// モデル = 名前指定（irodori-cpu catalog・pinned revision）: irodori-tts-v5-mf / irodori-tts-v5 / irodori-tts-v5-pdd4。
///   キャッシュは SPEECH_MODEL_DIR（=%LOCALAPPDATA%\IrodoriReader\models）配下 <repo>--<folder>/<file-sha256>/<file>。
///   不在時は exe がシステム curl で自動DL（SHA-256検証・レジューム対応・進捗は stderr → logs/cpu-worker.log）。
/// 孤児プロセスは Job Object（KILL_ON_JOB_CLOSE・TtsServerManager と同方式）で防止。
///
/// モデル別リクエスト差（docs/options.md）:
///   - steps: PDD4/PDD2 は非受付（固定ステップ）→ 送らない。v5(RF)=QualityNumSteps、MF=item.NumSteps(FastNumSteps)
///   - voice_caption: v5(RF)/PDD のみ受付（voice=none 時）。MF は非対応 → 送らない
///   - instructions（StyleCaption）: 全モデル受付
///
/// 注意: irodori-cpu の serve モード（HTTP）は Windows で合成ディスパッチがハングするため不使用。worker（JSONL）のみ。
/// </summary>
public sealed class IrodoriCpuWorker : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private int _requestId;
    private long? _lastSeed;
    private int _lastStepsSent;
    private bool _ready;
    private string? _launchSignature;

    /// <summary>直近の合成で使用されたシード（end 行由来）。再現用。</summary>
    public long? LastSeed => _lastSeed;

    /// <summary>直近の合成リクエストで送信した steps 値（0 = 送信なし: PDD4 は固定ステップ/モデル既定値）。</summary>
    public int LastStepsSent => _lastStepsSent;

    public bool IsReady => _proc is { HasExited: false } && _ready;

    /// <summary>ステータスバー表示用の状態テキスト。</summary>
    public string StatusText
    {
        get
        {
            if (_proc == null) return "停止中";
            if (_proc.HasExited) return "終了済";
            return _ready ? "OK" : "読み込み中";
        }
    }

    // ── モデル catalog（irodori-cpu tools/models.cpp の pinned revision と一致） ──
    private sealed record CatalogEntry(string Name, string Repo, string Revision, string Sha256, string FileName, long Size)
    {
        /// <summary>キャッシュ階層のフォルダ名（repository の '/' を '--' 置換 — exe の path_of と一致）。</summary>
        public string RepoFolder => Repo.Replace("/", "--");
    }

    private static readonly CatalogEntry[] Catalog =
    {
        new("irodori-tts-v5-mf", "sakasegawa/Irodori-TTS-v5-Small-MF-GGUF", "6b7f6db8ff613a2c176af66abca74abef3164246",
            "4f490910588f6ca63165a397c822f7435d438830bbcbb68b36682c96b163d507",
            "Irodori-TTS-1.3B-MF-v5-Q8_0.gguf", 1647491296),
        new("irodori-tts-v5", "sakasegawa/Irodori-TTS-v5-Small-GGUF", "2ee8d8a2446038ea34ef09d55f5c0ad51251af33",
            "b7e32a22df96c0de6c720b8f1fefcb44e4f4f2660e8e55d1ca310e703ac6cda7",
            "Irodori-TTS-1.3B-v5-Q8_0.gguf", 1658369632),
        new("irodori-tts-v5-pdd4", "sakasegawa/Irodori-TTS-v5-Small-PDD-4step-GGUF", "555e378bc9b97d75ea17888bfc2c03dcd256d479",
            "33b87bec3b9bcc7d777b7ecdaebd2b987584883098e119949f9aaf40cb3ad25d",
            "Irodori-TTS-1.3B-PDD-4step-v5-Q8_0.gguf", 1759757216),
    };

    /// <summary>モデル種別（設定値を正規化）: "mf" / "v5" / "pdd4"</summary>
    public static string ModelKind(AppSettings settings)
    {
        var m = (settings.CpuWorkerModel ?? "").Trim().ToLowerInvariant();
        return m is "v5" or "pdd4" ? m : "mf";
    }

    private static CatalogEntry EntryFor(string kind) => Catalog.First(c =>
        c.Name == (kind == "mf" ? "irodori-tts-v5-mf" : kind == "v5" ? "irodori-tts-v5" : "irodori-tts-v5-pdd4"));

    /// <summary>モデルのキャッシュパス（SPEECH_MODEL_DIR 配下・exe の catalog 配置と一致させる）。</summary>
    private static string ResolveModelCachePath(CatalogEntry entry) =>
        Path.Combine(ModelsDir, entry.RepoFolder, entry.Sha256, entry.FileName);

    public static string ResolveExePath(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.CpuWorkerExePath)
            ? settings.CpuWorkerExePath.Trim()
            : Path.Combine(AppContext.BaseDirectory, "irodori-cpu", "irodori-cpu.exe");

    private static string ModelsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "IrodoriReader", "models");

    private static string VoicesGgufDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "IrodoriReader", "cpu-voices");

    // ── Job Object（KILL_ON_JOB_CLOSE）— TtsServerManager と同方式 ──
    private IntPtr _jobHandle;

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public IntPtr PerProcessUserTimeLimit;
        public IntPtr PerJobUserTimeLimit;
        public uint LimitFlags;
        public IntPtr MinimumWorkingSetSize;
        public IntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public IntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public IntPtr ProcessMemoryLimit;
        public IntPtr JobMemoryLimit;
        public IntPtr PeakProcessMemoryUsed;
        public IntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, int lpJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public IrodoriCpuWorker(AppSettings settings, Action<string> log)
    {
        _settings = settings;
        _log = log;
    }

    /// <summary>worker を起動して ready 行を待つ（冪等）。設定変化時は再起動する。</summary>
    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try { await EnsureCoreAsync(ct); }
        finally { _opLock.Release(); }
    }

    private async Task EnsureCoreAsync(CancellationToken ct)
    {
        var exe = ResolveExePath(_settings);
        if (!File.Exists(exe))
        {
            var msg = $"irodori-cpu.exe が見つかりません: {exe} — exe 隣の irodori-cpu\\ フォルダに配置（MinGW ランタイム DLL 含む）するか設定 CpuWorkerExePath で指定してください";
            _log(msg);
            throw new InvalidOperationException(msg);
        }

        var kind = ModelKind(_settings);
        var entry = EntryFor(kind);
        var modelName = entry.Name;
        var prec = _settings.CpuWorkerPrecision == "int8" ? "int8" : "f32";
        var threads = Math.Clamp(_settings.CpuWorkerThreads, 1, 64);

        // モデルをアプリ側でキャッシュ階層へ配置する（exe 自身の curl 自動取得は起動環境の PATH 依存で
        // 失敗するため先回りで配置。pull() はファイル存在で DL をスキップする。SHA-256+サイズはアプリ側で検証）
        if (!File.Exists(ResolveModelCachePath(entry)))
            await EnsureModelDownloadedAsync(entry, ct);

        var voiceArgs = await PrepareVoicesAsync(exe, modelName, ct);
        var signature = $"{exe}|{modelName}|{prec}|{threads}|{voiceArgs}";

        if (IsReady && _launchSignature == signature) return;
        if (_proc != null)
        {
            // ready かどうかに関わらず旧プロセスを停止してから新規動する。
            // （ドレイン失敗で _ready=false のままでも旧プロセスを生き残さない = 孤児防止）
            _log(IsReady
                ? "CPU worker の設定が変更されました — worker を再起動します..."
                : "CPU worker を再作成します（前プロセスが不健康）...");
            StopCoreSync();
        }

        _log($"CPU worker 起動中（irodori-cpu・{modelName}・{prec}・threads={threads}）...");
        var psi = new ProcessStartInfo(
            exe, $"worker {modelName} --precision {prec} --threads {threads}{voiceArgs}")
        {
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        // モデルキャッシュ先を apps 側で統一（Windows は HOME 未設定のため SPEECH_MODEL_DIR 必須）
        psi.EnvironmentVariables["SPEECH_MODEL_DIR"] = ModelsDir;
        var proc = new Process { StartInfo = psi };
        proc.Start();
        AssignToJob(proc);
        _proc = proc;
        _stdin = proc.StandardInput;
        _stdout = proc.StandardOutput;
        _ready = false;
        StartStderrPump(proc, modelName, prec, threads);

        // ready 行待ち（mmap ロードは通常 0.5〜3秒。初回 DL があるため 900秒上限）
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(TimeSpan.FromSeconds(900));
        while (true)
        {
            waitCts.Token.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                var msg = $"irodori-cpu worker が異常終了しました（コード {SafeExitCode(proc)}）— logs\\cpu-worker.log を確認してください";
                _log(msg);
                throw new InvalidOperationException(msg);
            }
            string? line;
            try { line = await _stdout.ReadLineAsync(waitCts.Token); }
            catch (OperationCanceledException)
            {
                StopCoreSync();
                throw;
            }
            if (line == null)
            {
                var msg = "irodori-cpu worker の stdout が閉じました（異常終了）— logs\\cpu-worker.log を確認してください";
                _log(msg);
                throw new InvalidOperationException(msg);
            }
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith('{')) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(trimmed); }
            catch { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "ready")
                {
                    _ready = true;
                    _launchSignature = signature;
                    var name = root.TryGetProperty("model", out var m) && m.TryGetProperty("name", out var n)
                        ? n.GetString() : "?";
                    _log($"CPU worker 準備完了（モデル {name}）");
                    return;
                }
                if (type == "fatal")
                {
                    _log($"irodori-cpu worker fatal: {CompactError(root)}");
                    throw new InvalidOperationException("irodori-cpu worker が致命エラー（fatal）— logs\\cpu-worker.log を確認してください");
                }
            }
        }
    }

    /// <summary>
    /// 合成をストリーミングする。chunk ごとに WAV（48kHz/16bit/モノ）バイト列を yield する
    /// （SpeechEngine の WAV チャンク契約に合わせ、PCM16 mono を 44 バイトヘッダでラップ）。
    /// スキップ/停止（ct取消）は cancel プロトコルを送って cancelled/end までドレインしてから中断する。
    /// </summary>
    public async IAsyncEnumerable<byte[]> StreamAsync(
        TalkItem item, VoiceProfile? voice, [EnumeratorCancellation] CancellationToken ct)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            if (!IsReady) await EnsureCoreAsync(ct);
            var id = (++_requestId).ToString();
            _lastSeed = null;
            await _stdin!.WriteLineAsync(JsonSerializer.Serialize(BuildRequest(id, item, voice)));

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_proc is null || _proc.HasExited)
                    throw new InvalidOperationException("irodori-cpu worker が終了しました（合成中の異常終了）");
                string? line;
                try { line = await _stdout!.ReadLineAsync(ct); }
                catch (OperationCanceledException)
                {
                    await CancelAndDrainAsync(id);
                    throw;
                }
                if (line == null)
                    throw new InvalidOperationException("irodori-cpu worker の stdout が閉じました（合成中の異常終了）");
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith('{')) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(trimmed); }
                catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    var rid = root.TryGetProperty("id", out var i) ? i.GetString() : null;
                    switch (type)
                    {
                        case "chunk" when rid == id:
                            if (root.TryGetProperty("pcm", out var p)
                                && p.GetString() is string b64 && b64.Length > 0)
                                yield return WrapWav(Convert.FromBase64String(b64));
                            break;
                        case "end" when rid == id:
                            if (root.TryGetProperty("seed", out var s) && s.TryGetInt64(out var sv)) _lastSeed = sv;
                            yield break;
                        case "error" when rid == id || rid == null:
                            throw new InvalidOperationException($"irodori-cpu 合成エラー: {CompactError(root)}");
                        case "cancelled" when rid == id:
                            yield break;
                        case "fatal":
                            throw new InvalidOperationException($"irodori-cpu worker fatal: {CompactError(root)}");
                    }
                    // 他 id の行（逐次処理のため本来来ない）は無視
                }
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    private Dictionary<string, object?> BuildRequest(string id, TalkItem item, VoiceProfile? voice)
    {
        var kind = ModelKind(_settings);
        var req = new Dictionary<string, object?>
        {
            ["type"] = "synthesize",
            ["id"] = id,
            ["text"] = item.Text,
        };
        var voiceId = voice?.VoiceId;
        var hasVoice = !string.IsNullOrWhiteSpace(voiceId)
                       && !voiceId.Equals("none", StringComparison.OrdinalIgnoreCase);
        req["voice"] = hasVoice ? voiceId!.Trim() : "none";
        if (voice?.Seed is long seed && seed >= 0) req["seed"] = seed;
        // steps: PDD4/PDD2 は非受付（固定ステップ）→ 送らない。v5(RF)=QualityNumSteps、MF=item.NumSteps（エンジンが FastNumSteps 設定）
        _lastStepsSent = 0;
        int steps = 0;
        if (kind == "v5" && _settings.QualityNumSteps > 0) steps = Math.Min(_settings.QualityNumSteps, 200);
        else if (kind == "mf" && item.NumSteps > 0) steps = Math.Min(item.NumSteps, 200);
        if (steps > 0) { req["steps"] = steps; _lastStepsSent = steps; }
        if (item.Speed > 0 && !_settings.StretchSpeedOnClient)
            req["speed"] = Math.Round(Math.Clamp(item.Speed / 100.0, 0.25, 4.0), 3);
        // StretchSpeedOnClient=true のとき speed は送らない（1.0x 合成 → アプリ側 WSOLA で伸縮）。
        // 送ると予測長÷speed を強制され、参照音声が文途中で終わった/末尾無音の実測あり。
        if (!string.IsNullOrWhiteSpace(voice?.StyleCaption)) req["instructions"] = voice!.StyleCaption.Trim();
        // voice_caption: v5(RF)/PDD のみ受付（voice=none 時）。MF は非対応 → 送らない
        if (kind != "mf" && !hasVoice && !string.IsNullOrWhiteSpace(voice?.VoiceCaption))
            req["voice_caption"] = voice!.VoiceCaption.Trim();
        return req;
    }

    /// <summary>参照音声プロファイルを .voice.gguf に変換（キャッシュ・源ファイルより古ければ再変換）し --add-voice 引数列を作る。
    /// voice ファイルは codec エンコーダがモデル共通のため、変換には現行モデル名を渡す（横断再利用可）。</summary>
    private async Task<string> PrepareVoicesAsync(string exe, string modelName, CancellationToken ct)
    {
        if (_settings.Voices.Count == 0) return "";
        if (!VoiceFileStore.TryGetVoicesDir(_settings, out var voicesDir, out _))
        {
            _log("声色変換: サーバー voices/ が見つかりません — 参照音声プロファイルは voice=none になります");
            return "";
        }
        Directory.CreateDirectory(VoicesGgufDir);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (var v in _settings.Voices)
        {
            var vid = v.VoiceId?.Trim();
            if (string.IsNullOrEmpty(vid) || vid.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(vid)) continue;
            var src = VoiceFileStore.FindRegisteredFile(voicesDir, vid);
            if (src == null)
            {
                _log($"声色「{v.Name}」({vid}): 登録音声が見つかりません — voice=none 中使用します");
                continue;
            }
            var gguf = Path.Combine(VoicesGgufDir, vid + ".voice.gguf");
            try
            {
                if (!File.Exists(gguf) || File.GetLastWriteTimeUtc(gguf) < File.GetLastWriteTimeUtc(src))
                {
                    _log($"声色「{v.Name}」({vid}) を .voice.gguf に変換中...");
                    var (code, output) = await RunToolAsync(exe, $"voice --model {modelName} \"{src}\" \"{gguf}\"", ct);
                    if (code != 0 || !File.Exists(gguf))
                    {
                        _log($"声色変換失敗 (exit {code}): {Truncate(output.Trim(), 300)}");
                        continue;
                    }
                    _log($"声色変換完了: {Path.GetFileName(gguf)}");
                }
                sb.Append($" --add-voice \"{vid}={gguf}\"");
            }
            catch (Exception e)
            {
                _log($"声色「{v.Name}」の変換に失敗: {e.Message}");
            }
        }
        return sb.ToString();
    }

    /// <summary>モデルをキャッシュ階層へダウンロードする（初回のみ・.part → SHA-256+サイズ検証 → リネーム）。
    /// exe 自身の curl 自動取得は起動環境の PATH 依存（MSYS 環境で失敗）するため、アプリ側で先回りに配置する。</summary>
    private async Task EnsureModelDownloadedAsync(CatalogEntry entry, CancellationToken ct)
    {
        var cachePath = ResolveModelCachePath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var url = $"https://huggingface.co/{entry.Repo}/resolve/{entry.Revision}/{entry.FileName}";
        _log($"モデル「{entry.Name}」をダウンロードしています（~{entry.Size / 1048576} MiB・初回のみ）...");
        var tmp = cachePath + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tmp);
            var buf = new byte[1 << 20];
            long total = 0;
            int lastDeca = -1, n;
            using var sha = System.Security.Cryptography.SHA256.Create();
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.TransformBlock(buf, 0, n, null, 0);
                total += n;
                var deca = (int)(total * 10 / entry.Size);
                if (deca != lastDeca)
                {
                    lastDeca = deca;
                    _log($"  モデル DL {Math.Min(deca * 10, 100)}%（{total / 1048576} / {entry.Size / 1048576} MiB）");
                }
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var hash = Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
            if (hash != entry.Sha256)
            {
                try { File.Delete(tmp); } catch { }
                throw new InvalidOperationException($"モデルの SHA-256 不一致: {hash} ≠ {entry.Sha256}");
            }
            if (new FileInfo(tmp).Length != entry.Size)
            {
                try { File.Delete(tmp); } catch { }
                throw new InvalidOperationException($"モデルサイズ不一致: {new FileInfo(tmp).Length} ≠ {entry.Size}");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            try { File.Delete(tmp); } catch { }
            throw new InvalidOperationException($"モデルのダウンロードに失敗: {e.Message}");
        }
        File.Move(tmp, cachePath, overwrite: true);
        _log($"モデルダウンロード完了（SHA-256 検証済）: {entry.Name}");
    }

    /// <summary>スキップ/停止: cancel を送って cancelled/end/error までドレインする（stdout 阻塞防止）。</summary>
    private async Task CancelAndDrainAsync(string id)
    {
        try
        {
            if (_stdin != null && _proc is { HasExited: false })
                await _stdin.WriteLineAsync(JsonSerializer.Serialize(new { type = "cancel", id }));
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!drainCts.IsCancellationRequested)
            {
                var line = await _stdout!.ReadLineAsync(drainCts.Token);
                if (line == null) break;
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith('{')) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(trimmed); }
                catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    var rid = root.TryGetProperty("id", out var i) ? i.GetString() : null;
                    if ((type == "cancelled" || type == "end" || type == "error") && (rid == id || rid == null))
                        break;
                }
            }
        }
        catch
        {
            // ドレイン失敗は伝播しない（取消例外が優先）。次回 Ensure で再起動させる
            _ready = false;
        }
    }

    private static async Task<(int code, string output)> RunToolAsync(string exe, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // モデルキャッシュ先を worker と統一（Windows は HOME 未設定のため SPEECH_MODEL_DIR 必須）
        psi.Environment["SPEECH_MODEL_DIR"] = ModelsDir;
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        await proc.WaitForExitAsync(ct);
        var output = await outTask + await errTask;
        return (proc.ExitCode, output);
    }

    private void StartStderrPump(Process proc, string modelName, string prec, int threads)
    {
        var logPath = Path.Combine(AppContext.BaseDirectory, "logs", "cpu-worker.log");
        try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); } catch { }
        _ = Task.Run(async () =>
        {
            try
            {
                await using var w = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
                await w.WriteLineAsync($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} 起動（model={modelName} precision={prec} threads={threads} pid={proc.Id}） ===");
                while (true)
                {
                    var l = await proc.StandardError.ReadLineAsync();
                    if (l == null) break;
                    await w.WriteLineAsync(l);
                }
            }
            catch { }
        });
    }

    /// <summary>PCM16 mono 48kHz を WAV（44 バイトヘッダ）でラップする。</summary>
    private static byte[] WrapWav(byte[] pcm)
    {
        var wav = new byte[44 + pcm.Length];
        WriteAscii(wav, 0, "RIFF");
        WriteU32(wav, 4, (uint)(36 + pcm.Length));
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        WriteU32(wav, 16, 16);
        WriteU16(wav, 20, 1);          // PCM
        WriteU16(wav, 22, 1);          // mono
        WriteU32(wav, 24, 48000);      // sample rate
        WriteU32(wav, 28, 48000 * 2);  // byte rate
        WriteU16(wav, 32, 2);          // block align
        WriteU16(wav, 34, 16);         // bits
        WriteAscii(wav, 36, "data");
        WriteU32(wav, 40, (uint)pcm.Length);
        Buffer.BlockCopy(pcm, 0, wav, 44, pcm.Length);
        return wav;
    }

    private static void WriteAscii(byte[] b, int o, string s)
    {
        for (var i = 0; i < 4; i++) b[o + i] = (byte)s[i];
    }

    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }

    private static void WriteU16(byte[] b, int o, ushort v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8);
    }

    private static string CompactError(JsonElement root)
    {
        if (root.TryGetProperty("error", out var er))
        {
            var msg = er.TryGetProperty("message", out var m) ? m.GetString() : er.ToString();
            var code = er.TryGetProperty("code", out var c) ? c.GetString() : null;
            var opt = er.TryGetProperty("option", out var o) ? o.GetString() : null;
            return $"{code}/{opt}: {msg}";
        }
        return root.ToString();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private static int SafeExitCode(Process proc)
    {
        try { return proc.ExitCode; } catch { return -1; }
    }

    private void AssignToJob(Process proc)
    {
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObject(IntPtr.Zero, null);
                if (_jobHandle != IntPtr.Zero)
                {
                    var li = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    li.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                    var p = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.StructureToPtr(li, p, false);
                        SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, p, size);
                    }
                    finally { Marshal.FreeHGlobal(p); }
                }
            }
            if (_jobHandle != IntPtr.Zero) AssignProcessToJobObject(_jobHandle, proc.Handle);
        }
        catch { /* ベストエフォート（Job 無くても Kill 経路は残る） */ }
    }

    /// <summary>アプリが起動した worker を停止する（モード離脱時・アプリ終了時）。</summary>
    public async Task StopAsync()
    {
        await _opLock.WaitAsync();
        try { StopCoreSync(); }
        finally { _opLock.Release(); }
    }

    private void StopCoreSync()
    {
        _ready = false;
        var proc = _proc;
        _proc = null; _stdin = null; _stdout = null;
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.StandardInput.Close(); } catch { } // stdin EOF → worker は終了する
                if (!proc.WaitForExit(3000)) proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) { _log($"irodori-cpu 停止エラー: {e.Message}"); }
        finally
        {
            try { proc.Dispose(); } catch { }
            _log("CPU worker を停止しました");
        }
    }

    public void Dispose()
    {
        StopCoreSync();
        if (_jobHandle != IntPtr.Zero)
        {
            try { CloseHandle(_jobHandle); } catch { }
            _jobHandle = IntPtr.Zero;
        }
        _opLock.Dispose();
    }
}