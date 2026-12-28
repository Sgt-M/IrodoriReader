using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IrodoriReader;

/// <summary>
/// TTSサーバーのライフサイクル管理。VRAM節約のため高品質/高速の2インスタンスは
/// 常駐させず、現在のモードのサーバーのみを起動して維持する。
///
/// 動作:
/// - 対象モードのサーバーが起動中 → そのまま使用（外部起動なら止めない）
/// - 他モードのサーバーが起動中 → 停止してVRAMを解放
///   （自前起動分はプロセスツリーKill、外部起動分は netstat→taskkill）
/// - 対象が未起動 → server\.venv の python（無ければ uv）を環境変数Overrideで起動し、
///   /health の runtime.loaded になるまで待機（preload有効・模型ロードは約1分）
/// </summary>
public sealed class TtsServerManager
{
    private readonly AppSettings _settings;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _pumpLock = new();
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    private Process? _managed;      // アプリが起動したサーバープロセス
    private StreamWriter? _logWriter;
    private int _managedPort;
    private string? _managedCkpt;   // 自前管理サーバーのチェックポイント（INT8 切替時の再起動判定用）

    /// <summary>高品質モード用の公式 INT8 量子化チェックポイント（Aratako 公開・int8-weight-only・W8A16）。</summary>
    private const string Int8QualityCheckpoint = "Aratako/Irodori-TTS-v5-Small-Quantized/int8-weight-only";

    /// <summary>高品質モードのチェックポイント/計算精度を解決する。INT8 切替時は公式量子化版+bf16計算
    /// （int8-weight-only は bf16 計算を想定した公式の使い方に従う）。</summary>
    private (string Ckpt, string Prec) ResolveQuality() =>
        _settings.UseInt8Quality ? (Int8QualityCheckpoint, "bf16") : (_settings.QualityCheckpoint, _settings.QualityPrecision);

    // ── Job Object（KILL_ON_JOB_CLOSE）──
    // .venv の python.exe はラッパーで、実体は子プロセス（実演: 5MB shim → 6GB python）。
    // アプリが強制終了/クラッシュしても OS がジョブ内プロセス（shim＋実体＋孫）を
    // 必ず終了させるため、孤児 python プロセスの残存を構造的に防ぐ。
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

    /// <summary>状態メッセージ（UIのステータス表示用）。</summary>
    public event Action<string>? StatusChanged;

    public bool IsManagedRunning => _managed != null && !_managed.HasExited;

    public TtsServerManager(AppSettings settings, Action<string> log)
    {
        _settings = settings;
        _log = log;
    }

    /// <summary>指定モードのサーバーが起動済みで読み込み完了するまで待つ（冪等）。</summary>
    public async Task EnsureRunningAsync(bool fast, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            await EnsureCoreAsync(fast, ct);
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>アプリが起動したサーバーを停止する（アプリ終了時・CPU worker モードへの切替時など）。</summary>
    public async Task StopAsync(string reason = "アプリ終了")
    {
        await _opLock.WaitAsync();
        try
        {
            await StopManagedCoreAsync(reason);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task EnsureCoreAsync(bool fast, CancellationToken ct)
    {
        var cpu = _settings.UseCpuMode;
        var targetUrl = cpu ? _settings.CpuServerUrl : fast ? _settings.FastServerUrl : _settings.QualityServerUrl;
        var targetPort = GetPort(targetUrl);
        var mode = cpu ? "CPU" : ModeName(fast);
        // CPUモード+irodori-cpu worker バックエンド → HTTPサーバーは起動しない
        // （worker は SpeechEngine/MainForm 側で起動）。既存の自前管理サーバーを停止して資源を解放する。
        if (cpu && _settings.CpuBackend == "worker")
        {
            if (IsManagedRunning)
                await StopManagedCoreAsync("CPU worker モード（irodori-cpu）");
            RaiseStatus("CPU worker モード");
            return;
        }

        // 対象以外のモードURL（稼働中なら停止してVRAM/RAMを解放する）
        var others = new[] { _settings.QualityServerUrl, _settings.FastServerUrl, _settings.CpuServerUrl }
            .Where(u => u != targetUrl)
            .Select(u => (Url: u, Port: GetPort(u)))
            .ToList();

        // 1) 対象モードが既に起動中 → そのまま使う。他モードが混走していたら止める
        if (await ProbeAsync(targetUrl, requireLoaded: false, ct))
        {
            // 同一ポートでもチェックポイントが変わっていたら（INT8 切替など）自前管理サーバーを再起動する
            var desiredCkpt = (fast || cpu) ? _settings.FastCheckpoint : ResolveQuality().Ckpt;
            if (IsManagedRunning && _managedPort == targetPort && _managedCkpt != null && _managedCkpt != desiredCkpt)
            {
                _log($"チェックポイント変化を検出: {_managedCkpt} → {desiredCkpt}（サーバーを再起動します）");
                RaiseStatus($"{mode}チェックポイント切替 — サーバーを再起動します...");
                await StopManagedCoreAsync("チェックポイント切替");
                // 停止後は下方の起動フローへ続く（return しない）
            }
            else
            {
                RaiseStatus($"{mode}サーバー稼働中");
                foreach (var o in others)
                    if (await ProbeAsync(o.Url, requireLoaded: false, ct))
                        await StopOtherServerAsync(o.Port, o.Url, ct);
                return;
            }
        }

        // 2) 対象未起動 → 自前管理プロセス（他モード）を停止
        if (IsManagedRunning)
            await StopManagedCoreAsync("モード切替");

        // 3) 他モードの外部サーバーも停止してリソースを解放
        foreach (var o in others)
            if (await ProbeAsync(o.Url, requireLoaded: false, ct))
                await StopOtherServerAsync(o.Port, o.Url, ct);

        // 4) 対象モードを起動
        if (!TryResolveServerDir(out var serverDir, out var dirError))
        {
            _log($"サーバーを起動できません: {dirError}");
            RaiseStatus($"サーバー起動失敗: {dirError}");
            return;
        }

        RaiseStatus($"{mode}サーバーを起動中...");
        var launch = TryLaunchServer(serverDir, targetPort, fast, cpu);
        if (launch == null)
        {
            RaiseStatus("サーバー起動失敗（ログとREADMEを確認）");
            return;
        }

        RaiseStatus("モデル読み込み中...（約1分かかります）");
        var timeoutSec = Math.Max(30, _settings.ServerLoadTimeoutSec);
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (launch.Proc.HasExited)
            {
                var code = SafeExitCode(launch.Proc);
                _log($"サーバープロセスが異常終了しました（終了コード {code}）。ログ: {launch.LogPath}");
                RaiseStatus($"サーバー異常終了（コード {code}）");
                return;
            }
            if (await ProbeAsync(targetUrl, requireLoaded: true, ct))
            {
                var ckpt = (fast || cpu) ? _settings.FastCheckpoint : ResolveQuality().Ckpt;
                var prec = cpu ? "fp32" : fast ? _settings.FastPrecision : ResolveQuality().Prec;
                _log($"サーバー準備完了: PID {launch.Proc.Id}、ポート {targetPort}、{ckpt}（{prec}{(cpu ? "、CPU処理" : "")}）");
                RaiseStatus($"{mode}サーバー準備完了");
                return;
            }
            await Task.Delay(2000, ct);
        }
        _log($"サーバーが {timeoutSec} 秒以内に準備完了しませんでした");
        RaiseStatus("サーバー読み込みタイムアウト");
    }

    private sealed record Launch(Process Proc, string LogPath);

    private Launch? TryLaunchServer(string serverDir, int port, bool fast, bool cpu)
    {
        if (!TryResolvePython(serverDir, out var python, out var argsPrefix, out var pyError))
        {
            _log($"サーバーを起動できません: {pyError}");
            return null;
        }

        var logPath = Path.Combine(serverDir, cpu ? "server-cpu.log" : fast ? "server-fast.log" : "server.log");
        try
        {
            File.WriteAllText(logPath, ""); // 起動ごとにログ fresh
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = (argsPrefix + "-m irodori_openai_tts").Trim(),
                WorkingDirectory = serverDir, // .env と voices/ はcwd基準
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // pydantic-settings はプロセス環境変数が .env より優先される
            // チェックポイント/精度はモード＋INT8 切替（ResolveQuality）で解決する
            var ckpt = (fast || cpu) ? _settings.FastCheckpoint : ResolveQuality().Ckpt;
            var prec = cpu ? "fp32" : fast ? _settings.FastPrecision : ResolveQuality().Prec;
            psi.EnvironmentVariables["IRODORI_HOST"] = "127.0.0.1";
            psi.EnvironmentVariables["IRODORI_PORT"] = port.ToString();
            psi.EnvironmentVariables["IRODORI_HF_CHECKPOINT"] = ckpt;
            psi.EnvironmentVariables["IRODORI_MODEL_PRECISION"] = prec;
            if (cpu)
            {
                // CPU処理モード: モデルもコーデックもCPU実行（VRAM使用ゼロ）。CPUではfp32が最も安全
                psi.EnvironmentVariables["IRODORI_MODEL_DEVICE"] = "cpu";
                psi.EnvironmentVariables["IRODORI_CODEC_DEVICE"] = "cpu";
            }
            psi.EnvironmentVariables["IRODORI_PRELOAD"] = "true";
            // 周期的な empty_cache（既定: 10回合成ごと）は無効化。実測でレイテンテールの
            // ススパイク消滅を確認（初発話 max -116ms・中央値 -15ms・コストゼロ）
            psi.EnvironmentVariables["IRODORI_EMPTY_CACHE_INTERVAL"] = "0";

            // 親環境の PYTHONPATH/VIRTUAL_ENV/PYTHONHOME を除去する。サーバーは自前の .venv だけを使う
            // べきで、親（例: 別バージョンの venv）の site-packages が混入すると壊れる。実演:
            // hermes の PYTHONPATH に混入した cp314 版 pydantic_core が 3.12 .venv で
            // ImportError(ArgsKwargs) を起こしサーバーが起動クラッシュしていた。
            psi.EnvironmentVariables.Remove("PYTHONPATH");
            psi.EnvironmentVariables.Remove("VIRTUAL_ENV");
            psi.EnvironmentVariables.Remove("PYTHONHOME");

            var proc = Process.Start(psi);
            if (proc == null)
            {
                _log("サーバープロセスの起動に失敗しました");
                return null;
            }
            // 起動直後にジョブへ割当（shim が子プロセスを生成する前可能な限り早く）
            AssignToJob(proc);
            _managed = proc;
            _managedPort = port;
            _managedCkpt = ckpt;
            // レース防止: shim が既に実体を生成していた場合もジョブへ拾い込む
            if (_jobHandle != IntPtr.Zero)
                _ = AssignChildrenToJobAsync(proc.Id);

            var writer = new StreamWriter(logPath, append: false) { AutoFlush = true };
            _logWriter = writer;
            _ = PumpAsync(proc.StandardOutput, writer);
            _ = PumpAsync(proc.StandardError, writer);

            proc.EnableRaisingEvents = true;
            proc.Exited += OnManagedExited;
            return new Launch(proc, logPath);
        }
        catch (Exception e)
        {
            _log($"サーバー起動失敗: {e.Message}");
            return null;
        }
    }

    private void OnManagedExited(object? sender, EventArgs e)
    {
        if (sender is Process proc)
        {
            _log($"サーバープロセスが終了しました（終了コード {SafeExitCode(proc)}）");
            if (ReferenceEquals(_managed, proc)) _managed = null;
        }
        lock (_pumpLock)
        {
            try { _logWriter?.Dispose(); } catch { }
            _logWriter = null;
        }
    }

    private async Task StopManagedCoreAsync(string reason)
    {
        var proc = _managed;
        if (proc == null) return;
        _managed = null;
        _managedCkpt = null;
        var port = _managedPort;
        _log($"サーバーを停止します（{reason}）: PID {proc.Id}");
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await proc.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception e)
        {
            _log($"サーバー停止エラー: {e.Message}");
        }
        finally
        {
            lock (_pumpLock)
            {
                try { _logWriter?.Dispose(); } catch { }
                _logWriter = null;
            }
        }

        // 保険: ポートがまだ埋まっていたら（ジョブ割当レース等）ポート経由で強制 Kill
        await ForceKillPortAsync(port, "停止後の残骸確認");
    }

    /// <summary>指定ポートを LISTEN しているプロセスを taskkill する（最大 waitSeconds 待って再確認）。</summary>
    private async Task ForceKillPortAsync(int port, string reason, int waitSeconds = 3)
    {
        if (port <= 0) return;
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        var pids = FindListeningPids(port);
        while (pids.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            pids = FindListeningPids(port);
        }
        foreach (var pid in pids)
        {
            _log($"ポート {port} を残存管理中（{reason}）: taskkill /F /PID {pid}");
            try
            {
                using var kill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/F /PID {pid}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                if (kill != null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await kill.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception e)
            {
                _log($"taskkill 失敗: {e.Message}");
            }
        }
    }

    /// <summary>KILL_ON_JOB_CLOSE ジョブを作成（初回のみ）。失敗時は IntPtr.Zero。</summary>
    private IntPtr CreateKillOnCloseJob()
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, size))
            {
                CloseHandle(handle);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return handle;
    }

    private void AssignToJob(Process proc)
    {
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateKillOnCloseJob();
                if (_jobHandle == IntPtr.Zero)
                {
                    _log("警告: Job Object の作成に失敗しました（アプリ強制終了時にサーバーが残る可能性があります）");
                    return;
                }
            }
            if (!AssignProcessToJobObject(_jobHandle, proc.Handle))
            {
                _log($"警告: サーバーの Job Object 割当に失敗しました（error {Marshal.GetLastWin32Error()}）");
            }
        }
        catch (Exception e)
        {
            _log($"警告: Job Object 割当失敗: {e.Message}");
        }
    }

    /// <summary>
    /// shim（.venv\Scripts\python.exe）の子プロセス＝実体 python を数秒かけてジョブへ拾い込む。
    /// 起動直後の割当より後に生成された子でも、アプリ終了時の回収対象に含めるため。
    /// </summary>
    private async Task AssignChildrenToJobAsync(int parentPid)
    {
        var job = _jobHandle;
        if (job == IntPtr.Zero) return;
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(600);
            List<int> children;
            try { children = FindChildPids(parentPid); }
            catch { return; }
            foreach (var pid in children)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    AssignProcessToJobObject(job, p.Handle); // 同一ジョブ再割当は失敗しない
                }
                catch { }
            }
        }
    }

    private static List<int> FindChildPids(int parentPid)
    {
        var pids = new List<int>();
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(
                "wmic.exe", $"process where ParentProcessId={parentPid} get ProcessId /format:list")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            if (proc == null) return pids;
            var output = proc.StandardOutput.ReadToEnd();
            try { proc.WaitForExit(5000); } catch { }
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("ProcessId=", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["ProcessId=".Length..], out var pid) && pid > 0)
                    pids.Add(pid);
            }
        }
        catch { }
        return pids;
    }

    private async Task StopOtherServerAsync(int port, string url, CancellationToken ct)
    {
        if (!_settings.StopForeignServerOnSwitch)
        {
            _log($"注意: 他モードのサーバー（ポート {port}）が稼働中ですが StopForeignServerOnSwitch=false のため継続します（VRAMを占有します）");
            return;
        }

        _log($"VRAM解放のため他モードのサーバー（ポート {port}）を停止します...");
        if (IsManagedRunning && _managedPort == port)
        {
            await StopManagedCoreAsync("他モード（VRAM解放）");
            return;
        }

        var pids = FindListeningPids(port);
        if (pids.Count == 0)
        {
            _log($"ポート {port} のリッスンプロセスが見つかりません");
            return;
        }
        foreach (var pid in pids)
        {
            _log($"外部サーバーを停止: taskkill /F /PID {pid}");
            try
            {
                using var kill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/F /PID {pid}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                if (kill != null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await kill.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception e)
            {
                _log($"taskkill 失敗: {e.Message}");
            }
        }

        // ポートが離れるまで待つ（最大10秒）
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (!await ProbeAsync(url, requireLoaded: false, ct)) break;
            await Task.Delay(500, ct);
        }
    }

    private static List<int> FindListeningPids(int port)
    {
        var pids = new List<int>();
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("netstat.exe", "-ano -p TCP")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            if (proc == null) return pids;
            var output = proc.StandardOutput.ReadToEnd();
            try { proc.WaitForExit(5000); } catch { }
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.Contains("LISTENING")) continue;
                var cols = line.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 5) continue;
                if (!cols[1].EndsWith($":{port}", StringComparison.Ordinal)) continue;
                if (int.TryParse(cols[4], out var pid) && pid != 0 && !pids.Contains(pid))
                    pids.Add(pid);
            }
        }
        catch { }
        return pids;
    }

    private static async Task<bool> ProbeAsync(string url, bool requireLoaded, CancellationToken ct)
    {
        try
        {
            var resp = await ProbeHttp.GetAsync($"{url.TrimEnd('/')}/health", ct);
            if (!resp.IsSuccessStatusCode) return false;
            if (!requireLoaded) return true;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("runtime", out var rt)
                && rt.TryGetProperty("loaded", out var ld)
                && ld.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private async Task PumpAsync(StreamReader reader, StreamWriter writer)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                lock (_pumpLock)
                {
                    try { writer.WriteLine(line); } catch { }
                }
            }
        }
        catch { }
    }

    private bool TryResolveServerDir(out string dir, out string error)
        => TryResolveServerDir(_settings, out dir, out error);

    /// <summary>
    /// サーバーフォルダを解決する（設定の ServerDir → exe フォルダから親を辿って server/ を探索）。
    /// 参照音声の登録（VoiceFileStore）などサーバー外部からの配置にも使う。
    /// </summary>
    public static bool TryResolveServerDir(AppSettings settings, out string dir, out string error)
    {
        if (!string.IsNullOrWhiteSpace(settings.ServerDir))
        {
            if (Directory.Exists(settings.ServerDir))
            {
                dir = settings.ServerDir;
                error = "";
                return true;
            }
            dir = "";
            error = $"ServerDir が見つかりません: {settings.ServerDir}";
            return false;
        }
        // exe フォルダから親を辿って server/ を探す
        var cur = AppContext.BaseDirectory;
        for (var i = 0; i < 7 && !string.IsNullOrEmpty(cur); i++)
        {
            var candidate = Path.Combine(cur, "server");
            if (Directory.Exists(candidate)
                && (Directory.Exists(Path.Combine(candidate, "src", "irodori_openai_tts"))
                    || File.Exists(Path.Combine(candidate, ".venv", "Scripts", "python.exe"))))
            {
                dir = candidate;
                error = "";
                return true;
            }
            cur = Path.GetDirectoryName(cur.TrimEnd('\\', '/')) ?? "";
        }
        dir = "";
        error = "server フォルダを自動検出できませんでした（設定の ServerDir を指定してください）";
        return false;
    }

    private bool TryResolvePython(string serverDir, out string python, out string argsPrefix, out string error)
    {
        if (!string.IsNullOrWhiteSpace(_settings.ServerPython) && File.Exists(_settings.ServerPython))
        {
            python = _settings.ServerPython;
            argsPrefix = "";
            error = "";
            return true;
        }
        var venvPy = Path.Combine(serverDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(venvPy))
        {
            python = venvPy;
            argsPrefix = "";
            error = "";
            return true;
        }
        var uv = FindOnPath("uv.exe");
        if (uv != null)
        {
            python = uv;
            argsPrefix = "run --no-sync python ";
            error = "";
            return true;
        }
        python = "";
        argsPrefix = "";
        error = ".venv\\Scripts\\python.exe も uv も見つかりません。server フォルダで先に uv sync --extra cu128 を実行してください";
        return false;
    }

    private static string? FindOnPath(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var d in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var cand = Path.Combine(d.Trim(), exe);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }

    private static int GetPort(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Port > 0) return u.Port;
        return 8088;
    }

    private static string ModeName(bool fast) => fast ? "高速" : "高品質";

    private static int SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : -1; } catch { return -1; }
    }

    private void RaiseStatus(string message) => StatusChanged?.Invoke(message);
}