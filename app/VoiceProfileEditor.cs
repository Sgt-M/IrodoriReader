namespace IrodoriReader;

/// <summary>
/// 声色プロファイルの詳細編集ダイアログ。
/// 名前・Voice/Style caption・固定シード・サンプル音声（サーバー voices/ への登録）・プレビューに対応する。
/// ［OK］で値をプロファイルに書き戻す。サンプル音声の登録も［OK］押下まで確定しない
/// （［キャンセル］ならファイルはコピーされない）。
/// </summary>
public class VoiceProfileEditor : Form
{
    private readonly AppSettings _settings;
    private readonly SpeechEngine? _engine;
    private readonly VoiceProfile _profile;
    private readonly Action<string> _log;
    private readonly string _originalVoiceId;

    private TextBox _txtName = null!;
    private TextBox _txtVoiceCaption = null!;
    private TextBox _txtStyleCaption = null!;
    private CheckBox _chkSeed = null!;
    private NumericUpDown _numSeed = null!;
    private TextBox _txtVoiceId = null!;
    private Label _lblRefStatus = null!;
    private Label _lblConflict = null!;
    private TextBox _txtPreview = null!;
    private Button _btnPreview = null!;

    /// <summary>［OK］で登録する保留中のサンプル音声（未確定）。</summary>
    private string? _pendingSourceFile;

    public VoiceProfileEditor(AppSettings settings, SpeechEngine? engine, VoiceProfile profile, Action<string> log)
    {
        _settings = settings;
        _engine = engine;
        _profile = profile;
        _log = log;
        _originalVoiceId = profile.VoiceId;
        Text = "声色プロファイル — 詳細設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(640, 712);
        Font = new Font("Meiryo UI", 9F);
        BuildUi();
        LoadProfile();
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(10, 8, 10, 8),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // 行高さ: 基本240 / シード88 / サンプル216 / プレビュー88 / 余白(Percent) / ボタン52。
        // 注意: 全行をAbsoluteにすると合計がクライアント高を超え、ボタン行がクリップされる（実体験済み）。
        // 基本情報の行はGroupBoxのタイトル代+TextBox余裕込みで240（216だとStyle captionが切れた実測あり）。
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 240));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 216));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

        root.Controls.Add(BuildBasicGroup(), 0, 0);
        root.Controls.Add(BuildSeedGroup(), 0, 1);
        root.Controls.Add(BuildSampleGroup(), 0, 2);
        root.Controls.Add(BuildPreviewGroup(), 0, 3);

        // ── OK / キャンセル ──
        var okCancel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
        };
        var ok = new Button { Text = "OK (&O)", Width = 96, Height = 30 };
        var cancel = new Button { Text = "キャンセル", Width = 96, Height = 30 };
        ok.Click += (_, _) => OkClicked();
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        okCancel.Controls.Add(ok);
        okCancel.Controls.Add(cancel);
        root.Controls.Add(okCancel, 0, 5);
        AcceptButton = ok;
        CancelButton = cancel;

        Controls.Add(root);
    }

    private GroupBox BuildBasicGroup()
    {
        var group = new GroupBox { Text = "基本情報", Dock = DockStyle.Fill };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 5,
            Padding = new Padding(6, 4, 6, 4),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var h in new[] { 30, 26, 58, 26, 58 })
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, h));

        _txtName = new TextBox { Dock = DockStyle.Fill };
        _txtVoiceCaption = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };
        _txtStyleCaption = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };

        grid.Controls.Add(MakeLabel("名前"), 0, 0);
        grid.Controls.Add(_txtName, 1, 0);
        // caption ラベルは2列-span で全幅表示（ TextBox も全幅: 列0 + span 2 でラベル直下に正対配置）
        var lblVoiceCaption = MakeLabel("Voice caption（話者の説明）");
        grid.SetColumnSpan(lblVoiceCaption, 2);
        grid.Controls.Add(lblVoiceCaption, 0, 1);
        grid.Controls.Add(_txtVoiceCaption, 0, 2);
        grid.SetColumnSpan(_txtVoiceCaption, 2);
        _txtVoiceCaption.Margin = new Padding(3, 0, 3, 3);
        var lblStyleCaption = MakeLabel("Style caption（話し方の説明）");
        grid.SetColumnSpan(lblStyleCaption, 2);
        grid.Controls.Add(lblStyleCaption, 0, 3);
        grid.Controls.Add(_txtStyleCaption, 0, 4);
        grid.SetColumnSpan(_txtStyleCaption, 2);
        _txtStyleCaption.Margin = new Padding(3, 0, 3, 3);
        group.Controls.Add(grid);
        return group;
    }

    private GroupBox BuildSeedGroup()
    {
        var group = new GroupBox { Text = "シード（再現性）", Dock = DockStyle.Fill };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(6, 2, 6, 2),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));

        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        _chkSeed = new CheckBox { Text = "固定シードを使う", AutoSize = true };
        _numSeed = new NumericUpDown
        {
            Minimum = 0,
            Maximum = long.MaxValue,
            ThousandsSeparator = false,
            Width = 170,
            Enabled = false,
        };
        _chkSeed.CheckedChanged += (_, _) => _numSeed.Enabled = _chkSeed.Checked;
        row.Controls.Add(_chkSeed);
        row.Controls.Add(_numSeed);
        grid.Controls.Add(row, 0, 0);

        var hint = MakeHint("オフ = 毎回ランダムなシード。使用されたシードは読み上げログ（seed=…）に記録されるので、気に入った声を再現できます。");
        grid.Controls.Add(hint, 0, 1);
        group.Controls.Add(grid);
        return group;
    }

    private GroupBox BuildSampleGroup()
    {
        var group = new GroupBox { Text = "サンプル音声（voice クローン用参照音声）", Dock = DockStyle.Fill };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(6, 2, 6, 2),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var h in new[] { 56, 30, 38, 60 })
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, h));

        _lblRefStatus = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = Color.DimGray,
            Margin = new Padding(3, 4, 3, 0),
        };
        _lblConflict = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = Color.DarkOrange,
            Font = new Font("Meiryo UI", 8.25F),
            Visible = false,
            Text = "⚠ Voice caption と参照音声は高品質モードで併用不可。参照音声を優先します（captionは自動除外）",
        };
        var statusPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        statusPanel.Controls.Add(_lblRefStatus, 0, 0);
        statusPanel.Controls.Add(_lblConflict, 0, 1);
        grid.Controls.Add(statusPanel, 0, 0);

        var idRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
        };
        idRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        idRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        idRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _txtVoiceId = new TextBox { Dock = DockStyle.Fill };
        _txtVoiceId.TextChanged += (_, _) => UpdateRefStatus();
        _txtVoiceCaption.TextChanged += (_, _) => UpdateRefStatus();
        idRow.Controls.Add(MakeLabel("Voice ID"), 0, 0);
        idRow.Controls.Add(_txtVoiceId, 1, 0);
        idRow.Controls.Add(MakeHint("英数字と _ - のみ（参照音声のファイル名になる）"), 2, 0);
        grid.Controls.Add(idRow, 0, 1);

        var btnRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var btnBrowse = new Button { Text = "サンプル音声を選択...", Width = 170, Height = 28 };
        var btnDeleteReg = new Button { Text = "登録を削除", Width = 110, Height = 28 };
        btnBrowse.Click += (_, _) => BrowseSample();
        btnDeleteReg.Click += (_, _) => DeleteRegistered();
        btnRow.Controls.Add(btnBrowse);
        btnRow.Controls.Add(btnDeleteReg);
        grid.Controls.Add(btnRow, 0, 2);

        var hint = MakeHint("対応: wav / flac / mp3 / m4a / ogg / opus / aac / webm。30秒以上のクリーンな音声が推奨されます。\nファイルはサーバーの voices/ フォルダにコピーされ、サーバーの再起動なしで即反映されます。");
        hint.Margin = new Padding(3, 2, 3, 0);
        grid.Controls.Add(hint, 0, 3);

        group.Controls.Add(grid);
        return group;
    }

    private GroupBox BuildPreviewGroup()
    {
        var group = new GroupBox { Text = "プレビュー（現在の編集内容で読み上げ）", Dock = DockStyle.Fill };
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(6, 4, 6, 4),
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

        _txtPreview = new TextBox { Dock = DockStyle.Fill, Multiline = true };
        _txtPreview.Text = "声色のプレビューです。この設定の声で読み上げます。";
        _btnPreview = new Button { Text = "▶ 試聴", Width = 110, Height = 30, Dock = DockStyle.Right };
        _btnPreview.Click += (_, _) => PreviewClicked();
        if (_engine == null)
        {
            _btnPreview.Enabled = false;
            _btnPreview.Text = "試聴不可";
        }
        panel.Controls.Add(_txtPreview, 0, 0);
        panel.Controls.Add(_btnPreview, 1, 0);
        group.Controls.Add(panel);
        return group;
    }

    private static Label MakeLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 6, 3, 3),
    };

    private static Label MakeHint(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 4, 3, 0),
        Font = new Font("Meiryo UI", 8F),
        ForeColor = Color.DimGray,
    };

    private void LoadProfile()
    {
        _txtName.Text = _profile.Name;
        _txtVoiceCaption.Text = _profile.VoiceCaption;
        _txtStyleCaption.Text = _profile.StyleCaption;
        _txtVoiceId.Text = _profile.VoiceId;
        if (_profile.Seed is long seed)
        {
            _chkSeed.Checked = true;
            _numSeed.Value = Math.Clamp((decimal)seed, _numSeed.Minimum, _numSeed.Maximum);
        }
        UpdateRefStatus();
    }

    /// <summary>文字列が数字のみか判定（「くぎゅ2」→「2」のような無意味IDの除外用）。</summary>
    private static bool IsDigitsOnly(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);

    /// <summary>
    /// サンプル音声登録の Voice ID 自動提案。
    /// 既存の有効IDはそのまま採用するが、「none」と数字のみの結果は採用対象外
    /// （数字のみは「くぎゅ2」→「2」バグの残骸）。名前由来の結果が空または
    /// 数字のみ（日本語除去で残骸）ならタイムスタンプIDへフォールバックする。
    /// </summary>
    private static string SuggestVoiceId(string currentId, string profileName)
    {
        if (currentId.Length > 0
            && VoiceFileStore.IsValidVoiceId(currentId)
            && !currentId.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !IsDigitsOnly(currentId))
            return currentId;
        var s = VoiceFileStore.SanitizeVoiceId(profileName);
        if (s.Length == 0 || IsDigitsOnly(s))
            s = "voice" + DateTime.Now.ToString("yyyyMMddHHmmss");
        return s;
    }

    /// <summary>IDから拡張子を取り除く（「くぎゅ.wav」→「くぎゅ」など）。文字は加工しない。</summary>
    private static string NormalizeVoiceId(string raw)
    {
        var t = raw.Trim();
        var ext = Path.GetExtension(t).ToLowerInvariant();
        if (VoiceFileStore.AllowedExtensions.Contains(ext))
            t = Path.GetFileNameWithoutExtension(t);
        return t.Trim();
    }

    private bool IsNoneId(string id) =>
        id.Length == 0 || id.Equals("none", StringComparison.OrdinalIgnoreCase);

    private bool HasRegisteredFile(string voiceId)
    {
        if (IsNoneId(voiceId)) return false;
        return VoiceFileStore.TryGetVoicesDir(_settings, out var dir, out _)
            && VoiceFileStore.FindRegisteredFile(dir, voiceId) != null;
    }

    private void UpdateRefStatus()
    {
        var id = NormalizeVoiceId(_txtVoiceId.Text);
        // 参照音声とVoice captionの併用は高品質モードでサーバーが400拒否 → 警告表示（合成時は参照音声優先で自動除外）
        _lblConflict.Visible = !IsNoneId(id) && !string.IsNullOrWhiteSpace(_txtVoiceCaption.Text);
        if (_pendingSourceFile != null)
        {
            _lblRefStatus.ForeColor = Color.DimGray;
            _lblRefStatus.Text = $"選択中（未登録）: {Path.GetFileName(_pendingSourceFile)}　—［OK］でサーバーの voices/ に登録します";
            return;
        }
        if (IsNoneId(id))
        {
            _lblRefStatus.ForeColor = Color.DimGray;
            _lblRefStatus.Text = "参照音声なし（Voice caption での声デザイン、または無条件で話者指定なし）";
            return;
        }
        string? registered = null;
        if (VoiceFileStore.TryGetVoicesDir(_settings, out var dir, out _))
            registered = VoiceFileStore.FindRegisteredFile(dir, id);
        if (registered != null)
        {
            var size = new FileInfo(registered).Length;
            _lblRefStatus.ForeColor = Color.ForestGreen;
            _lblRefStatus.Text = $"登録済み: {Path.GetFileName(registered)}（{size / 1024.0 / 1024.0:F1} MB）";
        }
        else
        {
            _lblRefStatus.ForeColor = Color.Firebrick;
            _lblRefStatus.Text = $"未登録: Voice ID「{id}」に一致するファイルがサーバーの voices/ にありません（合成エラーになります）";
        }
    }

    private void BrowseSample()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "サンプル音声（参照音声）を選択",
            Filter = "音声ファイル|*.wav;*.flac;*.mp3;*.m4a;*.ogg;*.opus;*.aac;*.webm|すべてのファイル|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = dlg.FileName;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!VoiceFileStore.AllowedExtensions.Contains(ext))
        {
            MessageBox.Show(this,
                $"未対応の拡張子です: {ext}\n対応: {string.Join(", ", VoiceFileStore.AllowedExtensions)}",
                "声色プロファイル", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _pendingSourceFile = path;

        // Voice ID を自動提案: 既存の有効ID → 名前由来 → タイムスタンプ
        // 数字のみの結果（「くぎゅ2」→「2」など）は不採用でタイムスタンプへフォールバック
        // （全部「2.wav」登録＋プロファイル間の上書き競合バグへの対策）
        var current = NormalizeVoiceId(_txtVoiceId.Text);
        _txtVoiceId.Text = SuggestVoiceId(current, _txtName.Text);
        UpdateRefStatus();
    }

    private void DeleteRegistered()
    {
        var id = NormalizeVoiceId(_txtVoiceId.Text);
        if (IsNoneId(id))
        {
            MessageBox.Show(this, "登録されたサンプル音声はありません。", "声色プロファイル",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!VoiceFileStore.TryGetVoicesDir(_settings, out var dir, out var err))
        {
            MessageBox.Show(this, err, "声色プロファイル", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var file = VoiceFileStore.FindRegisteredFile(dir, id);
        if (file == null)
        {
            MessageBox.Show(this, $"Voice ID「{id}」の登録済みファイルが見つかりません。", "声色プロファイル",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this,
                $"サーバーから登録音声を削除しますか？\n{file}",
                "声色プロファイル", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        VoiceFileStore.DeleteRegisteredFiles(dir, id);
        _pendingSourceFile = null;
        _txtVoiceId.Text = "none";
        UpdateRefStatus();
        _log($"参照音声を削除: {id}");
    }

    private void PreviewClicked()
    {
        if (_engine == null) return;
        var text = _txtPreview.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "プレビューするテキストを入力してください。", "声色プロファイル",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var id = NormalizeVoiceId(_txtVoiceId.Text);
        var snapshot = new VoiceProfile
        {
            Name = _txtName.Text.Trim(),
            VoiceId = IsNoneId(id) ? "none" : id,
            VoiceCaption = _txtVoiceCaption.Text.Trim(),
            StyleCaption = _txtStyleCaption.Text.Trim(),
            Seed = _chkSeed.Checked ? (long)_numSeed.Value : null,
        };
        _engine.Enqueue(new TalkItem
        {
            Text = text,
            Speed = -1,
            Pitch = -1,
            Volume = -1,
            VoiceIndex = 0,
            Source = "プレビュー",
            DirectProfile = snapshot,
        });
        _log($"プレビュー読み上げ: 「{text}」（声色: {snapshot.Name}）");
    }

    private void OkClicked()
    {
        var name = _txtName.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "名前を入力してください。", "声色プロファイル",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var id = NormalizeVoiceId(_txtVoiceId.Text);
        var idChanged = !string.Equals(id, NormalizeVoiceId(_originalVoiceId), StringComparison.Ordinal);

        if (_pendingSourceFile != null)
        {
            // 登録する場合のみ Voice ID の形式を厳格にチェック（サーバーAPIの規則と揃える）
            if (IsNoneId(id) || !VoiceFileStore.IsValidVoiceId(id))
            {
                MessageBox.Show(this,
                    $"サンプル音声を登録するには、Voice ID に英数字・_・- のみ使ってください（現在: \"{_txtVoiceId.Text.Trim()}\"）。",
                    "声色プロファイル", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        else if (idChanged && HasRegisteredFile(NormalizeVoiceId(_originalVoiceId)))
        {
            if (MessageBox.Show(this,
                    $"Voice ID を変更すると、現在登録済みのサンプル音声（{_originalVoiceId}）は使われなくなります。よろしいですか？",
                    "声色プロファイル", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
        }

        // 値を書き戻す
        _profile.Name = name;
        _profile.VoiceId = IsNoneId(id) ? "none" : id;
        _profile.VoiceCaption = _txtVoiceCaption.Text.Trim();
        _profile.StyleCaption = _txtStyleCaption.Text.Trim();
        _profile.Seed = _chkSeed.Checked ? (long)_numSeed.Value : null;

        if (_pendingSourceFile != null)
        {
            // 競合警告: 別の声色プロファイルが既に同じ Voice ID を使っている場合、
            // 登録すると共有の参照音声の上書きでそちらの声も差し替わる
            var other = _settings.Voices.FirstOrDefault(p =>
                !ReferenceEquals(p, _profile)
                && string.Equals(p.VoiceId, id, StringComparison.OrdinalIgnoreCase));
            if (other != null &&
                MessageBox.Show(this,
                    $"声色「{other.Name}」が既に Voice ID「{id}」を使用しています。\n" +
                    $"登録すると参照音声が差し替わり、そちらの声色もこの声で読み上げられるようになります。よろしいですか？",
                    "声色プロファイル", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            try
            {
                var dest = VoiceFileStore.RegisterFile(_settings, _pendingSourceFile, id);
                _profile.RefSourcePath = _pendingSourceFile;
                _log($"サンプル音声を登録: {Path.GetFileName(dest)} ← {_pendingSourceFile}");
            }
            catch (Exception e)
            {
                MessageBox.Show(this,
                    $"サンプル音声の登録に失敗しました:\n{e.Message}",
                    "声色プロファイル", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return; // 閉じずに再試行できるようにする
            }
        }
        else if (IsNoneId(id))
        {
            _profile.RefSourcePath = "";
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}