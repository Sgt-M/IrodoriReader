namespace IrodoriReader;

public class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly SpeechEngine _engine;
    private readonly BouyomiTcpServer _tcp;
    private readonly BouyomiHttpServer _http;
    private readonly TtsServerManager? _serverManager;

    private NotifyIcon _tray = null!;
    private ToolStripMenuItem _trayPauseResume = null!;
    private TextBox _txtInput = null!;
    private TextBox _txtLog = null!;
    private ComboBox _cmbVoice = null!;
    private ComboBox _cmbSteps = null!;
    private Label _lblSteps = null!;
    private RadioButton _rbFast = null!;
    private RadioButton _rbCpu = null!;
    private RadioButton _rbQuality = null!;
    private Label _lblStatus = null!;
    private TrackBar _trkSpeed = null!;
    private TrackBar _trkVolume = null!;
    private Label _lblSpeedVal = null!;
    private Label _lblVolumeVal = null!;
    private bool _reallyExit;

    public MainForm(AppSettings settings, SpeechEngine engine, BouyomiTcpServer tcp, BouyomiHttpServer http, TtsServerManager? serverManager)
    {
        _settings = settings;
        _engine = engine;
        _tcp = tcp;
        _http = http;
        _serverManager = serverManager;
        BuildUi();
        WireEvents();
    }

    private void BuildUi()
    {
        Text = "IrodoriReader — 棒読みちゃん互換 読み上げ（Irodori-TTS v5）";
        Size = new Size(640, 560);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(480, 400);

        // 中央: ログ
        _txtLog = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BackColor = SystemColors.Window,
            Font = new Font("Meiryo UI", 9F),
        };

        // 上: 入力
        var inputGroup = new GroupBox { Text = "入力", Dock = DockStyle.Top, Height = 140, Padding = new Padding(8) };
        _txtInput = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Meiryo UI", 10F),
        };
        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 110,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(6, 0, 0, 0),
        };
        var btnSpeak = new Button { Text = "読み上げ (&S)", Width = 96, Height = 34 };
        var btnStop = new Button { Text = "停止", Width = 96, Height = 30 };
        var btnClear = new Button { Text = "クリア", Width = 96, Height = 30 };
        btnSpeak.Click += (_, _) => SpeakFromUi();
        btnStop.Click += (_, _) => { _engine.StopAll(); };
        btnClear.Click += (_, _) => _txtLog.Clear();
        btnPanel.Controls.AddRange(new Control[] { btnSpeak, btnStop, btnClear });
        inputGroup.Controls.Add(_txtInput);
        inputGroup.Controls.Add(btnPanel);

        // 下: クイック設定
        var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 122, Padding = new Padding(8) };
        var lblVoice = new Label { Text = "声色:", AutoSize = true, Location = new Point(8, 14) };
        _cmbVoice = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(56, 10),
            Width = 200,
        };
        _cmbVoice.Items.Add("既定");
        for (var i = 0; i < _settings.Voices.Count; i++)
            _cmbVoice.Items.Add(_settings.Voices[i].Name);
        // 前回選択した声色を復元（プロファイル構成に合わせてクランプ）
        _cmbVoice.SelectedIndex = Math.Clamp(_settings.LastVoiceIndex, 0, _cmbVoice.Items.Count - 1);
        _cmbVoice.SelectedIndexChanged += (_, _) =>
        {
            if (_cmbVoice.SelectedIndex >= 0 && _cmbVoice.SelectedIndex != _settings.LastVoiceIndex)
            {
                _settings.LastVoiceIndex = _cmbVoice.SelectedIndex;
                _settings.Save();
            }
        };

        // ステップ数選択。選択肢はモード依存（UpdateStepsCombo 参照）:
        // 高品質(RF)=既定(40)/8/12/16/20、高速・CPU(MeanFlow)=既定(4)/2/8/16
        _lblSteps = new Label { Text = "ステップ数:", AutoSize = true, Location = new Point(8, 44) };
        _cmbSteps = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(92, 40),
            Width = 100,
        };
        // 初期投入はラジオボタン生成後の UpdateStepsCombo()（BuildUi 末尾）で行う
        _cmbSteps.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressStepsEvent) return;
            if (_rbFast.Checked || _rbCpu.Checked)
            {
                var v = _cmbSteps.SelectedIndex switch { 1 => 2, 2 => 8, 3 => 16, _ => 0 };
                if (_settings.FastNumSteps != v) { _settings.FastNumSteps = v; _settings.Save(); }
            }
            else
            {
                var v = _cmbSteps.SelectedIndex switch { 1 => 8, 2 => 12, 3 => 16, 4 => 20, _ => 0 };
                if (_settings.QualityNumSteps != v) { _settings.QualityNumSteps = v; _settings.Save(); }
            }
        };
        new ToolTip().SetToolTip(_cmbSteps,
            "サンプリングステップ数。\n既定 = モデルの既定ステップ数（高品質: RF 40 / 高速・CPU: MeanFlow 4）。\n小さいほど速く低品質、大きいほど高品質で減速します。\n実測 (RTX 5080): 高品質20≒40の1.5倍速、高速2≒4の1.1倍速。");

        _rbQuality = new RadioButton { Text = "高品質 (RF40)", Location = new Point(272, 11), AutoSize = true, Checked = !_settings.UseFastMode && !_settings.UseCpuMode };
        _rbFast = new RadioButton { Text = "高速 (MeanFlow4)", Location = new Point(272, 37), AutoSize = true, Checked = _settings.UseFastMode && !_settings.UseCpuMode };
        _rbCpu = new RadioButton { Text = "CPU (GPU不要)", Location = new Point(272, 63), AutoSize = true, Checked = _settings.UseCpuMode };
        _rbQuality.CheckedChanged += (_, _) => ApplyMode();
        _rbFast.CheckedChanged += (_, _) => ApplyMode();
        _rbCpu.CheckedChanged += (_, _) => ApplyMode();

        var btnSettings = new Button { Text = "設定...", Location = new Point(430, 9), Width = 80, Height = 28 };
        btnSettings.Click += (_, _) => OpenSettings();
        var btnDict = new Button { Text = "辞書...", Location = new Point(430, 41), Width = 80, Height = 28 };
        btnDict.Click += (_, _) => OpenDictionary();

        _lblStatus = new Label
        {
            Text = "サーバー確認中...",
            AutoSize = false,
            Dock = DockStyle.Bottom,
            Height = 22,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.DimGray,
        };

        bottomPanel.Controls.Add(lblVoice);
        bottomPanel.Controls.Add(_cmbVoice);
        bottomPanel.Controls.Add(_lblSteps);
        bottomPanel.Controls.Add(_cmbSteps);
        bottomPanel.Controls.Add(_rbQuality);
        bottomPanel.Controls.Add(_rbFast);
        bottomPanel.Controls.Add(_rbCpu);
        bottomPanel.Controls.Add(btnSettings);
        bottomPanel.Controls.Add(btnDict);
        bottomPanel.Controls.Add(_lblStatus);
        UpdateStepsCombo();

        // 下（クイック設定の上）: 速度・音量スライダー — 読み上げ既定値に即反映
        var sliderPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 58,
            ColumnCount = 7,
            RowCount = 1,
            Padding = new Padding(8, 0, 8, 0),
        };
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));   // 「速度:」
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));   // 数値
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 28));   // 余白
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));   // 「音量:」
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sliderPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));   // 数値
        sliderPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var lblSpeed = new Label { Text = "速度:", AutoSize = true, Margin = new Padding(3, 18, 3, 3) };
        _trkSpeed = new TrackBar
        {
            Minimum = 50,
            Maximum = 300,
            TickFrequency = 25,
            TickStyle = TickStyle.BottomRight,
            SmallChange = 5,
            LargeChange = 25,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 6, 0, 0),
        };
        _lblSpeedVal = new Label
        {
            Text = "100", AutoSize = false, Width = 36, Height = 20,
            Margin = new Padding(2, 18, 2, 3), TextAlign = ContentAlignment.MiddleLeft,
        };
        var lblVolume = new Label { Text = "音量:", AutoSize = true, Margin = new Padding(3, 18, 3, 3) };
        _trkVolume = new TrackBar
        {
            Minimum = 0,
            Maximum = 100,
            TickFrequency = 10,
            TickStyle = TickStyle.BottomRight,
            SmallChange = 5,
            LargeChange = 10,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 6, 0, 0),
        };
        _lblVolumeVal = new Label
        {
            Text = "100", AutoSize = false, Width = 36, Height = 20,
            Margin = new Padding(2, 18, 2, 3), TextAlign = ContentAlignment.MiddleLeft,
        };

        // スライダー = 読み上げ既定値。変化は即反映（TCP/HTTP の speed/volume=-1 も追随）、
        // ドラッグ確定（Scroll）で settings.json に永続化
        _trkSpeed.ValueChanged += (_, _) =>
        {
            _settings.DefaultSpeed = _trkSpeed.Value;
            _lblSpeedVal.Text = _trkSpeed.Value.ToString();
        };
        _trkSpeed.Scroll += (_, _) => _settings.Save();
        _trkVolume.ValueChanged += (_, _) =>
        {
            _settings.DefaultVolume = _trkVolume.Value;
            _lblVolumeVal.Text = _trkVolume.Value.ToString();
        };
        _trkVolume.Scroll += (_, _) => _settings.Save();

        _trkSpeed.Value = Math.Clamp(_settings.DefaultSpeed, _trkSpeed.Minimum, _trkSpeed.Maximum);
        _lblSpeedVal.Text = _trkSpeed.Value.ToString();
        _trkVolume.Value = Math.Clamp(_settings.DefaultVolume, _trkVolume.Minimum, _trkVolume.Maximum);
        _lblVolumeVal.Text = _trkVolume.Value.ToString();

        sliderPanel.Controls.Add(lblSpeed, 0, 0);
        sliderPanel.Controls.Add(_trkSpeed, 1, 0);
        sliderPanel.Controls.Add(_lblSpeedVal, 2, 0);
        sliderPanel.Controls.Add(lblVolume, 4, 0);
        sliderPanel.Controls.Add(_trkVolume, 5, 0);
        sliderPanel.Controls.Add(_lblVolumeVal, 6, 0);

        Controls.Add(_txtLog);
        Controls.Add(inputGroup);
        Controls.Add(sliderPanel);
        Controls.Add(bottomPanel);

        // トレイ
        BuildTray();

        AppLog.Message += line => AppendLog(line);
        _engine.StateChanged += state => OnUiSafe(() => UpdateStateUi(state));
        Shown += async (_, _) =>
        {
            // 起動時: 選択モードのサーバーを確保（自動管理有効時は起動→読み込み待ち）
            if (_serverManager != null)
                await SwitchServerAsync(_settings.UseFastMode);
            else
                await RefreshServerStatusAsync();
        };
    }

    private void BuildTray()
    {
        _trayPauseResume = new ToolStripMenuItem("ポーズ (&P)");
        _trayPauseResume.Click += (_, _) =>
        {
            if (_engine.IsPaused) _engine.Resume();
            else _engine.Pause();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("開く (&O)", null, (_, _) => ShowFromTray());
        menu.Items.Add("閉じる (&C)", null, (_, _) => Hide());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_trayPauseResume);
        menu.Items.Add("スキップ (&K)", null, (_, _) => _engine.Skip());
        menu.Items.Add("停止 (&T)", null, (_, _) => _engine.StopAll());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("設定...", null, (_, _) => OpenSettings());
        menu.Items.Add("辞書...", null, (_, _) => OpenDictionary());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了 (&X)", null, (_, _) => ExitApp());

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "IrodoriReader",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    private void WireEvents()
    {
        FormClosing += (_, e) =>
        {
            if (!_reallyExit)
            {
                e.Cancel = true;
                Hide();
                // トレイアイコンが見つかりやすいようヒントを表示
                try
                {
                    _tray.ShowBalloonTip(3000, "IrodoriReader",
                        "トレイに最小化されました。完全終了はトレイアイコンの右クリック→［終了］（または http://127.0.0.1:50080/exit）",
                        ToolTipIcon.Info);
                }
                catch { }
                return;
            }
            _tray.Visible = false;
        };
        _http.ExitRequested = () => OnUiSafe(ExitApp);
        _txtInput.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SpeakFromUi();
            }
        };
    }

    private void SpeakFromUi()
    {
        var text = _txtInput.Text.Trim();
        if (text.Length == 0) return;
        var voiceIndex = _cmbVoice.SelectedIndex <= 0 ? 0 : _cmbVoice.SelectedIndex;
        _engine.Enqueue(new TalkItem
        {
            Text = text,
            Speed = -1,
            Pitch = -1,
            Volume = -1,
            VoiceIndex = voiceIndex,
            Source = "UI",
        });
        _txtInput.Clear();
    }

    private bool _suppressStepsEvent;

    /// <summary>ステップ数コンボを現モード向けに再構築し選択を同期する。
    /// 高品質(RF)=既定(40)/8/12/16/20、高速・CPU(MeanFlow)=既定(4)/2/8/16。</summary>
    private void UpdateStepsCombo()
    {
        if (_cmbSteps == null || _lblSteps == null || _rbFast == null || _rbCpu == null) return;
        var meanFlow = _rbFast.Checked || _rbCpu.Checked;
        _suppressStepsEvent = true;
        _cmbSteps.Items.Clear();
        if (meanFlow)
        {
            _cmbSteps.Items.AddRange(new object[] { "既定 (4)", "2", "8", "16" });
            _cmbSteps.SelectedIndex = _settings.FastNumSteps switch { 2 => 1, 8 => 2, 16 => 3, _ => 0 };
        }
        else
        {
            _cmbSteps.Items.AddRange(new object[] { "既定 (40)", "8", "12", "16", "20" });
            _cmbSteps.SelectedIndex = _settings.QualityNumSteps switch { 8 => 1, 12 => 2, 16 => 3, 20 => 4, _ => 0 };
        }
        _suppressStepsEvent = false;
    }

    private void ApplyMode()
    {
        var cpu = _rbCpu.Checked;
        var fast = _rbFast.Checked;
        UpdateStepsCombo();
        if (_settings.UseCpuMode == cpu && _settings.UseFastMode == fast) return;
        _settings.UseCpuMode = cpu;
        _settings.UseFastMode = fast;
        _settings.Save();
        AppLog.Write(cpu
            ? "モード: CPU (MeanFlow fp32・CPU処理・VRAM使用ゼロ)"
            : fast ? "モード: 高速 (MeanFlow 4ステップ)" : "モード: 高品質 (RF 40ステップ)");
        _ = SwitchServerAsync(fast);
    }

    /// <summary>
    /// 指定モードのサーバーを確保する。自動管理が有効なら起動/読み込み待ちを行い、
    /// 無効なら単にステータスを更新する。VRAM節約のため他モードのサーバーは停止される。
    /// </summary>
    private async System.Threading.Tasks.Task SwitchServerAsync(bool fast)
    {
        if (_serverManager == null)
        {
            await RefreshServerStatusAsync();
            return;
        }
        try
        {
            await _serverManager.EnsureRunningAsync(fast);
        }
        catch (System.Exception e)
        {
            AppLog.Write($"サーバー確保失敗: {e.Message}");
        }
        await RefreshServerStatusAsync();
    }

    private void OpenDictionary()
    {
        using var dlg = new DictionaryForm();
        dlg.ShowDialog(this);
    }

    private void OpenSettings()
    {
        var (modeBeforeFast, modeBeforeCpu) = (_settings.UseFastMode, _settings.UseCpuMode);
        using var dlg = new SettingsForm(_settings, _engine);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            // 声色一覧をコンボに反映（プロファイル変更後も選択を維持・クランプ）
            _cmbVoice.Items.Clear();
            _cmbVoice.Items.Add("既定");
            for (var i = 0; i < _settings.Voices.Count; i++)
                _cmbVoice.Items.Add(_settings.Voices[i].Name);
            _cmbVoice.SelectedIndex = Math.Clamp(_settings.LastVoiceIndex, 0, _cmbVoice.Items.Count - 1);
            _rbCpu.Checked = _settings.UseCpuMode;
            _rbQuality.Checked = !_settings.UseFastMode && !_settings.UseCpuMode;
            _rbFast.Checked = _settings.UseFastMode && !_settings.UseCpuMode;
            // 設定ダイアログで変えた速度・音量をスライダーへ同期
            _trkSpeed.Value = Math.Clamp(_settings.DefaultSpeed, _trkSpeed.Minimum, _trkSpeed.Maximum);
            _lblSpeedVal.Text = _trkSpeed.Value.ToString();
            _trkVolume.Value = Math.Clamp(_settings.DefaultVolume, _trkVolume.Minimum, _trkVolume.Maximum);
            _lblVolumeVal.Text = _trkVolume.Value.ToString();
            AppLog.Write("設定を保存しました");
            if (_settings.UseFastMode != modeBeforeFast || _settings.UseCpuMode != modeBeforeCpu)
                _ = SwitchServerAsync(_settings.UseFastMode);
            else
                _ = RefreshServerStatusAsync();
        }
    }

    private async System.Threading.Tasks.Task RefreshServerStatusAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var qualityTask = CheckAsync(http, _settings.QualityServerUrl);
            var fastTask = CheckAsync(http, _settings.FastServerUrl);
            var cpuTask = CheckAsync(http, _settings.CpuServerUrl);
            await System.Threading.Tasks.Task.WhenAll(qualityTask, fastTask, cpuTask);
            OnUiSafe(() =>
            {
                var mode = _settings.UseCpuMode ? "CPU" : _settings.UseFastMode ? "高速" : "高品質";
                var active = _settings.UseCpuMode ? cpuTask.Result : _settings.UseFastMode ? fastTask.Result : qualityTask.Result;
                _lblStatus.Text = $"モード: {mode}（サーバー: {active}）　" +
                                 $"高品質: {qualityTask.Result}　高速: {fastTask.Result}　CPU: {cpuTask.Result}　" +
                                 $"TCP:{_tcp.ActualPort} HTTP:{_http.ActualPort}";
                _lblStatus.ForeColor = active switch
                {
                    "OK" => Color.ForestGreen,
                    "読み込み中" => Color.DarkOrange,
                    _ => Color.Firebrick,
                };
            });
        }
        catch (Exception e)
        {
            OnUiSafe(() => _lblStatus.Text = $"サーバー確認エラー: {e.Message}");
        }
    }

    private static async System.Threading.Tasks.Task<string> CheckAsync(System.Net.Http.HttpClient http, string url)
    {
        try
        {
            var resp = await http.GetAsync($"{url.TrimEnd('/')}/health");
            if (!resp.IsSuccessStatusCode) return $"HTTP{(int)resp.StatusCode}";
            // runtime.loaded でモデル読み込み完了か判断（読み込み中は "読み込み中"）
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var loaded = doc.RootElement.TryGetProperty("runtime", out var rt)
                && rt.TryGetProperty("loaded", out var ld)
                && ld.ValueKind == System.Text.Json.JsonValueKind.True;
            return loaded ? "OK" : "読み込み中";
        }
        catch
        {
            return "接続不可";
        }
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _reallyExit = true;
        Close();
    }

    private void UpdateStateUi(EngineState state)
    {
        _trayPauseResume.Text = state == EngineState.Paused ? "再開 (&P)" : "ポーズ (&P)";
        _tray.Text = state switch
        {
            EngineState.Speaking => "IrodoriReader — 読み上げ中",
            EngineState.Paused => "IrodoriReader — ポーズ中",
            _ => "IrodoriReader",
        };
    }

    private void AppendLog(string line) => OnUiSafe(() =>
    {
        _txtLog.AppendText(line + Environment.NewLine);
        // 長くなりすぎたら古い行を削る
        if (_txtLogLinesOverLimit())
        {
            var all = _txtLog.Text;
            var idx = all.IndexOf(Environment.NewLine, StringComparison.Ordinal);
            if (idx > 0) _txtLog.Text = all[(idx + Environment.NewLine.Length)..];
        }
        _txtLog.SelectionStart = _txtLog.TextLength;
        _txtLog.ScrollToCaret();
    });

    private bool _txtLogLinesOverLimit()
    {
        // 簡易チェック: 文字数のおおまかな上限
        return _txtLog.TextLength > 200_000;
    }

    private void OnUiSafe(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { }
        }
        else action();
    }
}