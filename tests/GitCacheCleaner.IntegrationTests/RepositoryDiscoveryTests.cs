using System.Diagnostics;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Xunit;

namespace GitCacheCleaner.IntegrationTests;

/// <summary>
/// 在测试输出下独立生成目录标记，不初始化仓库或改动设备权限
/// </summary>
public sealed class RepositoryDiscoveryTests : IDisposable
{
    #region Field
    /// <summary>
    /// 每个用例独占的目录
    /// </summary>
    private readonly string _root = Path.Join(
        AppContext.BaseDirectory,
        Guid.NewGuid().ToString("N")
    );

    /// <summary>
    /// 按创建逆序收回本用例生成的普通文件和空目录
    /// </summary>
    private readonly Stack<FileSystemInfo> _created = new();
    #endregion


    #region Ctor
    /// <summary>
    /// 确认输出路径无链接后创建隔离根
    /// </summary>
    public RepositoryDiscoveryTests()
    {
        Assert.True(CliTrust.Local(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)));
        Assert.False(Path.Exists(_root));
        _created.Push(Directory.CreateDirectory(_root));
    }
    #endregion


    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        while (_created.TryPop(out var item))
        {
            Assert.StartsWith(_root, item.FullName);
            Assert.True(CliTrust.Local(item.FullName));
            item.Delete();
        }
    }
    #endregion


    #region 候选与剪枝
    /// <summary>
    /// 同一工作区只返回一次，保留嵌套的子模块和关联工作树线索
    /// </summary>
    /// <returns>多种标记的发现验证任务</returns>
    [Fact]
    public async Task FindsNestedMarkersWithoutReadingTargets()
    {
        var git = Folder(_root, ".git");
        Folder(Folder(git, "objects"), ".git");
        var module = Folder(_root, "模块");
        Marker(module, ".git", "gitdir: ../.git/modules/demo");
        var linked = Folder(_root, "工作树");
        Marker(linked, ".git", "gitdir: ../.git/worktrees/demo");
        var bare = Folder(_root, "镜像.git");
        Marker(bare, "HEAD", "ref: refs/heads/main");
        Folder(bare, "refs");
        var objects = Folder(bare, "objects");
        Folder(Folder(objects, "pack"), ".git");
        var results = await Scan([_root, _root + @"\.", module]);
        Assert.Equal(4, results.Count);
        var kinds = results.ToDictionary(r => r.Path, r => r.Kind);
        Assert.Equal(CandidateKind.GitDirectory, kinds[_root]);
        Assert.Equal(CandidateKind.GitFile, kinds[module]);
        Assert.Equal(CandidateKind.GitFile, kinds[linked]);
        Assert.Equal(CandidateKind.Bare, kinds[bare]);
        Assert.All(await Scan([git, objects]), r => Assert.Equal("UntrustedPath", r.Issue?.Code));
        Assert.Equal(_root, Assert.Single(await Scan([_root], recursive: false)).Path);
    }

    /// <summary>
    /// 空目录没有候选，中文长路径和同前缀兄弟目录不受排除项误伤
    /// </summary>
    /// <returns>排除边界验证任务</returns>
    [Fact]
    public async Task HonorsExclusionsAcrossOverlappingRoots()
    {
        Assert.Empty(await Scan([_root]));
        var skip = Folder(_root, "skip");
        var child = Folder(skip, "child");
        Folder(child, ".git");
        var keep = Folder(_root, "skip2");
        while (keep.Length < 280)
            keep = Folder(keep, "中文 长路径测试目录");
        Folder(keep, ".git");
        Assert.Equal(
            keep,
            Assert.Single(await Scan([_root, child], [skip.ToUpperInvariant() + "\\"])).Path
        );
        Assert.Empty(await Scan([keep], [Path.Join(keep, ".git")]));
        Assert.Equal(
            "InvalidExclusion",
            Assert.Single(await Scan([_root], ["relative"])).Issue?.Code
        );
    }

    /// <summary>
    /// 盘根、网络路径和设备路径在枚举前被拒绝
    /// </summary>
    /// <returns>扫描范围验证任务</returns>
    [Fact]
    public async Task RejectsUnsafeRoots()
    {
        var results = await Scan(
            [Path.GetPathRoot(_root)!, @"\\invalid\share", @"\\?\C:\data", ".", @"C:\"]
        );
        Assert.Equal(5, results.Count);
        Assert.All(results, r => Assert.Equal("UntrustedPath", r.Issue?.Code));
    }

    /// <summary>
    /// 真实目录联接指回自身，递归与直接指定链接下级均不能进入
    /// </summary>
    /// <returns>联接边界验证任务</returns>
    [Fact]
    public async Task SkipsJunctionCycle()
    {
        var child = Folder(_root, "child");
        Folder(child, ".git");
        var loop = Path.Join(_root, "loop");
        using var process = Process.Start(
            new ProcessStartInfo(
                Path.Join(Environment.SystemDirectory, "cmd.exe"),
                "/d /c mklink /J loop ."
            )
            {
                WorkingDirectory = _root,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        )!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            Assert.Equal(child, Assert.Single(await Scan([_root])).Path);
            Assert.Equal(
                "UntrustedPath",
                Assert.Single(await Scan([Path.Join(loop, "child")])).Issue?.Code
            );
        }
        finally
        {
            Assert.True(File.GetAttributes(loop).HasFlag(FileAttributes.ReparsePoint));
            Directory.Delete(loop);
        }
    }
    #endregion


    #region 故障与进度控制
    /// <summary>
    /// 枚举中途断盘或拒绝访问，仍返回后续根的结果
    /// </summary>
    /// <param name="denied">是否模拟权限拒绝</param>
    /// <returns>局部故障验证任务</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuesAfterReadFailure(bool denied)
    {
        var bad = Folder(_root, "bad");
        var good = Folder(_root, "good");
        Folder(good, ".git");
        IEnumerable<FileSystemInfo> Read(string path)
        {
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
                yield return item;
            if (path == bad)
                throw denied ? new UnauthorizedAccessException() : new DriveNotFoundException();
        }
        var results = await new RepositoryDiscovery(Read)
            .DiscoverAsync([bad, good], [], true, new())
            .ToListAsync();
        Assert.Equal(denied ? "AccessDenied" : "StorageUnavailable", results[0].Issue?.Code);
        Assert.Equal(good, results[1].Path);
    }

    /// <summary>
    /// 逐项消费时可以暂停、恢复，再次暂停后取消无需唤醒
    /// </summary>
    /// <returns>异步流控制验证任务</returns>
    [Fact]
    public async Task PausesResumesAndCancelsBetweenCandidates()
    {
        Folder(_root, ".git");
        Folder(Folder(_root, "nested"), ".git");
        using var stop = new CancellationTokenSource();
        var control = new DiscoveryControl();
        control.Pause();
        await using var stream = new RepositoryDiscovery()
            .DiscoverAsync([_root], [], true, control, stop.Token)
            .GetAsyncEnumerator();
        var first = stream.MoveNextAsync().AsTask();
        Assert.False(first.IsCompleted);
        control.Resume();
        Assert.True(await first);
        Assert.Equal(_root, stream.Current.Path);
        control.Pause();
        var second = stream.MoveNextAsync().AsTask();
        Assert.False(second.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }
    #endregion


    #region 隔离夹具
    /// <summary>
    /// 收集当前用例发现的所有候选和诊断
    /// </summary>
    /// <param name="roots">指定扫描目录</param>
    /// <param name="exclude">可选排除项</param>
    /// <param name="recursive">是否包含下级目录</param>
    /// <returns>本轮发现结果</returns>
    private static async Task<List<DiscoveryResult>> Scan(
        string[] roots,
        string[]? exclude = null,
        bool recursive = true
    ) =>
        await new RepositoryDiscovery()
            .DiscoverAsync(roots, exclude ?? [], recursive, new())
            .ToListAsync();

    /// <summary>
    /// 创建并登记单层测试目录
    /// </summary>
    /// <param name="parent">用例内已创建的父目录</param>
    /// <param name="name">子目录名</param>
    /// <returns>目录绝对路径</returns>
    private string Folder(string parent, string name)
    {
        var directory = Directory.CreateDirectory(Path.Join(parent, name));
        _created.Push(directory);
        return directory.FullName;
    }

    /// <summary>
    /// 写入仅供发现的模拟标记
    /// </summary>
    /// <param name="parent">用例目录</param>
    /// <param name="name">标记文件名</param>
    /// <param name="text">模拟引用内容</param>
    private void Marker(string parent, string name, string text)
    {
        var file = new FileInfo(Path.Join(parent, name));
        File.WriteAllText(file.FullName, text);
        _created.Push(file);
    }
    #endregion
}
