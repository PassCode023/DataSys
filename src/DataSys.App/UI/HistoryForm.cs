using DataSys.Core.History;
using DataSys.Core.Logging;
using HistoryVersion = DataSys.Core.History.HistoryStore.HistoryVersion;

namespace DataSys.App.UI;

/// <summary>
/// 历史版本窗体（v1.9）：浏览某任务历史库里的全部旧版（镜像相对路径分组、时间倒序），
/// 支持还原、另存为与打开所在文件夹。还原（单个版本 / 文件夹到时间点）都交给同步通道串行执行：
/// 当前内容先存档、把选定版本同时写回本地与远程两端、时间戳取归档时刻——两端内容与修改时间一致，
/// 下一轮同步判定「两端已一致」，不会被当成变更重传或产生冲突副本。
/// </summary>
public sealed class HistoryForm : Form
{
    private readonly ListBox _files = new()
    {
        Dock = DockStyle.Fill,
        IntegralHeight = false,
    };
    private readonly ListView _versions = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = true,
    };
    private readonly Button _btnOpen = new() { Text = "打开所在文件夹", AutoSize = true, Enabled = false };
    private readonly Button _btnRestore = new() { Text = "还原此版本", AutoSize = true, Enabled = false };
    private readonly Button _btnSaveAs = new() { Text = "另存为…", AutoSize = true, Enabled = false };
    private readonly Button _btnClose = new() { Text = "关闭", AutoSize = true };
    // v2.0.3：可编辑下拉框，自动列出历史库里出现过的文件夹（含各级父目录）；仍可手输
    private readonly ComboBox _folderBox = new()
    {
        Width = 190,
        DropDownStyle = ComboBoxStyle.DropDown,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend,
        AutoCompleteSource = AutoCompleteSource.ListItems,
    };
    private readonly DateTimePicker _asOfPicker = new()
    {
        Format = DateTimePickerFormat.Custom,
        CustomFormat = "yyyy-MM-dd HH:mm:ss",
        ShowUpDown = true,
        Width = 170,
    };
    // 宽度经过实测（96 DPI，Microsoft YaHei UI 9pt）：标签 150 + 输入框 190 + 时间标签 66 + 时间选择器 170 +
    // 按钮 111，连同边距一行右缘到 730px，默认窗宽下可用 750px（余量 20px，由测试锁定）；
    // 最小窗宽下（可用 674px）按钮换到第二行。输入框取 220 时一行 760px——默认宽度下也会换行
    private readonly Button _btnRestoreFolder = new() { Text = "还原到该时间点…", AutoSize = true };
    private readonly string _localRoot;
    private readonly string _remoteRoot;
    /// <summary>「文件夹还原到时间点」的触发入口（v2.0.0 S2-c）；null = 无入口（门禁空窗），还原条整行隐藏。</summary>
    private readonly Func<string, DateTime, bool>? _restoreTrigger;
    /// <summary>「还原此版本」的触发入口（v2.0.1：下沉到同步通道串行执行）；null = 无入口，按钮禁用。</summary>
    private readonly Func<HistoryVersion, bool>? _restoreVersionTrigger;
    /// <summary>还原是否排队中/执行中（v2.0.3：还原条按钮据此变成「取消还原」）。</summary>
    private readonly Func<bool>? _restoreInProgress;
    /// <summary>取消排队中/执行中的还原（v2.0.3）。</summary>
    private readonly Func<bool>? _cancelRestoreTrigger;
    private readonly ISyncLogger? _log;   // v2.1 B4：错误弹窗编号写入引擎日志
    private readonly System.Windows.Forms.Timer _restoreStateTimer = new() { Interval = 500 };
    private HistoryStore _store = null!;

    private List<HistoryVersion> _all = [];

    /// <summary>测试访问：文件清单与版本列表（ui-serial 测试断言绑定内容）。</summary>
    internal ListBox FileList => _files;
    internal ListView VersionList => _versions;

    /// <summary>测试访问：选中文件并刷新版本列表。离屏窗体无句柄时 SelectedIndexChanged 不触发，
    /// 显式调用与事件同一入口的刷新。</summary>
    internal void SelectFile(int index)
    {
        _files.SelectedIndex = index;
        RefreshVersions();
    }

    /// <summary>测试访问：「还原此版本」按钮的可用状态（未选中版本、或没有触发入口时必须禁用）。</summary>
    internal bool CanRestoreSelected => _btnRestore.Enabled;

    /// <summary>测试访问：「另存为…」按钮的可用状态（v2.0.0 S2-d，未选中版本时必须禁用）。</summary>
    internal bool SaveAsEnabled => _btnSaveAs.Enabled;

    /// <summary>测试访问：文件夹时间点还原条（v2.0.0 S2-c；无触发入口时整条隐藏）。</summary>
    internal bool RestoreStripVisible => _btnRestoreFolder.Visible;
    internal Button RestoreFolderButton => _btnRestoreFolder;
    internal ComboBox FolderBox => _folderBox;

    /// <summary>测试访问：离屏窗体句柄已建时 SelectedIndexChanged 会触发刷新，但为确定性起见
    /// 提供与事件同一入口的显式刷新。</summary>
    internal void RefreshVersionsForTest() => RefreshVersions();

    /// <summary>门禁/设计时用：空窗体。</summary>
    public HistoryForm()
        : this("", Path.Combine(Path.GetTempPath(), "datasync-history-gate"), "", "")
    {
    }

    public HistoryForm(string taskName, string historyRoot, string localRoot, string remoteRoot,
        Func<string, DateTime, bool>? restoreTrigger = null,
        Func<HistoryVersion, bool>? restoreVersionTrigger = null,
        Func<bool>? restoreInProgress = null,
        Func<bool>? cancelRestoreTrigger = null,
        ISyncLogger? log = null)
    {
        _localRoot = localRoot;
        _remoteRoot = remoteRoot;
        _restoreTrigger = restoreTrigger;
        _restoreVersionTrigger = restoreVersionTrigger;
        _restoreInProgress = restoreInProgress;
        _cancelRestoreTrigger = cancelRestoreTrigger;
        _log = log;

        Text = string.IsNullOrEmpty(taskName) ? "找回旧文件" : $"找回旧文件：{taskName}";
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = true;
        MinimumSize = new Size(700, 420);   // 最小宽要保证右侧版本列表三列（400px）完整可见（门禁的 ListView 列宽检测实测裁决）
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）
        ClientSize = new Size(760, 500);

        _versions.Columns.AddRange(
        [
            new ColumnHeader { Text = "归档时间", Width = 150 },
            new ColumnHeader { Text = "归档文件名", Width = 170 },
            new ColumnHeader { Text = "大小", Width = 70 },
        ]);

        // 左文件右版本：两列按比例分（不用 SplitContainer——其 SplitterDistance 在窗体缩放时
        // 按初始比例重分配，右侧面板可能被压到装不下三列，布局门禁实测抓到过 122px 的残宽度）
        var split = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
        };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        split.Controls.Add(_files, 0, 0);
        split.Controls.Add(_versions, 1, 0);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(12),
            WrapContents = false,
        };
        buttons.Controls.AddRange([_btnClose, _btnSaveAs, _btnRestore, _btnOpen]);

        var hint = new Label
        {
            Text = "被覆盖/删除/冲突替换的旧版自动存档在这里。还原会把选定版本同时写回本地与远程两端，两端恢复一致。",
            Dock = DockStyle.Bottom,
            AutoSize = false,
            Height = 40,   // 两行：文字在 620px 最小窗宽下折行
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 2, 12, 2),
            ForeColor = UiTheme.TextSecondary,
        };

        // 文件夹时间点还原（v2.0.0 S2-c）：范围 + 时间 + 预览确认，在通道循环内串行执行
        var restoreStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,   // 最小窗宽下换行成两行（工具条红线：宁可换行不裁切）
            Padding = new Padding(10, 6, 10, 2),
        };
        restoreStrip.Controls.Add(new Label
        {
            Text = "文件夹（空=整个任务）：",
            AutoSize = true,
            Margin = new Padding(3, 6, 6, 0),
        });
        restoreStrip.Controls.Add(_folderBox);
        restoreStrip.Controls.Add(new Label { Text = "　时间点：", AutoSize = true, Margin = new Padding(6, 6, 3, 0) });
        restoreStrip.Controls.Add(_asOfPicker);
        restoreStrip.Controls.Add(_btnRestoreFolder);
        _btnRestoreFolder.Click += (_, _) => OnRestoreFolderButtonClicked();
        _restoreStateTimer.Tick += (_, _) => RefreshRestoreButton();
        restoreStrip.Visible = _restoreTrigger is not null;   // 无触发入口（门禁空窗）时整行隐藏

        Controls.Add(split);
        Controls.Add(buttons);
        Controls.Add(hint);
        Controls.Add(restoreStrip);   // Dock 顺序：后加的先填充——说明行最上、还原条次之、按钮条再次

        _files.SelectedIndexChanged += (_, _) => RefreshVersions();
        _versions.SelectedIndexChanged += (_, _) => UpdateButtons();   // v2.0.0：此前没接——选中版本后按钮永远不亮（真实缺陷，本测试首次覆盖启用态才暴露）
        _btnOpen.Click += (_, _) => OpenArchiveFolder();
        _btnRestore.Click += (_, _) => RestoreSelected();
        _btnSaveAs.Click += (_, _) => SaveSelectedAs();
        _btnClose.Click += (_, _) => Close();
        _files.SelectedIndexChanged += (_, _) =>
        {
            // 选中文件顺带预填文件夹框（其所在目录），方便「还原这个文件夹」
            if (_files.SelectedItem is { } sel)
                _folderBox.Text = sel.ToString() is { } s && s.Contains('/') ? s[..s.LastIndexOf('/')] : "";
        };

        UiTheme.Apply(this);

        Load += (_, _) =>
        {
            Reload(taskName, historyRoot);
            if (_restoreTrigger is not null) _restoreStateTimer.Start();
        };
        FormClosed += (_, _) => _restoreStateTimer.Stop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _restoreStateTimer.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>还原条按钮：没有还原在跑时打开还原确认；有还原在跑/排队时变为取消入口（v2.0.3）。</summary>
    private void OnRestoreFolderButtonClicked()
    {
        if (_restoreTrigger is null) return;
        if (RestoreActive)
        {
            var confirm = MessageBox.Show(this,
                "取消正在进行的还原？\n\n已还原的文件保持已还原（当前内容已存入历史版本，可再还原回去）；" +
                "尚未处理的文件保持不动。",
                "取消还原", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;
            if (_cancelRestoreTrigger?.Invoke() != true)
                MessageBox.Show(this, "还原已经结束，无需取消。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            RefreshRestoreButton();
            return;
        }
        RestoreFolderAsOf();
    }

    private bool RestoreActive => _restoreInProgress?.Invoke() == true;

    /// <summary>按还原状态切换按钮文案/可用态（v2.0.3）：定时器每 500ms 刷新，测试可直接调用。</summary>
    internal void RefreshRestoreButton()
    {
        if (_restoreTrigger is null) return;
        var active = RestoreActive;
        _btnRestoreFolder.Text = active ? "取消还原" : "还原到该时间点…";
        _btnRestoreFolder.Enabled = active ? _cancelRestoreTrigger is not null : true;
        SetRestoreEnabled(_versions.SelectedItems.Count > 0 && _restoreVersionTrigger is not null && !active);
        _folderBox.Enabled = !active;
        _asOfPicker.Enabled = !active;
    }

    /// <summary>「还原此版本」是本窗口的主操作：能用时上强调色让它一眼可见（v2.2.0）；
    /// 不能用时回到普通按钮的样子，免得灰字的绿按钮一直挂着。</summary>
    private void SetRestoreEnabled(bool enabled)
    {
        _btnRestore.Enabled = enabled;
        StyleRestoreButton(_btnRestore, enabled);
    }

    internal static void StyleRestoreButton(Button button, bool enabled)
    {
        if (enabled) UiTheme.StylePrimary(button);
        else UiTheme.StyleButton(button);
    }

    /// <summary>还原确认预览计数（v2.0.3）：历史库范围内将还原 N 个文件、另有 M 个在该时间点之后
    /// 没有归档保持不动（从未被覆盖/删除的文件不在历史库清单里，同样不动）。</summary>
    internal static (int ToRestore, int Keep) PreviewCounts(
        string folderRel, IReadOnlyList<HistoryVersion> versions, IReadOnlyList<HistoryVersion> all)
    {
        var folder = folderRel.Trim().Replace('\\', '/').TrimEnd('/');
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var scopeFiles = all.Select(v => v.RelPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(p => prefix.Length == 0 || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return (versions.Count, Math.Max(0, scopeFiles - versions.Count));
    }

    /// <summary>把文件夹（空=整个任务）还原到所选时间点（v2.0.0 S2-c）：先预览将还原的文件数，
    /// 确认后交通道循环串行执行（还原期间不跑同步）。</summary>
    private void RestoreFolderAsOf()
    {
        if (_restoreTrigger is not { } trigger) return;
        var folder = _folderBox.Text.Trim().Replace('\\', '/').TrimEnd('/');
        var asOf = _asOfPicker.Value;
        var versions = _store.VersionsAsOf(folder, asOf);
        if (versions.Count == 0)
        {
            MessageBox.Show(this, "没有文件在该时间点之后被覆盖/删除——当前内容就是这个时间点的内容，无需还原。",
                "无需还原", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var preview = string.Join("\n", versions.Take(5).Select(v => $"  {v.RelPath}（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本）"));
        var (toRestore, keep) = PreviewCounts(folder, versions, _all);
        var confirm = MessageBox.Show(this,
            $"将还原 {toRestore} 个文件、保持不动 {keep} 个文件（历史库范围内在该时间点之后没有归档；" +
            $"从未被覆盖/删除的文件也不会被改动），写回本地与远程两端：\n" + asOf.ToString("yyyy-MM-dd HH:mm:ss") + " 的内容\n" +
            preview + (versions.Count > 5 ? $"\n  …等共 {versions.Count} 个" : "") +
            "\n\n当前内容会先存进历史版本（可撤销）；绝不删除现有文件。\n" +
            "还原在同步通道内串行执行，期间同步暂停；进度显示在任务详情面板，可点「取消还原」中止。",
            "还原确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        if (!trigger(folder, asOf))
        {
            MessageBox.Show(this, "任务未在运行（已暂停或已停止），请先恢复任务再还原。",
                "无法还原", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        RefreshRestoreButton();
        MessageBox.Show(this, "还原已开始（期间同步暂停）。可在任务详情面板看进度，点「取消还原」可中止。",
            "还原进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>读取历史库并填充文件清单（可反复调用：还原后刷新）。</summary>
    public void Reload(string taskName, string historyRoot)
    {
        _store = new HistoryStore(historyRoot, taskName);
        _all = [.. _store.ListAll()];
        PopulateFolderSuggestions();
        _files.BeginUpdate();
        _files.Items.Clear();
        foreach (var rel in _all.Select(v => v.RelPath).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            _files.Items.Add(rel);
        _files.EndUpdate();
        _versions.Items.Clear();
        UpdateButtons();
    }

    private void RefreshVersions()
    {
        _versions.BeginUpdate();
        _versions.Items.Clear();
        var selected = _files.SelectedItem as string;
        foreach (var v in _all.Where(v => string.Equals(v.RelPath, selected, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(v => v.ArchivedAt))
        {
            _versions.Items.Add(new ListViewItem([
                v.ArchivedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                Path.GetFileName(v.ArchivePath),
                FormatBytes(v.Bytes),
            ]) { Tag = v });
        }
        _versions.EndUpdate();
        UpdateButtons();
    }

    /// <summary>历史库里出现过的文件夹（含各级父目录）填入下拉建议（v2.0.3）。</summary>
    private void PopulateFolderSuggestions()
    {
        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in _all)
        {
            var cut = v.RelPath.LastIndexOf('/');
            var dir = cut > 0 ? v.RelPath[..cut] : "";
            while (dir.Length > 0)
            {
                folders.Add(dir);
                var up = dir.LastIndexOf('/');
                dir = up > 0 ? dir[..up] : "";
            }
        }
        var current = _folderBox.Text;
        _folderBox.BeginUpdate();
        _folderBox.Items.Clear();
        foreach (var f in folders) _folderBox.Items.Add(f);
        _folderBox.EndUpdate();
        _folderBox.Text = current;
    }

    private void UpdateButtons()
    {
        var hasVersion = _versions.SelectedItems.Count > 0;
        _btnOpen.Enabled = hasVersion;
        _btnSaveAs.Enabled = hasVersion;
        SetRestoreEnabled(hasVersion && _restoreVersionTrigger is not null && !RestoreActive);
        if (_restoreTrigger is not null) RefreshRestoreButton();
    }

    private HistoryVersion? SelectedVersion => _versions.SelectedItems.Count > 0 ? _versions.SelectedItems[0].Tag as HistoryVersion : null;

    private void OpenArchiveFolder()
    {
        if (SelectedVersion is not { } v) return;
        try
        {
            using var _ = System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{v.ArchivePath}\"");
        }
        catch (Exception ex)
        {
            UiError.Show(this, _log, "打开文件夹失败", ex);
        }
    }

    /// <summary>把选中的归档复制到用户指定的位置（v2.0.0 S2-d）：默认不动同步目录——
    /// 存到同步目录内的文件会被同步到另一端，落盘前先确认（v2.0.1：此前这句话只在代码注释里）。</summary>
    private void SaveSelectedAs()
    {
        if (SelectedVersion is not { } v) return;
        using var dialog = new SaveFileDialog
        {
            Title = "把历史版本另存为",
            FileName = Path.GetFileName(v.RelPath),
            Filter = "所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var insideRoot = SyncRootContaining(dialog.FileName);
        if (insideRoot is not null
            && MessageBox.Show(this,
                $"保存位置在同步目录内：\n{insideRoot}\n\n这个文件会被同步到另一端。仍要保存到这里？",
                "保存到同步目录", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        try
        {
            File.Copy(v.ArchivePath, dialog.FileName, overwrite: true);
            MessageBox.Show(this, $"已另存「{v.RelPath}」（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本）到：\n{dialog.FileName}"
                                 + (insideRoot is null ? "" : "\n\n该文件在同步目录内，会被同步到另一端。"),
                "另存完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            UiError.Show(this, _log, "另存失败", ex);
        }
    }

    /// <summary>还原选中的单个版本：与文件夹还原同一条路径——交通道循环串行执行（v2.0.1）。
    /// v1.9 起这个入口是在界面线程上直接往两端覆盖的：不存档、非原子（先写一端再写另一端）、
    /// 与同步通道并发（还原到一半的文件会被下一轮同步当成新变更传回去）。</summary>
    private void RestoreSelected()
    {
        if (SelectedVersion is not { } v || _restoreVersionTrigger is not { } trigger)
            return;
        if (RestoreActive)
        {
            MessageBox.Show(this, "还原正在进行，请等待完成，或点「取消还原」中止。",
                "还原进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var confirm = MessageBox.Show(this,
            $"把「{v.RelPath}」还原为 {v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本？\n" +
            "该版本会同时写回本地与远程两端，两端恢复一致。\n" +
            "当前内容会先存进历史版本（可撤销）。",
            "还原确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
            return;
        if (!trigger(v))
        {
            MessageBox.Show(this, "任务未在运行（已暂停或已停止），请先恢复任务再还原。",
                "无法还原", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        RefreshRestoreButton();
        MessageBox.Show(this, "还原已开始（期间同步暂停）。可在任务详情面板看进度，点「取消还原」可中止。",
            "还原进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>路径是否落在某一端同步目录内（S2-d 提示用）：返回命中的那一端根目录，都不在返回 null。
    /// 只认「根目录及其子路径」——前缀相同的兄弟目录（D:\数据 与 D:\数据2）不算。</summary>
    internal string? SyncRootContaining(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var root in new[] { _localRoot, _remoteRoot })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var baseDir = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) return root;
        }
        return null;
    }

    private static string FormatBytes(long bytes)
        => bytes switch
        {
            >= 1 << 20 => $"{bytes / (double)(1 << 20):F1} MB",
            >= 1 << 10 => $"{bytes / (double)(1 << 10):F1} KB",
            _ => $"{bytes} B",
        };
}
