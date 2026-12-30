using System.Runtime.CompilerServices;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Xunit;

namespace GitCacheCleaner.IntegrationTests;

/// <summary>
/// 仅在本次测试输出下创建空库标记和应用数据
/// </summary>
public sealed class ScanTests : IDisposable
{
    #region Field
    /// <summary>
    /// 每例独占且不复用的夹具
    /// </summary>
    private readonly string _root = Path.Join(
        AppContext.BaseDirectory,
        "scan-" + Guid.NewGuid().ToString("N")
    );
    #endregion

    #region Ctor
    /// <summary>
    /// 先验证输出目录的全部路径段
    /// </summary>
    public ScanTests()
    {
        Assert.True(CliTrust.Local(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)));
        Assert.False(Path.Exists(_root));
        Directory.CreateDirectory(_root);
    }
    #endregion

    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        void Remove(string path)
        {
            Assert.True(path == _root || path.StartsWith(_root + "\\", StringComparison.Ordinal));
            Assert.True(CliTrust.Local(path));
            if (Directory.Exists(path))
            {
                foreach (var entry in Directory.GetFileSystemEntries(path))
                    Remove(entry);
                Directory.Delete(path);
            }
            else
            {
                Assert.Contains(
                    Path.GetFileName(path),
                    new[]
                    {
                        ".git",
                        "HEAD",
                        "config",
                        "gitdir",
                        "commondir",
                        "settings.json",
                        "scan.log",
                    }
                );
                File.Delete(path);
            }
        }
        Remove(_root);
    }
    #endregion

    #region 本地设置
    /// <summary>
    /// Windows 拒绝替换已锁定文件时，旧内容仍可读取且不残留暂存文件
    /// </summary>
    [Fact]
    public void LockedSettings()
    {
        var store = new ScanStore(_root);
        store.Save(new([_root], []));
        var folder = Path.Join(_root, "GitCacheCleaner");
        using var held = File.OpenRead(Assert.Single(Directory.GetFiles(folder)));
        var error = Record.Exception(() => store.Save(new([], [], Fsck: true)));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Single(Directory.GetFiles(folder));
        Assert.Equal(_root, Assert.Single(store.Load().Roots));
        Assert.False(store.Load().Fsck);
    }

    /// <summary>
    /// 校验所有偏好往返、更新替换及拒写敏感输入
    /// </summary>
    [Fact]
    public void RoundTrip()
    {
        var store = new ScanStore(_root);
        var settings = new ScanSettings(
            [_root],
            [Path.Join(_root, "skip")],
            @"C:\Git\git.exe",
            @"C:\Git\git-lfs.exe",
            @"C:\Git\git-sizer.exe",
            "en-US",
            "Dark",
            4096,
            3,
            true,
            true
        );
        store.Save(new([], []));
        store.Save(settings);
        Assert.Throws<InvalidDataException>(() =>
            store.Save(settings with { Git = "https://user:secret@host" })
        );
        Assert.Throws<InvalidDataException>(() => store.Save(settings with { Language = "token" }));
        var saved = store.Load();
        Assert.Equal(settings.Roots, saved.Roots);
        Assert.Equal(settings.Exclusions, saved.Exclusions);
        Assert.Equal(
            settings,
            saved with
            {
                Roots = settings.Roots,
                Exclusions = settings.Exclusions,
            }
        );
        var json = File.ReadAllText(
            Assert.Single(Directory.GetFiles(Path.Join(_root, "GitCacheCleaner")))
        );
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("confirm", json, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 坏配置不得放大范围、打开深度分析或自动重写原件
    /// </summary>
    /// <param name="json">模拟损坏或越权字段</param>
    [Theory]
    [InlineData("{")]
    [InlineData("""{"Roots":["C:\\src"],"Fsck":true}""")]
    [InlineData("""{"Roots":[],"Exclusions":null,"Fsck":true}""")]
    [InlineData("""{"Roots":[],"Exclusions":[],"Concurrency":0}""")]
    [InlineData("""{"Roots":[],"Exclusions":[],"Confirm":true,"Password":"secret"}""")]
    [InlineData("""{"Roots":[],"Exclusions":[],"Fsck":false,"Fsck":true}""")]
    [InlineData("""{"Roots":[],"Exclusions":[".."],"AnalyzeSize":true}""")]
    public void Fallback(string json)
    {
        var file = Path.Join(
            Directory.CreateDirectory(Path.Join(_root, "GitCacheCleaner")).FullName,
            "settings.json"
        );
        File.WriteAllText(file, json);
        var saved = new ScanStore(_root).Load();
        Assert.Empty(saved.Roots);
        Assert.Empty(saved.Exclusions);
        Assert.False(saved.Fsck || saved.AnalyzeSize);
        Assert.Equal(2, saved.Concurrency);
        Assert.Equal(json, File.ReadAllText(file));
    }
    #endregion

    #region 轮次隔离
    /// <summary>
    /// 第一轮已交付首行且第二行已入队时刷新，旧枚举不能再返回数据
    /// </summary>
    /// <returns>队列隔离验证任务</returns>
    [Fact]
    public async Task BufferedRefresh()
    {
        var candidates = new Candidates();
        var scanner = new RepositoryScanner(new([], [], Concurrency: 1), new(_root), candidates);
        await using var old = scanner
            .ScanAsync(Guid.NewGuid(), ["a", "b", "late"], [], new Sink(_ => { }), default)
            .GetAsyncEnumerator();
        Assert.True(await old.MoveNextAsync());
        await candidates.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var row = Assert.Single(await Run(scanner, ["new"]));
        Assert.False(await old.MoveNextAsync());
        Assert.Equal(row, Assert.Single(scanner.Current!.Results).Report.Scan);
    }

    /// <summary>
    /// 让第一轮在两次刷新之后才交出候选，验证快照与进度
    /// </summary>
    /// <returns>刷新竞态验证任务</returns>
    [Fact]
    public async Task LateDiscovery()
    {
        var delayed = new Candidates();
        var scanner = new RepositoryScanner(store: new(_root), discovery: delayed);
        var first = Run(scanner, ["late"]);
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Single(await Run(scanner, ["second"]));
            var row = Assert.Single(await Run(scanner, ["third"]));
            delayed.Release.SetResult();
            Assert.Empty(await first);
            Assert.Equal(row.ScanId, scanner.Current!.Progress.ScanId);
            Assert.Equal("third", Assert.Single(scanner.Current.Results).Report.Scan.CandidatePath);
            Assert.Equal(ScanStage.Completed, scanner.Current.Progress.Stage);
        }
        finally
        {
            delayed.Release.TrySetResult();
        }
    }

    /// <summary>
    /// 暂停后恢复首项，再取消等待中的后续项
    /// </summary>
    /// <returns>验证增量交付和取消范围的任务</returns>
    [Fact]
    public async Task PauseAndCancel()
    {
        var scanner = new RepositoryScanner(
            new([], [], Concurrency: 1),
            new(_root),
            new Candidates()
        );
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new Sink(p =>
        {
            if (p.Stage == ScanStage.Discovery)
            {
                scanner.Pause();
                paused.SetResult();
            }
        });
        await using var stream = scanner
            .ScanAsync(Guid.NewGuid(), ["one", "late"], [], progress, default)
            .GetAsyncEnumerator();
        var first = stream.MoveNextAsync().AsTask();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(first.IsCompleted);
        scanner.Resume();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        scanner.Pause();
        scanner.Cancel();
        Assert.False(await stream.MoveNextAsync());
        Assert.Equal(ScanStage.Cancelled, scanner.Current!.Progress.Stage);
        Assert.Equal(Completeness.Partial, scanner.Current.Coverage);
        Assert.Single(scanner.Current.Results);
        Assert.NotEmpty(scanner.Current.Totals.Logical.Gaps);
    }
    #endregion

    #region 离线扫描
    /// <summary>
    /// 限制多库同时读取数量，并验证显式启用的离线完整性分析可回传
    /// </summary>
    /// <returns>四个空裸库的并发扫描任务</returns>
    [Fact]
    public async Task BoundedAnalysis()
    {
        for (int i = 0; i < 4; i++)
        {
            var bare = Folder("bare" + i);
            Folder($"bare{i}\\objects");
            Folder($"bare{i}\\refs");
            File.WriteAllText(Path.Join(bare, "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(
                Path.Join(bare, "config"),
                "[core]\nrepositoryformatversion = 0\nbare = true\n"
            );
        }
        int active = 0,
            excess = 0;
        var progress = new Sink(p =>
        {
            if (p.Stage == ScanStage.Identification && Interlocked.Increment(ref active) > 2)
                Interlocked.Increment(ref excess);
            if (p.Stage == ScanStage.Diagnosis)
                Interlocked.Decrement(ref active);
        });
        var scanner = new RepositoryScanner(new([], [], Concurrency: 2, Fsck: true), new(_root));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rows = await scanner
            .ScanAsync(Guid.NewGuid(), [_root], [], progress, timeout.Token)
            .ToListAsync();
        Assert.Equal(4, rows.Count);
        Assert.Equal(0, active);
        Assert.Equal(0, excess);
        Assert.All(scanner.Current!.Results, x => Assert.Equal(0, x.Report.UnreachableObjects));
    }

    /// <summary>
    /// 同一公共目录仅交付一次，保留每个工作树及独立失败项
    /// </summary>
    /// <returns>真实本地只读流水线验证任务</returns>
    [Fact]
    public async Task SharedTrees()
    {
        var main = Folder("main");
        var git = Folder(@"main\.git");
        Folder(@"main\.git\objects");
        Folder(@"main\.git\refs");
        File.WriteAllText(Path.Join(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(
            Path.Join(git, "config"),
            "[core]\nrepositoryformatversion = 0\nbare = false\n"
        );
        var linked = Folder("linked");
        var admin = Folder(@"main\.git\worktrees\second");
        File.WriteAllText(Path.Join(linked, ".git"), "gitdir: ../main/.git/worktrees/second\n");
        File.WriteAllText(Path.Join(admin, "commondir"), "../..\n");
        File.WriteAllText(
            Path.Join(admin, "gitdir"),
            Path.Join(linked, ".git").Replace('\\', '/') + "\n"
        );
        File.WriteAllText(Path.Join(admin, "HEAD"), new string('a', 40) + "\n");
        Folder(@"broken\.git");
        Folder(@"skip\.git");
        var scanner = new RepositoryScanner(
            new([], [], MinimumFreeBytes: long.MaxValue),
            new(_root)
        );
        var rows = await Run(scanner, [_root, main], [Path.Join(_root, "skip")]);
        Assert.Equal(2, rows.Count);
        var valid = Assert.Single(rows, x => x.Repository != null);
        Assert.Equal(2, valid.Worktrees.Count);
        Assert.Contains(valid.Diagnostics, d => d.Code == "BelowFreeSpaceThreshold");
        Assert.Contains(valid.Diagnostics, d => d.Code == "FsckUnverified");
        Assert.NotEmpty(valid.Measurements);
        Assert.Equal(Completeness.Partial, scanner.Current!.Totals.Logical.Size.State);
        Assert.Equal(3, scanner.Current.Progress.Processed);
        var log = File.ReadAllText(Path.Join(_root, "GitCacheCleaner", "scan.log"));
        Assert.Contains(valid.ScanId.ToString("N"), log);
        Assert.DoesNotContain(_root, log);
        Assert.DoesNotContain("broken", log);
        var rejected = new RepositoryScanner(
            new([], [], Git: Path.Join(_root, "git.exe")),
            new(_root)
        );
        var blocked = await Run(rejected, [_root], [Path.Join(_root, "skip")]);
        Assert.NotEmpty(blocked);
        Assert.All(blocked, r => Assert.Null(r.Repository));
        Assert.Null(ScanSettings.Active.Value);
    }

    /// <summary>
    /// 超出授权的候选抛错不影响后面的候选
    /// </summary>
    /// <returns>验证错误隔离的任务</returns>
    [Fact]
    public async Task IsolatedFailure()
    {
        var rows = await Run(
            new(store: new(_root), discovery: new Candidates()),
            ["invalid", "ok"]
        );
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Diagnostics.Any(d => d.Code == "ScanFailed"));
        Assert.Contains(rows, r => r.CandidatePath == "ok");
    }
    #endregion

    #region 隔离夹具
    /// <summary>
    /// 创建空布局目录
    /// </summary>
    /// <param name="relative">用例内部相对路径</param>
    /// <returns>目录绝对路径</returns>
    private string Folder(string relative) =>
        Directory.CreateDirectory(Path.Join(_root, relative)).FullName;

    /// <summary>
    /// 消费本轮增量结果并设定超时
    /// </summary>
    /// <param name="scanner">被测服务</param>
    /// <param name="roots">用例范围</param>
    /// <param name="excluded">排除项</param>
    /// <returns>实际交付的行</returns>
    private static async Task<List<RepositoryScan>> Run(
        RepositoryScanner scanner,
        string[] roots,
        string[]? excluded = null
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await scanner
            .ScanAsync(Guid.NewGuid(), roots, excluded ?? [], new Sink(_ => { }), timeout.Token)
            .ToListAsync();
    }
    #endregion

    #region 嵌套类型
    /// <summary>
    /// 同步进度接收器，避免线程池投递顺序影响断言
    /// </summary>
    /// <param name="receive">用例回调</param>
    private sealed class Sink(Action<ScanProgress> receive) : IProgress<ScanProgress>
    {
        #region Override IProgress<ScanProgress>
        /// <inheritdoc />
        public void Report(ScanProgress value) => receive(value);
        #endregion
    }

    /// <summary>
    /// 可控的模拟候选，不解析或访问磁盘
    /// </summary>
    private sealed class Candidates : IRepositoryDiscovery
    {
        #region Prop
        /// <summary>
        /// 通知旧轮已经进入等待
        /// </summary>
        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// 刻意推迟旧轮返回
        /// </summary>
        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        #endregion

        #region Override IRepositoryDiscovery
        /// <inheritdoc />
        public async IAsyncEnumerable<DiscoveryResult> DiscoverAsync(
            IReadOnlyList<string> roots,
            IReadOnlyList<string> exclusions,
            bool recursive,
            DiscoveryControl control,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            foreach (var path in roots)
            {
                if (path == "late" && roots.Count == 1)
                {
                    Started.SetResult();
                    await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (path == "late" && roots.Count > 1)
                {
                    Started.SetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                yield return new(
                    path,
                    null,
                    path == "invalid" ? null : new("Skip", path, "", [], true, "")
                );
            }
        }
        #endregion
    }
    #endregion
}
