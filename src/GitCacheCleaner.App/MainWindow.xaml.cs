using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GitCacheCleaner.App.ViewModels;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Microsoft.Win32;

namespace GitCacheCleaner.App;

/// <summary>
/// 将文件夹选择、键盘和表格事件转交只读模型
/// </summary>
public partial class MainWindow : Window
{
    #region Field
    /// <summary>
    /// 本次会话加载的已校验配置
    /// </summary>
    private readonly ScanSettings settings = new ScanStore().Load();

    /// <summary>
    /// 控制窗口关闭时的工具探测
    /// </summary>
    private readonly CancellationTokenSource lifetime = new();

    /// <summary>
    /// 扫描状态和表格选择的唯一来源
    /// </summary>
    private readonly MainWindowViewModel model;

    /// <summary>
    /// 保留原始列键，列拖动后仍能切换语言
    /// </summary>
    private readonly Dictionary<DataGridColumn, string> headers;

    /// <summary>
    /// 本次会话是否使用英文
    /// </summary>
    private bool english;

    /// <summary>
    /// 仅保存已通过验证的工具版本
    /// </summary>
    private string? git,
        lfs;
    #endregion

    #region Ctor
    /// <summary>
    /// 载入设置并连接扫描控制，等待用户明确发起扫描
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        var scanner = new RepositoryScanner(settings);
        english = settings.Language == "en-US";
        DataContext = model = new(
            scanner,
            waiting =>
            {
                if (waiting)
                    scanner.Pause();
                else
                    scanner.Resume();
            },
            settings.Roots,
            settings.Exclusions,
            english
        );
        headers = Table.Columns.ToDictionary(c => c, c => (string)c.Header);
        ApplyLanguage();
#pragma warning disable WPF0001
        ThemeMode = settings.Theme switch
        {
            "Dark" => ThemeMode.Dark,
            "Light" => ThemeMode.Light,
            _ => ThemeMode.System,
        };
#pragma warning restore WPF0001
    }
    #endregion

    #region 窗口显示
    /// <summary>
    /// 异步探测本地工具，失败时保持未验证
    /// </summary>
    private async void Probe(object sender, RoutedEventArgs e)
    {
        var token = lifetime.Token;
        async Task<string?> Version(ToolKind kind, string? path)
        {
            try
            {
                var result = await Task.Run(() => ReadOnlyCli.ProbeAsync(kind, path, token), token);
                return result.Verified ? result.Version : null;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return null;
            }
        }
        git = await Version(ToolKind.Git, settings.Git);
        lfs = await Version(ToolKind.GitLfs, settings.Lfs);
        if (!token.IsCancellationRequested)
            ApplyLanguage();
    }

    /// <summary>
    /// 更新不继承数据上下文的列及版本提示
    /// </summary>
    private void ApplyLanguage()
    {
        foreach (var (column, key) in headers)
            column.Header = model.Text[key];
        Tools.Text =
            $"Git  {git ?? model.Text["Unavailable"]}     Git LFS  {lfs ?? model.Text["Unavailable"]}";
    }

    /// <summary>
    /// 切换当前会话的语言
    /// </summary>
    private void LanguageClick(object sender, RoutedEventArgs e)
    {
        english = !english;
        model.ChangeLanguage(english);
        ApplyLanguage();
    }

    /// <summary>
    /// 在系统配色基础上切换窗口明暗
    /// </summary>
    private void ThemeClick(object sender, RoutedEventArgs e)
    {
#pragma warning disable WPF0001
        bool dark =
            ThemeMode == ThemeMode.Dark
            || (
                ThemeMode == ThemeMode.System
                && Background is System.Windows.Media.SolidColorBrush brush
                && brush.Color.R < 128
            );
        ThemeMode = dark ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
    }
    #endregion

    #region 扫描根选择
    /// <summary>
    /// 打开支持多选的系统目录对话框
    /// </summary>
    private async void Browse(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Multiselect = true };
        if (picker.ShowDialog(this) == true)
            await AddFoldersAsync(picker.FolderNames);
    }

    /// <summary>
    /// 提示当前是否接受本地目录
    /// </summary>
    private void DragFolders(object sender, DragEventArgs e)
    {
        e.Effects =
            model.CanEdit && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// 接收资源管理器拖入的路径
    /// </summary>
    private async void DropFolders(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (model.CanEdit && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await AddFoldersAsync(paths);
    }

    /// <summary>
    /// 逐段检查固定盘目录，遇到链接立即拒绝
    /// </summary>
    /// <param name="paths">本次选择的路径</param>
    /// <returns>等待检查完成并更新仍可编辑的扫描范围</returns>
    private async Task AddFoldersAsync(string[] paths)
    {
        if (!model.CanEdit)
            return;
        static bool Valid(string path)
        {
            try
            {
                if (
                    path.Length <= 3
                    || !char.IsAsciiLetter(path[0])
                    || path[1] != ':'
                    || path[2] != '\\'
                    || path.AsSpan(3).Contains(':')
                    || Path.GetFullPath(path) != path
                    || new DriveInfo(path[..3]).DriveType != DriveType.Fixed
                )
                    return false;
                var current = path[..3];
                foreach (var part in path[3..].Split('\\'))
                {
                    current = Path.Combine(current, part);
                    if (
                        (
                            File.GetAttributes(current)
                            & (FileAttributes.Directory | FileAttributes.ReparsePoint)
                        ) != FileAttributes.Directory
                    )
                        return false;
                }
                return true;
            }
            catch (Exception error)
                when (error
                        is IOException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or NotSupportedException
                )
            {
                return false;
            }
        }
        var valid = await Task.Run(() => paths.All(Valid));
        if (!model.CanEdit || !IsLoaded)
            return;
        if (!valid)
        {
            MessageBox.Show(this, model.Text["Invalid"], model.Title);
            return;
        }
        var additions = paths.Except(model.Roots, StringComparer.OrdinalIgnoreCase).ToArray();
        if (additions.Length > 0)
        {
            foreach (var path in additions)
                model.Roots.Add(path);
            model.Reset();
        }
    }

    /// <summary>
    /// 仅从扫描范围移除选中路径
    /// </summary>
    private void Remove(object sender, RoutedEventArgs e)
    {
        if (model.CanEdit && Folders.SelectedItem is string path)
        {
            model.Roots.Remove(path);
            model.Reset();
        }
    }
    #endregion

    #region 报告与日志
    /// <summary>
    /// 选择目录后在后台写入点击时的完整快照
    /// </summary>
    private async void Export(object sender, RoutedEventArgs e)
    {
        if (model.Report is not { } report)
            return;
        var picker = new OpenFolderDialog { Title = model.Text["Destination"] };
        if (picker.ShowDialog(this) != true)
            return;
        var folder = picker.FolderName;
        bool csv = sender is Button { Tag: "CSV" };
        try
        {
            var name = await Task.Run(() => ReportExport.Save(report, folder, csv));
            if (IsLoaded)
                MessageBox.Show(this, $"{model.Text["Saved"]} {name}", model.Title);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (IsLoaded)
                MessageBox.Show(this, model.Text["SaveError"], model.Title);
        }
    }

    /// <summary>
    /// 仅复制结构化摘要，剪贴板不可用时不展示异常原文
    /// </summary>
    private void CopyLog(object sender, RoutedEventArgs e)
    {
        if (model.Report is not { } report)
            return;
        try
        {
            Clipboard.SetText(ReportExport.Log(report));
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, model.Text["CopyError"], model.Title);
        }
    }
    #endregion

    #region 扫描交互
    /// <summary>
    /// 以当前扫描根重新载入
    /// </summary>
    private async void Refresh(object sender, RoutedEventArgs e) => await model.RefreshAsync();

    /// <summary>
    /// 将暂停或继续请求交给当前轮次
    /// </summary>
    private void Pause(object sender, RoutedEventArgs e) => model.TogglePause();

    /// <summary>
    /// 停止本轮扫描
    /// </summary>
    private void Cancel(object sender, RoutedEventArgs e) => model.Cancel();

    /// <summary>
    /// 同步鼠标与键盘产生的选择
    /// </summary>
    private void Selection(object sender, SelectionChangedEventArgs e) =>
        model.Select(Table.SelectedItems.Cast<RepositoryRow>());

    /// <summary>
    /// 支持无需鼠标的搜索、刷新和取消
    /// </summary>
    private async void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Search.Focus();
            Search.SelectAll();
        }
        else if (e.Key == Key.Escape)
            model.Cancel();
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                await model.RefreshAsync();
        }
        else
            return;
        e.Handled = true;
    }

    /// <summary>
    /// 关闭时停止扫描与探测
    /// </summary>
    private void Stop(object? sender, EventArgs e)
    {
        model.Cancel();
        lifetime.Cancel();
        lifetime.Dispose();
    }
    #endregion
}
