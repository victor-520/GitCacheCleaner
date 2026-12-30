using System.Runtime.CompilerServices;
using GitCacheCleaner.App.ViewModels;
using GitCacheCleaner.Core;
using Xunit;

namespace GitCacheCleaner.UnitTests;

/// <summary>
/// 通过内存候选验证窗口状态，不创建 WPF 实例或访问磁盘
/// </summary>
public sealed class MainWindowViewModelTests : IRepositoryScanner
{
    #region Field
    /// <summary>
    /// 控制首轮迟到结果
    /// </summary>
    private readonly TaskCompletionSource gate = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>
    /// 首轮模拟场景
    /// </summary>
    private string mode = "normal";

    /// <summary>
    /// 记录每次刷新请求
    /// </summary>
    private int calls;

    /// <summary>
    /// 记录阶段暂停请求
    /// </summary>
    private bool paused;
    #endregion

    #region Override IRepositoryScanner
    /// <inheritdoc />
    public async IAsyncEnumerable<RepositoryScan> ScanAsync(
        Guid scanId,
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        IProgress<ScanProgress> progress,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        int round = ++calls;
        if (mode == "empty")
            yield break;
        if (mode == "error")
            throw new IOException("private");
        if (mode == "unknown")
        {
            yield return new(
                scanId,
                "unknown",
                null,
                [],
                [],
                [new("Denied", "scope", "evidence", [RepositoryAction.Analyze], true, "check")],
                Completeness.Unknown
            );
            yield break;
        }
        var bytes = ByteCount.Known(1024);
        var measurement = new Measurement(
            new("shared", new("volume", "file")),
            StorageCategory.LfsMedia,
            bytes,
            bytes,
            "mock",
            DateTimeOffset.UnixEpoch
        );
        var row = new RepositoryScan(
            scanId,
            $"alpha{round}",
            null,
            [],
            [measurement],
            [],
            Completeness.Known
        );
        yield return row;
        if (mode == "cancel")
            await Task.Delay(Timeout.Infinite, cancellationToken);
        if (mode == "late" && round == 1)
            await gate.Task;
        yield return row with
        {
            CandidatePath = $"beta{round}",
            Measurements =
            [
                measurement,
                measurement with
                {
                    Category = StorageCategory.BuildCache,
                },
            ],
        };
    }
    #endregion

    #region 窗口状态验证
    /// <summary>
    /// 使用不解析为文件系统输入的内存标识
    /// </summary>
    /// <returns>绑定当前替身的模型</returns>
    private MainWindowViewModel Create() => new(this, value => paused = value, ["mock"], []);

    /// <summary>
    /// 验证增量载入与暂停恢复
    /// </summary>
    /// <returns>等待模拟流结束</returns>
    [Fact]
    public async Task Loading()
    {
        mode = "late";
        var vm = Create();
        var scan = vm.RefreshAsync();
        Assert.True(vm.Busy);
        Assert.False(vm.CanReport);
        Assert.Single(vm.Rows);
        Assert.Equal("扫描中", vm.Status);
        vm.TogglePause();
        Assert.True(paused);
        vm.TogglePause();
        Assert.False(paused);
        gate.SetResult();
        await scan;
        Assert.False(vm.Busy);
        Assert.Equal(2, vm.Rows.Count);
    }

    /// <summary>
    /// 空扫描不虚构零占用
    /// </summary>
    /// <returns>等待空流结束</returns>
    [Fact]
    public async Task Empty()
    {
        mode = "empty";
        var vm = Create();
        await vm.RefreshAsync();
        Assert.Empty(vm.Rows);
        Assert.Equal("未发现仓库", vm.Status);
        Assert.Equal("Empty", vm.Report!.Outcome);
        Assert.Contains("未知", vm.Summary);
    }

    /// <summary>
    /// 无测量时保留阻断原因与未知估计
    /// </summary>
    /// <returns>等待失败候选返回</returns>
    [Fact]
    public async Task Unknown()
    {
        mode = "unknown";
        var vm = Create();
        await vm.RefreshAsync();
        var row = Assert.Single(vm.Rows);
        Assert.Equal("未知", row.TotalSize);
        Assert.Equal("未知", row.Estimate);
        Assert.Equal("未知", row.Coverage);
        Assert.Equal("有阻断项", row.Risk);
        vm.Select(vm.Rows);
        Assert.Contains("evidence", vm.Details);
        Assert.Contains("未知", vm.Selected);
    }

    /// <summary>
    /// 扫描异常不泄露原始异常消息
    /// </summary>
    /// <returns>等待错误状态</returns>
    [Fact]
    public async Task Error()
    {
        mode = "error";
        var vm = Create();
        await vm.RefreshAsync();
        Assert.Equal("扫描失败，范围不完整", vm.Status);
        Assert.Equal("Failed", vm.Report!.Outcome);
        Assert.False(vm.Busy);
    }

    /// <summary>
    /// 取消保留首行并结束等待
    /// </summary>
    /// <returns>等待取消送达</returns>
    [Fact]
    public async Task Cancel()
    {
        mode = "cancel";
        var vm = Create();
        var scan = vm.RefreshAsync();
        vm.Cancel();
        await scan.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(vm.Rows);
        Assert.False(vm.Busy);
        Assert.Contains("已取消", vm.Status);
        Assert.Contains("部分", vm.Summary);
        Assert.Equal("Cancelled", vm.Report!.Outcome);
        Assert.Equal(Completeness.Partial, vm.Report.Totals.Logical.Size.State);
    }

    /// <summary>
    /// 共享媒体和构建缓存不重复计入多选结果
    /// </summary>
    /// <returns>等待两行到齐</returns>
    [Fact]
    public async Task Selection()
    {
        var vm = Create();
        await vm.RefreshAsync();
        vm.Select(vm.Rows);
        Assert.Contains("已选  2", vm.Selected);
        Assert.Contains("1 KiB", vm.Selected);
        Assert.Contains("1 KiB", vm.Summary);
        vm.Query = "BETA";
        Assert.Equal("beta1", Assert.Single(vm.Rows).Name);
        Assert.True(vm.CanReport);
        Assert.Equal(2, vm.Report!.Rows.Count);
        Assert.Equal(ByteCount.Known(1024), vm.Report.Totals.Logical.Size);
        Assert.Contains(vm.Text.Size(vm.Report.Totals.Logical.Size), vm.Summary);
        Assert.Contains("已选  0", vm.Selected);
        vm.Query = "absent";
        vm.ChangeLanguage(true);
        Assert.Equal("No matches", vm.Status);
        vm.Query = "";
        Assert.Equal("Complete", vm.Rows[0].Coverage);
    }

    /// <summary>
    /// 不响应取消的旧流不得覆盖新结果
    /// </summary>
    /// <returns>等待新旧两轮结束</returns>
    [Fact]
    public async Task Refresh()
    {
        mode = "late";
        var vm = Create();
        var first = vm.RefreshAsync();
        await vm.RefreshAsync();
        gate.SetResult();
        await first;
        Assert.Equal(new[] { "alpha2", "beta2" }, vm.Rows.Select(row => row.Name));
        Assert.Equal("扫描结束", vm.Status);
        Assert.All(vm.Report!.Rows, r => Assert.Equal(vm.Report.Id, r.ScanId));
        vm.Reset();
        Assert.False(vm.CanReport);
    }
    #endregion
}
