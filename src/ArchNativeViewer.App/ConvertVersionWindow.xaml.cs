using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ArchNativeViewer.Core.Conversion;
using Microsoft.Win32;

namespace ArchNativeViewer.App;

public partial class ConvertVersionWindow : Window
{
    private readonly ObservableCollection<string> _files = new();
    private readonly Func<string, Task>? _openInViewerAsync;
    private string? _lastOutputPath;
    private bool _isConverting;

    public ConvertVersionWindow(string? initialFilePath, Func<string, Task>? openInViewerAsync = null)
    {
        InitializeComponent();
        _openInViewerAsync = openInViewerAsync;

        LstFiles.ItemsSource = _files;
        if (!string.IsNullOrWhiteSpace(initialFilePath) && File.Exists(initialFilePath))
        {
            _files.Add(initialFilePath);
            TxtOutputDir.Text = Path.GetDirectoryName(initialFilePath) ?? "";
        }

        CmbTarget.ItemsSource = TArchVersionConverter.SupportedTargets;
        CmbTarget.SelectedIndex = 0; // Default: T3 通用 AutoCAD 2010 DWG
        TxtLog.Text = "就绪。可直接点击「开始转换」，或继续添加/拖入更多 DWG 图纸进行批量转换。";
    }

    private void CmbTarget_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbTarget.SelectedItem is TArchTargetDescriptor desc)
        {
            TxtTargetDesc.Text = desc.Description;
        }
    }

    private void ChkSameDir_Changed(object sender, RoutedEventArgs e)
    {
        if (GridCustomOutDir == null) return;
        bool custom = ChkSameDir.IsChecked != true;
        GridCustomOutDir.IsEnabled = custom;
        GridCustomOutDir.Opacity = custom ? 1.0 : 0.55;
    }

    private void BtnAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择需要转换版本的天正 / CAD 图纸",
            Filter = "CAD 图纸 (*.dwg;*.dxf)|*.dwg;*.dxf|DWG 图纸 (*.dwg)|*.dwg|DXF 图纸 (*.dxf)|*.dxf",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            AddFilePaths(dlg.FileNames);
        }
    }

    private void AddFilePaths(IEnumerable<string> paths)
    {
        foreach (string p in paths)
        {
            if (!File.Exists(p)) continue;
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (ext != ".dwg" && ext != ".dxf") continue;
            if (!_files.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                _files.Add(p);
        }
        if (string.IsNullOrWhiteSpace(TxtOutputDir.Text) && _files.Count > 0)
        {
            TxtOutputDir.Text = Path.GetDirectoryName(_files[0]) ?? "";
        }
    }

    private void BtnRemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = LstFiles.SelectedItems.Cast<string>().ToList();
        foreach (string s in sel) _files.Remove(s);
    }

    private void BtnClearFiles_Click(object sender, RoutedEventArgs e) => _files.Clear();

    private void LstFiles_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void LstFiles_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
        {
            AddFilePaths(dropped);
        }
    }

    private void BtnBrowseOutDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择转换后图纸的输出文件夹",
            InitialDirectory = Directory.Exists(TxtOutputDir.Text) ? TxtOutputDir.Text : Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtOutputDir.Text = dlg.FolderName;
        }
    }

    private async void BtnStartConvert_Click(object sender, RoutedEventArgs e)
    {
        if (_isConverting) return;
        if (_files.Count == 0)
        {
            MessageBox.Show(this, "请先添加至少一张待转换的 DWG / DXF 图纸。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (CmbTarget.SelectedItem is not TArchTargetDescriptor targetDesc) return;

        string? customDir = ChkSameDir.IsChecked == true ? null : TxtOutputDir.Text.Trim();
        if (ChkSameDir.IsChecked != true && string.IsNullOrWhiteSpace(customDir))
        {
            MessageBox.Show(this, "请先选择输出文件夹，或勾选“输出到源图纸所在目录”。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _isConverting = true;
        BtnStartConvert.IsEnabled = false;
        BtnAddFiles.IsEnabled = false;
        BtnRemoveSelected.IsEnabled = false;
        BtnClearFiles.IsEnabled = false;
        BtnOpenOutFolder.Visibility = Visibility.Collapsed;
        BtnPreviewResult.Visibility = Visibility.Collapsed;
        _lastOutputPath = null;

        var fileSnapshot = _files.ToList();
        var protectedInputs = new HashSet<string>(fileSnapshot.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var batchPlan = TArchVersionConverter.PlanBatchOutputs(fileSnapshot, targetDesc.Target, customDir);

        ProgBar.Value = 0;
        TxtLog.Text = $"开始转换 {batchPlan.Count} 张图纸 -> {targetDesc.DisplayName}\r\n";

        int okCount = 0;
        int failCount = 0;

        for (int i = 0; i < batchPlan.Count; i++)
        {
            var (inputPath, outputPath) = batchPlan[i];
            TxtLog.AppendText($"[{i + 1}/{batchPlan.Count}] 正在转换 {Path.GetFileName(inputPath)} ...\r\n");
            TxtLog.ScrollToEnd();

            var res = await Task.Run(() => TArchVersionConverter.ConvertFile(inputPath, outputPath, targetDesc.Target, protectedInputs));

            if (res.Success)
            {
                okCount++;
                _lastOutputPath = res.OutputPath;
                TxtLog.AppendText($"   ✓ 成功 ({res.ElapsedMs} ms) | {res.SourceVersion} -> {targetDesc.CadVersion} | 空间 {res.LayoutsExportedCount} 个 | 天正对象 {res.TArchConvertedCount}/{res.TArchTotalCount} 已转标准图元 ({res.OutputEntityCount:N0} 项, {res.OutputFileBytes / 1024.0:F1} KB)\r\n   -> {res.OutputPath}\r\n");
                foreach (string warn in res.Warnings)
                    TxtLog.AppendText($"   ⚠ {warn}\r\n");
            }
            else
            {
                failCount++;
                TxtLog.AppendText($"   ✗ 失败：{res.ErrorMessage}\r\n");
            }

            ProgBar.Value = (i + 1) * 100.0 / batchPlan.Count;
            TxtLog.ScrollToEnd();
        }

        TxtLog.AppendText($"\r\n全部完成：成功 {okCount} 张，失败 {failCount} 张。");
        TxtLog.ScrollToEnd();

        if (!string.IsNullOrEmpty(_lastOutputPath) && File.Exists(_lastOutputPath))
        {
            BtnOpenOutFolder.Visibility = Visibility.Visible;
            if (_openInViewerAsync != null)
                BtnPreviewResult.Visibility = Visibility.Visible;
        }

        BtnStartConvert.IsEnabled = true;
        BtnAddFiles.IsEnabled = true;
        BtnRemoveSelected.IsEnabled = true;
        BtnClearFiles.IsEnabled = true;
        _isConverting = false;
    }

    private void BtnOpenOutFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastOutputPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_lastOutputPath}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private async void BtnPreviewResult_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastOutputPath) || !File.Exists(_lastOutputPath) || _openInViewerAsync == null)
            return;
        string targetPath = _lastOutputPath;
        Close();
        await _openInViewerAsync(targetPath);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_isConverting) return;
        Close();
    }
}
