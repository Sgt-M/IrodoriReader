namespace IrodoriReader;

/// <summary>
/// 発音辞書管理ダイアログ（表記 → 読み）。
/// 変更は操作ごとに dictionary.json へ即時保存され、後続の読み上げに即反映される（［保存］ボタン不要）。
/// </summary>
public class DictionaryForm : Form
{
    private readonly ListBox _lst = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _txtSurface = new() { Dock = DockStyle.Fill };
    private readonly TextBox _txtYomi = new() { Dock = DockStyle.Fill };
    private List<DictionaryEntry> _current = new();

    public DictionaryForm()
    {
        Text = "発音辞書 — 表記 → 読み";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(580, 470);
        Font = new Font("Meiryo UI", 9F);
        BuildUi();
        Reload();
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Padding = new Padding(8),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

        // ── 登録一覧 ──
        var listGroup = new GroupBox
        {
            Text = "登録済みエントリ（選択またはダブルクリックで編集欄に読み込み）",
            Dock = DockStyle.Fill,
            Padding = new Padding(6),
        };
        _lst.SelectedIndexChanged += (_, _) => LoadSelectedToFields();
        listGroup.Controls.Add(_lst);
        root.Controls.Add(listGroup, 0, 0);

        // ── 追加／編集 ──
        var editGroup = new GroupBox { Text = "追加 / 編集", Dock = DockStyle.Fill };
        var editGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
            Padding = new Padding(6, 2, 6, 2),
        };
        editGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var h in new[] { 22, 30, 22, 30, 34, 34, 34, 100 })
            editGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, h));

        editGrid.Controls.Add(MakeLabel("表記"), 0, 0);
        editGrid.Controls.Add(_txtSurface, 0, 1);
        editGrid.Controls.Add(MakeLabel("読み"), 0, 2);
        editGrid.Controls.Add(_txtYomi, 0, 3);

        var btnAdd = new Button { Text = "追加 (&A)", Dock = DockStyle.Fill, Height = 28 };
        var btnUpdate = new Button { Text = "更新 (&U)", Dock = DockStyle.Fill, Height = 28 };
        var btnClear = new Button { Text = "入力欄をクリア", Dock = DockStyle.Fill, Height = 28 };
        btnAdd.Click += (_, _) => AddEntry();
        btnUpdate.Click += (_, _) => UpdateEntry();
        btnClear.Click += (_, _) => { _txtSurface.Clear(); _txtYomi.Clear(); _lst.SelectedIndex = -1; };
        editGrid.Controls.Add(btnAdd, 0, 4);
        editGrid.Controls.Add(btnUpdate, 0, 5);
        editGrid.Controls.Add(btnClear, 0, 6);

        var hint = new Label
        {
            Text = "・部分一致で置換されます\n・長いエントリを優先\n  （「東京」「東京都」なら\n   「東京都」にマッチ）\n・ASCIIは大小区別なし\n・読みは通常カナで指定\n  例: ASCII → アスキー",
            Dock = DockStyle.Fill,
            Font = new Font("Meiryo UI", 8F),
            ForeColor = Color.DimGray,
            Margin = new Padding(3, 6, 3, 3),
        };
        editGrid.Controls.Add(hint, 0, 7);
        editGroup.Controls.Add(editGrid);
        root.Controls.Add(editGroup, 1, 0);

        // ── 下部ボタン ──
        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
        };
        var btnClose = new Button { Text = "閉じる (&C)", Width = 90, Height = 30 };
        var btnExport = new Button { Text = "CSVエクスポート...", Width = 130, Height = 30 };
        var btnImport = new Button { Text = "CSVインポート...", Width = 130, Height = 30 };
        var btnDelete = new Button { Text = "選択を削除", Width = 100, Height = 30 };
        btnClose.Click += (_, _) => Close();
        btnExport.Click += (_, _) => ExportCsv();
        btnImport.Click += (_, _) => ImportCsv();
        btnDelete.Click += (_, _) => DeleteEntry();
        bottom.Controls.Add(btnClose);
        bottom.Controls.Add(btnExport);
        bottom.Controls.Add(btnImport);
        bottom.Controls.Add(btnDelete);
        root.Controls.Add(bottom, 0, 1);
        root.SetColumnSpan(bottom, 2);

        Controls.Add(root);
        AcceptButton = btnClose;
    }

    private static Label MakeLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 6, 3, 2),
    };

    private void Reload()
    {
        _current = PronunciationDictionary.Entries;
        _lst.Items.Clear();
        foreach (var e in _current)
            _lst.Items.Add($"{e.Surface} → {e.Yomi}");
        _lst.SelectedIndex = -1;
    }

    private void LoadSelectedToFields()
    {
        if (_lst.SelectedIndex >= 0 && _lst.SelectedIndex < _current.Count)
        {
            _txtSurface.Text = _current[_lst.SelectedIndex].Surface;
            _txtYomi.Text = _current[_lst.SelectedIndex].Yomi;
        }
    }

    private void AddEntry()
    {
        var s = _txtSurface.Text.Trim();
        var y = _txtYomi.Text.Trim();
        if (s.Length == 0 || y.Length == 0)
        {
            MessageBox.Show(this, "表記と読みを入力してください。", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!PronunciationDictionary.Add(s, y))
        {
            MessageBox.Show(this,
                $"「{s}」は既に登録されています。\n一覧で選択して［更新］を使ってください。",
                "発音辞書", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Reload();
        _txtSurface.Clear();
        _txtYomi.Clear();
    }

    private void UpdateEntry()
    {
        if (_lst.SelectedIndex < 0 || _lst.SelectedIndex >= _current.Count)
        {
            MessageBox.Show(this, "更新するエントリを一覧から選択してください。", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var old = _current[_lst.SelectedIndex].Surface;
        var s = _txtSurface.Text.Trim();
        var y = _txtYomi.Text.Trim();
        if (s.Length == 0 || y.Length == 0)
        {
            MessageBox.Show(this, "表記と読みを入力してください。", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!PronunciationDictionary.Update(old, s, y))
        {
            MessageBox.Show(this,
                "更新に失敗しました（空または 他のエントリと重複した表記）。",
                "発音辞書", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Reload();
    }

    private void DeleteEntry()
    {
        if (_lst.SelectedIndex < 0 || _lst.SelectedIndex >= _current.Count)
        {
            MessageBox.Show(this, "削除するエントリを一覧から選択してください。", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        PronunciationDictionary.Remove(_current[_lst.SelectedIndex].Surface);
        Reload();
    }

    private void ImportCsv()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "発音辞書 CSVインポート",
            Filter = "CSVファイル|*.csv|すべてのファイル|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var n = PronunciationDictionary.ImportCsv(dlg.FileName);
            MessageBox.Show(this,
                $"{n} 件を追加しました。\n（重複した表記・不正な行はスキップされました）\n\n形式: 1行に「表記,読み」（UTF-8）",
                "発音辞書", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Reload();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"インポートに失敗しました:\n{e.Message}", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportCsv()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "発音辞書 CSVエクスポート",
            Filter = "CSVファイル|*.csv",
            FileName = "dictionary.csv",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var n = PronunciationDictionary.ExportCsv(dlg.FileName);
            MessageBox.Show(this, $"{n} 件をエクスポートしました:\n{dlg.FileName}", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"エクスポートに失敗しました:\n{e.Message}", "発音辞書",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}