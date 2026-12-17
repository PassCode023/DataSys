using DataSys.Core.History;
using HistoryVersion = DataSys.Core.History.HistoryStore.HistoryVersion;

namespace DataSys.App.UI;

/// <summary>
/// 历史版本窗体（v1.9）：浏览某任务历史库里的全部旧版（镜像相对路径分组、时间倒序），
/// 支持还原与打开所在文件夹。还原把选定版本同时写回本地与远程两端、时间戳取归档时刻——
/// 两端内容与修改时间一致，下一轮同步判定「两端已一致」，不会被当成变更重传或产生冲突副本。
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
    private readonly TextBox _folderBox = new() { Width = 220 };
    private readonly DateTimePicker _asOfPicker = new()
    {
        Format = DateTimePickerFormat.Custom,
        CustomFormat = "yyyy-MM-dd HH:mm:ss",
        ShowUpDown = true,
        Width = 170,
    };
    private readonly Button _btnRestoreFolder = new() { Text = "还原此文件夹到该时间点…", AutoSize = true };
    private readonly string _localRoot;
    private readonly string _remoteRoot;
    private readonly Func<string, DateTime, bool>? _restoreTrigger;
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

    /// <summary>测试访问：「还原此版本」按钮的可用状态（未选中版本时必须禁用）。</summary>
    internal bool CanRestoreSelected => _btnRestore.Enabled;

    /// <summary>测试访问：「另存为…」按钮的可用状态（v2.0.0 S2-d，未选中版本时必须禁用）。</summary>
    internal bool SaveAsEnabled => _btnSaveAs.Enabled;

    /// <summary>测试访问：文件夹时间点还原条（v2.0.0 S2-c；无触发入口时整条隐藏）。</summary>
    internal bool RestoreStripVisible => _btnRestoreFolder.Visible;
    internal Button RestoreFolderButton => _btnRestoreFolder;

    /// <summary>测试访问：离屏窗体句柄已建时 SelectedIndexChanged 会触发刷新，但为确定性起见
    /// 提供与事件同一入口的显式刷新。</summary>
    internal void RefreshVersionsForTest() => RefreshVersions();

    /// <summary>门禁/设计时用：空窗体。</summary>
    public HistoryForm()
        : this("", Path.Combine(Path.GetTempPath(), "datasync-history-gate"), "", "")
    {
    }

    public HistoryForm(string taskName, string historyRoot, string localRoot, string remoteRoot,
        Func<string, DateTime, bool>? restoreTrigger = null)
    {
        _localRoot = localRoot;
        _remoteRoot = remoteRoot;
        _restoreTrigger = restoreTrigger;

        Text = string.IsNullOrEmpty(taskName) ? "历史版本" : $"历史版本：{taskName}";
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
            ForeColor = SystemColors.GrayText,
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
        _btnRestoreFolder.Click += (_, _) => RestoreFolderAsOf();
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

        Load += (_, _) => Reload(taskName, historyRoot);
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
        var confirm = MessageBox.Show(this,
            $"将还原 {versions.Count} 个文件到 {asOf:yyyy-MM-dd HH:mm:ss} 的内容，写回本地与远程两端：\n" +
            preview + (versions.Count > 5 ? $"\n  …等共 {versions.Count} 个" : "") +
            "\n\n当前内容会先存进历史版本（可撤销）；没有晚于该时间点归档的文件保持不动，绝不删除现有文件。\n" +
            "还原在同步通道内串行执行，期间同步暂停，完成情况见任务详情。",
            "还原确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        if (!trigger(folder, asOf))
        {
            MessageBox.Show(this, "任务未在运行（已暂停或已停止），请先恢复任务再还原。",
                "无法还原", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        MessageBox.Show(this, "还原已开始（期间同步暂停）。完成后详情面板与日志会显示还原结果。",
            "还原进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>读取历史库并填充文件清单（可反复调用：还原后刷新）。</summary>
    public void Reload(string taskName, string historyRoot)
    {
        _store = new HistoryStore(historyRoot, taskName);
        _all = [.. _store.ListAll()];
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

    private void UpdateButtons()
    {
        var hasVersion = _versions.SelectedItems.Count > 0;
        _btnOpen.Enabled = hasVersion;
        _btnSaveAs.Enabled = hasVersion;
        _btnRestore.Enabled = hasVersion && !string.IsNullOrEmpty(_localRoot) && !string.IsNullOrEmpty(_remoteRoot);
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
            MessageBox.Show(this, FailureText.Notice("打开文件夹失败", ex), "错误",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>把选中的归档复制到用户指定的位置（v2.0.0 S2-d）：不动同步目录——
    /// 存到同步目录内会被当成新文件同步到另一端，提示语说明这一点。</summary>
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
        try
        {
            File.Copy(v.ArchivePath, dialog.FileName, overwrite: true);
            MessageBox.Show(this, $"已另存「{v.RelPath}」（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本）到：\n{dialog.FileName}",
                "另存完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, FailureText.Notice("另存失败", ex), "错误",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RestoreSelected()
    {
        if (SelectedVersion is not { } v)
            return;
        var confirm = MessageBox.Show(this,
            $"把「{v.RelPath}」还原为 {v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本？\n" +
            "该版本会同时写回本地与远程两端，两端恢复一致；当前内容将被覆盖。",
            "还原确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
            return;
        try
        {
            RestoreToBothSides(v, _localRoot, _remoteRoot);
            MessageBox.Show(this, $"已还原「{v.RelPath}」（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本），两端已一致。",
                "还原完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, FailureText.Notice("还原失败，文件未被改动", ex), "错误",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>把一个历史版本写回两端（v1.9）：内容与修改时间都取归档时点——两端完全一致，
    /// 下一轮同步按「两端已一致」只补记基线，不会重传或产生冲突副本。</summary>
    internal static void RestoreToBothSides(HistoryVersion version, string localRoot, string remoteRoot)
    {
        var mtimeUtc = File.GetLastWriteTimeUtc(version.ArchivePath);
        foreach (var root in new[] { localRoot, remoteRoot })
        {
            var target = Path.Combine(root, version.RelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(version.ArchivePath, target, overwrite: true);
            File.SetLastWriteTimeUtc(target, mtimeUtc);
        }
    }

    private static string FormatBytes(long bytes)
        => bytes switch
        {
            >= 1 << 20 => $"{bytes / (double)(1 << 20):F1} MB",
            >= 1 << 10 => $"{bytes / (double)(1 << 10):F1} KB",
            _ => $"{bytes} B",
        };
}
