namespace IrodoriReader;

/// <summary>設定ダイアログ。ポート・サーバーURL・声色プロファイルの管理。</summary>
public class SettingsForm : Form
{
    private readonly AppSettings _settings;
    private readonly SpeechEngine _engine;
    private NumericUpDown _numTcpPort = null!;
    private NumericUpDown _numHttpPort = null!;
    private TextBox _txtQualityUrl = null!;
    private TextBox _txtFastUrl = null!;
    private RadioButton _rbModeQuality = null!;
    private RadioButton _rbModeFast = null!;
    private RadioButton _rbModeCpu = null!;
    private TextBox _txtCpuUrl = null!;
    private NumericUpDown _numSpeed = null!;
    private NumericUpDown _numVolume = null!;
    private CheckBox _chkManageServer = null!;
    private CheckBox _chkStopOnExit = null!;
    private CheckBox _chkStopForeign = null!;
    private CheckBox _chkCloseButtonExits = null!;
    private CheckBox _chkRemoteVoiceUseUi = null!;
    private CheckBox _chkRemoteSpeed = null!;
    private CheckBox _chkRemoteVolume = null!;
    private CheckBox _chkSaveWav = null!;
    private CheckBox _chkStretchSpeed = null!;
    private TextBox _txtServerDir = null!;
    private ComboBox _cmbCpuBackend = null!;
    private ComboBox _cmbCpuModel = null!;
    private ComboBox _cmbCpuPrecision = null!;
    private NumericUpDown _numCpuThreads = null!;
    private ListBox _lstVoices = null!;
    private int _editingIndex = -1;

    public SettingsForm(AppSettings settings, SpeechEngine engine)
    {
        _settings = settings;
        _engine = engine;
        Text = "設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(660, 1073);
        Font = new Font("Meiryo UI", 9F);
        BuildUi();
        LoadValues();
    }

    private void BuildUi()
    {
        // ── 上: サーバー設定 ──
        var serverGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 8,
            Padding = new Padding(10, 8, 10, 4),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        serverGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        serverGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 8; i++)
            serverGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        _numTcpPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Width = 120 };
        _numHttpPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Width = 120 };
        _txtQualityUrl = new TextBox { Width = 380 };
        _txtFastUrl = new TextBox { Width = 380 };
        _txtCpuUrl = new TextBox { Width = 380 };
        _rbModeQuality = new RadioButton { Text = "高品質 (RF40)", AutoSize = true };
        _rbModeFast = new RadioButton { Text = "高速 (MeanFlow4)", AutoSize = true, Margin = new Padding(14, 3, 0, 0) };
        _rbModeCpu = new RadioButton { Text = "CPU (GPU不要・VRAM使用ゼロ)", AutoSize = true, Margin = new Padding(14, 3, 0, 0) };
        _numSpeed = new NumericUpDown { Minimum = 50, Maximum = 300, Width = 120 };
        _numVolume = new NumericUpDown { Minimum = 0, Maximum = 100, Width = 120 };

        AddGridRow(serverGrid, 0, "TCP ポート（Socket連携）", _numTcpPort);
        AddGridRow(serverGrid, 1, "HTTP ポート", _numHttpPort);
        AddGridRow(serverGrid, 2, "高品質サーバー URL", _txtQualityUrl);
        AddGridRow(serverGrid, 3, "高速サーバー URL", _txtFastUrl);
        AddGridRow(serverGrid, 4, "CPUサーバー URL", _txtCpuUrl);
        var modePanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Height = 28,
            Margin = new Padding(3, 4, 3, 3),
        };
        modePanel.Controls.Add(_rbModeQuality);
        modePanel.Controls.Add(_rbModeFast);
        modePanel.Controls.Add(_rbModeCpu);
        AddGridRow(serverGrid, 5, "モード", modePanel);
        AddGridRow(serverGrid, 6, "デフォルト速度（50〜300）", _numSpeed);
        AddGridRow(serverGrid, 7, "デフォルト音量（0〜100）", _numVolume);

        // ── 中央: 声色プロファイル（詳細編集はダイアログ） ──
        var voiceGroup = new GroupBox
        {
            Text = "声色プロファイル（TCP 声質 1..N の順に対応、0 は先頭＝既定）",
            Dock = DockStyle.Fill,
            Padding = new Padding(10),
        };

        _lstVoices = new ListBox { Width = 300, Dock = DockStyle.Left };
        _lstVoices.SelectedIndexChanged += (_, _) => _editingIndex = _lstVoices.SelectedIndex;

        var sidePanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(12, 4, 4, 4),
        };
        sidePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sidePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        sidePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        sidePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        sidePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var btnAdd = new Button { Text = "追加...", Width = 140, Height = 30 };
        var btnEdit = new Button { Text = "詳細編集...", Width = 140, Height = 30 };
        var btnDelete = new Button { Text = "削除", Width = 140, Height = 30 };
        btnAdd.Click += (_, _) => AddVoice();
        btnEdit.Click += (_, _) => EditVoice();
        btnDelete.Click += (_, _) => DeleteVoice();
        sidePanel.Controls.Add(btnAdd, 0, 0);
        sidePanel.Controls.Add(btnEdit, 0, 1);
        sidePanel.Controls.Add(btnDelete, 0, 2);

        var hint = new Label
        {
            Text = "［詳細編集...］でシード・サンプル音声・\ncaption・プレビューを設定できます。\n\nリスト为上から TCP 声質 1..N に対応します。",
            AutoSize = true,
            Font = new Font("Meiryo UI", 8F),
            ForeColor = Color.DimGray,
            Margin = new Padding(3, 10, 3, 3),
        };
        sidePanel.Controls.Add(hint, 0, 3);

        voiceGroup.Controls.Add(sidePanel);
        voiceGroup.Controls.Add(_lstVoices);

        // ── 下: OK / キャンセル ──
        var okCancel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 46,
            Padding = new Padding(8),
        };
        var ok = new Button { Text = "OK", Width = 90, Height = 30 };
        var cancel = new Button { Text = "キャンセル", Width = 90, Height = 30 };
        ok.Click += (_, _) => { ApplyValues(); DialogResult = DialogResult.OK; Close(); };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        okCancel.Controls.Add(ok);
        okCancel.Controls.Add(cancel);

        // ── 中央: サーバー管理（VRAM節約） ──
        var serverGroup = new GroupBox
        {
            Text = "サーバー管理（VRAM節約: 選択モードのサーバーのみ起動）",
            Dock = DockStyle.Top,
            Height = 331,
            Padding = new Padding(10, 4, 10, 4),
        };
        var srvGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 10,
        };
        srvGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        srvGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
        for (var i = 0; i < 9; i++) srvGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));

        _chkManageServer = new CheckBox { Text = "TTSサーバーを自動起動／停止する", AutoSize = true };
        _chkStopOnExit = new CheckBox { Text = "アプリ終了時にサーバーも停止する", AutoSize = true };
        _chkStopForeign = new CheckBox { Text = "モード切替時に他モードのサーバーも停止する（外部起動含む）", AutoSize = true };
        _chkCloseButtonExits = new CheckBox { Text = "ウィンドウの✕ボタンでアプリを終了する（トレイ最小化しない）", AutoSize = true };
        _chkRemoteVoiceUseUi = new CheckBox { Text = "TCP/HTTP読み上げはメイン画面の選択声色を使用（送信側声質指定を無視）", AutoSize = true };
        _chkRemoteSpeed = new CheckBox { Text = "TCP/HTTP読み上げはメイン画面の速度を使用（送信側速度指定を無視）", AutoSize = true };
        _chkRemoteVolume = new CheckBox { Text = "TCP/HTTP読み上げはメイン画面の音量を使用（送信側音量指定を無視）", AutoSize = true };
        _chkSaveWav = new CheckBox { Text = "読み上げ音声をWAVファイルとして保存する（exe隣の wav フォルダ）", AutoSize = true };
        _chkStretchSpeed = new CheckBox { Text = "読み上げ速度はアプリ側で伸縮する（ピッチ保持・推奨。OFFで音声側で速度合成）", AutoSize = true };
        _txtServerDir = new TextBox { Width = 360 };

        srvGrid.Controls.Add(_chkManageServer, 0, 0);
        srvGrid.SetColumnSpan(_chkManageServer, 2);
        srvGrid.Controls.Add(_chkStopOnExit, 0, 1);
        srvGrid.SetColumnSpan(_chkStopOnExit, 2);
        srvGrid.Controls.Add(_chkStopForeign, 0, 2);
        srvGrid.SetColumnSpan(_chkStopForeign, 2);
        srvGrid.Controls.Add(_chkCloseButtonExits, 0, 3);
        srvGrid.SetColumnSpan(_chkCloseButtonExits, 2);
        srvGrid.Controls.Add(_chkRemoteVoiceUseUi, 0, 4);
        srvGrid.SetColumnSpan(_chkRemoteVoiceUseUi, 2);
        srvGrid.Controls.Add(_chkRemoteSpeed, 0, 5);
        srvGrid.SetColumnSpan(_chkRemoteSpeed, 2);
        srvGrid.Controls.Add(_chkRemoteVolume, 0, 6);
        srvGrid.SetColumnSpan(_chkRemoteVolume, 2);
        srvGrid.Controls.Add(_chkSaveWav, 0, 7);
        srvGrid.SetColumnSpan(_chkSaveWav, 2);
        srvGrid.Controls.Add(_chkStretchSpeed, 0, 8);
        srvGrid.SetColumnSpan(_chkStretchSpeed, 2);
        srvGrid.Controls.Add(new Label
        {
            Text = "サーバーフォルダ（空 = 自動検出）",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 6, 3, 3),
        }, 0, 9);
        _txtServerDir.Margin = new Padding(3, 3, 3, 3);
        _txtServerDir.Anchor = AnchorStyles.Left;
        srvGrid.Controls.Add(_txtServerDir, 1, 9);
        serverGroup.Controls.Add(srvGrid);

        // ── 中央: CPU モード（バックエンド選択・irodori-cpu worker / PyTorch サーバー） ──
        var cpuGroup = new GroupBox
        {
            Text = "CPU モード（バックエンド選択）",
            Dock = DockStyle.Top,
            Height = 182,
            Padding = new Padding(10, 4, 10, 4),
        };
        var cpuGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 5,
        };
        cpuGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        cpuGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 5; i++) cpuGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));

        _cmbCpuBackend = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380 };
        _cmbCpuBackend.Items.AddRange(new object[] { "irodori-cpu worker（高速・推奨）", "PyTorch サーバー（互換）" });
        _cmbCpuModel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380 };
        _cmbCpuModel.Items.AddRange(new object[] {
            "MeanFlow v5（既定・標準）",
            "v5 RF（高品質・voice_caption対応）",
            "PDD4（4ステップ固定・最速）" });
        _cmbCpuPrecision = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380 };
        _cmbCpuPrecision.Items.AddRange(new object[] { "f32（検証済・推奨）", "int8（約2倍速・品質差僅少）" });
        _numCpuThreads = new NumericUpDown { Minimum = 1, Maximum = 64, Value = 8, Width = 80 };
        _cmbCpuBackend.SelectedIndexChanged += (_, _) =>
        {
            _cmbCpuModel.Enabled = _cmbCpuBackend.SelectedIndex == 0;
            _cmbCpuPrecision.Enabled = _cmbCpuBackend.SelectedIndex == 0;
            _numCpuThreads.Enabled = _cmbCpuBackend.SelectedIndex == 0;
        };

        var cpuHint = new Label
        {
            Text = "irodori-cpu = C++ ネイティブエンジン（worker プロセス）。モデルは初回のみ自動 DL（~1.6GB/種）。\n変更時は CPU バックエンドを再起動します。スレッド数は少なめが速い場合あり（実測基準 8）。",
            AutoSize = true,
            Font = new Font("Meiryo UI", 8F),
            ForeColor = Color.DimGray,
            Margin = new Padding(3, 4, 3, 3),
        };
        cpuGrid.Controls.Add(new Label { Text = "バックエンド", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, 0);
        _cmbCpuBackend.Margin = new Padding(3, 5, 3, 3);
        _cmbCpuBackend.Anchor = AnchorStyles.Left;
        cpuGrid.Controls.Add(_cmbCpuBackend, 1, 0);
        cpuGrid.Controls.Add(new Label { Text = "モデル（irodori-cpu）", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, 1);
        _cmbCpuModel.Margin = new Padding(3, 5, 3, 3);
        _cmbCpuModel.Anchor = AnchorStyles.Left;
        cpuGrid.Controls.Add(_cmbCpuModel, 1, 1);
        cpuGrid.Controls.Add(new Label { Text = "計算精度（irodori-cpu）", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, 2);
        _cmbCpuPrecision.Margin = new Padding(3, 5, 3, 3);
        _cmbCpuPrecision.Anchor = AnchorStyles.Left;
        cpuGrid.Controls.Add(_cmbCpuPrecision, 1, 2);
        cpuGrid.Controls.Add(new Label { Text = "スレッド数（irodori-cpu）", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, 3);
        _numCpuThreads.Margin = new Padding(3, 5, 3, 3);
        _numCpuThreads.Anchor = AnchorStyles.Left;
        cpuGrid.Controls.Add(_numCpuThreads, 1, 3);
        cpuGrid.Controls.Add(cpuHint, 1, 4);
        cpuGroup.Controls.Add(cpuGrid);

        Controls.Add(voiceGroup);
        Controls.Add(serverGroup);
        Controls.Add(cpuGroup);
        Controls.Add(serverGrid);
        Controls.Add(okCancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private static void AddGridRow(TableLayoutPanel grid, int row, string label, Control control)
    {
        grid.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 8, 3, 3),
        }, 0, row);
        control.Margin = new Padding(3, 5, 3, 3);
        control.Anchor = AnchorStyles.Left;
        grid.Controls.Add(control, 1, row);
    }

    private void LoadValues()
    {
        _numTcpPort.Value = Math.Clamp(_settings.TcpPort, (int)_numTcpPort.Minimum, (int)_numTcpPort.Maximum);
        _numHttpPort.Value = Math.Clamp(_settings.HttpPort, (int)_numHttpPort.Minimum, (int)_numHttpPort.Maximum);
        _txtQualityUrl.Text = _settings.QualityServerUrl;
        _txtFastUrl.Text = _settings.FastServerUrl;
        _txtCpuUrl.Text = _settings.CpuServerUrl;
        _rbModeCpu.Checked = _settings.UseCpuMode;
        _rbModeQuality.Checked = !_settings.UseFastMode && !_settings.UseCpuMode;
        _rbModeFast.Checked = _settings.UseFastMode && !_settings.UseCpuMode;
        _numSpeed.Value = Math.Clamp(_settings.DefaultSpeed, (int)_numSpeed.Minimum, (int)_numSpeed.Maximum);
        _numVolume.Value = Math.Clamp(_settings.DefaultVolume, (int)_numVolume.Minimum, (int)_numVolume.Maximum);
        _chkManageServer.Checked = _settings.ManageTtsServer;
        _chkStopOnExit.Checked = _settings.StopServerOnExit;
        _chkStopForeign.Checked = _settings.StopForeignServerOnSwitch;
        _chkCloseButtonExits.Checked = _settings.CloseButtonExits;
        _chkRemoteVoiceUseUi.Checked = _settings.IgnoreRemoteVoiceParam;
        _chkRemoteSpeed.Checked = _settings.IgnoreRemoteSpeed;
        _chkRemoteVolume.Checked = _settings.IgnoreRemoteVolume;
        _chkSaveWav.Checked = _settings.SaveWavReads;
        _chkStretchSpeed.Checked = _settings.StretchSpeedOnClient;
        _txtServerDir.Text = _settings.ServerDir;
        _cmbCpuBackend.SelectedIndex = _settings.CpuBackend == "pytorch" ? 1 : 0;
        _cmbCpuModel.SelectedIndex = _settings.CpuWorkerModel switch { "v5" => 1, "pdd4" => 2, _ => 0 };
        _cmbCpuPrecision.SelectedIndex = _settings.CpuWorkerPrecision == "int8" ? 1 : 0;
        _cmbCpuModel.Enabled = _cmbCpuBackend.SelectedIndex == 0;
        _cmbCpuPrecision.Enabled = _cmbCpuBackend.SelectedIndex == 0;
        _numCpuThreads.Value = Math.Clamp(_settings.CpuWorkerThreads, (int)_numCpuThreads.Minimum, (int)_numCpuThreads.Maximum);
        _numCpuThreads.Enabled = _cmbCpuBackend.SelectedIndex == 0;
        ReloadVoiceList();
    }

    private void ReloadVoiceList(int selectIndex = -1)
    {
        _lstVoices.Items.Clear();
        foreach (var v in _settings.Voices)
        {
            var idText = string.IsNullOrEmpty(v.VoiceId) || v.VoiceId.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? "声デザイン"
                : v.VoiceId;
            var seedText = v.Seed is long s ? $" / seed={s}" : "";
            _lstVoices.Items.Add($"{v.Name}  [{idText}{seedText}]");
        }
        if (selectIndex >= 0 && selectIndex < _lstVoices.Items.Count)
            _lstVoices.SelectedIndex = selectIndex;
    }

    private void AddVoice()
    {
        var p = new VoiceProfile();
        using var ed = new VoiceProfileEditor(_settings, _engine, p, AppLog.Write);
        if (ed.ShowDialog(this) == DialogResult.OK)
        {
            _settings.Voices.Add(p);
            ReloadVoiceList(_settings.Voices.Count - 1);
            AppLog.Write($"声色を追加: {p.Name}");
        }
    }

    private void EditVoice()
    {
        if (_editingIndex < 0 || _editingIndex >= _settings.Voices.Count)
        {
            MessageBox.Show(this, "編集する声色を選択してください。", "設定", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var v = _settings.Voices[_editingIndex];
        using var ed = new VoiceProfileEditor(_settings, _engine, v, AppLog.Write);
        if (ed.ShowDialog(this) == DialogResult.OK)
        {
            ReloadVoiceList(_editingIndex);
            AppLog.Write($"声色を更新: {v.Name}");
        }
    }

    private void DeleteVoice()
    {
        if (_editingIndex < 0 || _editingIndex >= _settings.Voices.Count)
        {
            MessageBox.Show(this, "削除する声色を選択してください。", "設定", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var v = _settings.Voices[_editingIndex];
        var hasFile = !string.IsNullOrEmpty(v.VoiceId) && !v.VoiceId.Equals("none", StringComparison.OrdinalIgnoreCase);
        if (hasFile && VoiceFileStore.TryGetVoicesDir(_settings, out var vdir, out _))
        {
            var r = MessageBox.Show(this,
                $"声色「{v.Name}」はサーバーにサンプル音声を登録済みです。\n\n" +
                "［はい］= 声色と登録音声を両方削除\n" +
                "［いいえ］= 声色のみ削除（音声ファイルは残る）\n" +
                "［キャンセル］= 中止",
                "声色の削除", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.Yes)
            {
                VoiceFileStore.DeleteRegisteredFiles(vdir, v.VoiceId);
                AppLog.Write($"登録音声を削除: {v.VoiceId}");
            }
        }
        else
        {
            if (MessageBox.Show(this, $"声色「{v.Name}」を削除しますか？", "設定",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
        }
        _settings.Voices.RemoveAt(_editingIndex);
        _editingIndex = -1;
        ReloadVoiceList();
        AppLog.Write($"声色を削除: {v.Name}");
    }

    private void ApplyValues()
    {
        _settings.TcpPort = (int)_numTcpPort.Value;
        _settings.HttpPort = (int)_numHttpPort.Value;
        _settings.QualityServerUrl = _txtQualityUrl.Text.Trim();
        _settings.FastServerUrl = _txtFastUrl.Text.Trim();
        _settings.CpuServerUrl = _txtCpuUrl.Text.Trim();
        _settings.UseCpuMode = _rbModeCpu.Checked;
        _settings.UseFastMode = _rbModeFast.Checked;
        _settings.DefaultSpeed = (int)_numSpeed.Value;
        _settings.DefaultVolume = (int)_numVolume.Value;
        _settings.ManageTtsServer = _chkManageServer.Checked;
        _settings.StopServerOnExit = _chkStopOnExit.Checked;
        _settings.StopForeignServerOnSwitch = _chkStopForeign.Checked;
        _settings.CloseButtonExits = _chkCloseButtonExits.Checked;
        _settings.IgnoreRemoteVoiceParam = _chkRemoteVoiceUseUi.Checked;
        _settings.IgnoreRemoteSpeed = _chkRemoteSpeed.Checked;
        _settings.IgnoreRemoteVolume = _chkRemoteVolume.Checked;
        _settings.SaveWavReads = _chkSaveWav.Checked;
        _settings.StretchSpeedOnClient = _chkStretchSpeed.Checked;
        _settings.ServerDir = _txtServerDir.Text.Trim();
        _settings.CpuBackend = _cmbCpuBackend.SelectedIndex == 1 ? "pytorch" : "worker";
        _settings.CpuWorkerModel = _cmbCpuModel.SelectedIndex switch { 1 => "v5", 2 => "pdd4", _ => "mf" };
        _settings.CpuWorkerPrecision = _cmbCpuPrecision.SelectedIndex == 1 ? "int8" : "f32";
        _settings.CpuWorkerThreads = (int)_numCpuThreads.Value;
        _settings.Save();
    }
}