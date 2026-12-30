namespace IrodoriReader;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // IRODORI_INSTANCE 設定時は Mutex 名に接尾辞（開発テストの並行起動用・既定は単一インスタンス）
        string instSuffix = Environment.GetEnvironmentVariable("IRODORI_INSTANCE") ?? "";
        using var mutex = new Mutex(true, $@"Local\IrodoriReaderApp{instSuffix}", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "IrodoriReader はすでに起動しています。\nトレイアイコンを確認してください。",
                "IrodoriReader",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        var settings = AppSettings.Load();
        AppLog.Write($"IrodoriReader 起動（v0.1.0）");
        AppLog.Write($"設定: {AppSettings.SettingsPath}");
        PronunciationDictionary.Load();
        AppLog.Write($"発音辞書: {PronunciationDictionary.Count} 件読み込み");

        var engine = new SpeechEngine(settings, AppLog.Write);

        // TTSサーバーの自動管理（VRAM節約: 選択モードのサーバーのみ起動）
        TtsServerManager? serverManager = null;
        if (settings.ManageTtsServer)
        {
            serverManager = new TtsServerManager(settings, AppLog.Write);
            engine.EnsureServerAsync = ct => serverManager.EnsureRunningAsync(settings.UseFastMode, ct);
        }
        else
        {
            AppLog.Write("TTSサーバー自動管理: 無効（ManageTtsServer=false）。外部サーバーを接続します。");
        }

        // CPU モードの worker バックエンド（irodori-cpu・JSONL プロトコル）。ManageTtsServer に関わらずアプリ管理
        var cpuWorker = new IrodoriCpuWorker(settings, AppLog.Write);
        engine.CpuWorker = cpuWorker;

        var tcp = new BouyomiTcpServer(settings, engine, AppLog.Write);
        var http = new BouyomiHttpServer(settings, engine, AppLog.Write);

        try
        {
            tcp.Start();
        }
        catch (Exception e)
        {
            AppLog.Write($"TCP 受付の起動に失敗（ポート {settings.TcpPort}）: {e.Message}");
        }
        try
        {
            http.Start();
        }
        catch (Exception e)
        {
            AppLog.Write($"HTTP 受付の起動に失敗（ポート {settings.HttpPort}）: {e.Message}");
        }

        var form = new MainForm(settings, engine, tcp, http, serverManager, cpuWorker);
        Application.Run(form);

        // 終了時: まず engine を Dispose してサーバー待機中ワーカーを中断する
        // （さもないと StopAsync が _opLock を掴まれたままロード待機で最大5分ハングする）
        engine.Dispose();
        if (serverManager != null && settings.StopServerOnExit)
        {
            // 30秒上限。これを超えてもプロセス終了時に Job Object がサーバーを必ず回収する
            try { serverManager.StopAsync().Wait(TimeSpan.FromSeconds(30)); }
            catch (Exception e) { AppLog.Write($"サーバー停止失敗: {e.Message}"); }
        }
        // CPU worker 停止（10秒上限。超えても Job Object が回収する）
        try { cpuWorker.StopAsync().Wait(TimeSpan.FromSeconds(10)); }
        catch (Exception e) { AppLog.Write($"CPU worker 停止失敗: {e.Message}"); }

        tcp.Dispose();
        http.Dispose();
        AppLog.Write("終了しました");
    }
}