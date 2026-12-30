using System.Diagnostics;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Xunit;

namespace GitCacheCleaner.IntegrationTests;

/// <summary>
/// 使用本轮独立的空仓库和测试子进程验证只读边界
/// </summary>
public sealed class ReadOnlyCliTests
{
    #region 工具验证
    /// <summary>
    /// 自动定位和手选路径应指向同一实体，拒绝相对路径和仓库内同名工具
    /// </summary>
    /// <returns>工具来源验证任务</returns>
    [Fact]
    public async Task RequiresMachineInstallation()
    {
        var git = await ReadOnlyCli.ProbeAsync(ToolKind.Git);
        Assert.True(git.Verified, git.Evidence);
        Assert.NotNull(git.Executable.Id);
        var manual = await ReadOnlyCli.ProbeAsync(ToolKind.Git, git.Executable.Path);
        Assert.Equal(git.Executable, manual.Executable);
        Assert.True(manual.Verified);
        Assert.False((await ReadOnlyCli.ProbeAsync(ToolKind.Git, "git.exe")).Verified);
        Assert.False(
            (
                await ReadOnlyCli.ProbeAsync(
                    ToolKind.Git,
                    Path.Combine(AppContext.BaseDirectory, "git.exe")
                )
            ).Verified
        );
    }

    /// <summary>
    /// 可选工具存在时需有版本证据，缺失时不得声称可用
    /// </summary>
    /// <param name="kind">可选工具类别</param>
    /// <returns>可选探测验证任务</returns>
    [Theory]
    [InlineData(ToolKind.GitLfs)]
    [InlineData(ToolKind.GitSizer)]
    public async Task OptionalToolsReportEvidence(ToolKind kind)
    {
        var probe = await ReadOnlyCli.ProbeAsync(kind);
        Assert.Equal(probe.Verified, probe.Version != null);
        if (!probe.Verified)
            Assert.Equal("ToolUnavailable", probe.Evidence);
        if (
            kind == ToolKind.GitLfs
            && File.Exists(
                Path.Combine(
                    Path.GetDirectoryName(
                        (await ReadOnlyCli.ProbeAsync(ToolKind.Git)).Executable.Path
                    )!,
                    "git-lfs.exe"
                )
            )
        )
            Assert.True(probe.Verified, probe.Evidence);
    }
    #endregion

    #region 仓库隔离
    /// <summary>
    /// 原样传递含中文与命令元字符的路径，比较前后目录内容
    /// </summary>
    /// <returns>读取及快照比较任务</returns>
    [Fact]
    public async Task ReadsOnlySelectedRepository()
    {
        var path = Fixture(
            "[remote \"origin\"]\n url = https://example.invalid/local.git\n fetch = +refs/heads/*:refs/remotes/origin/*\n"
        );
        var before = Snapshot(path);
        var result = await ReadOnlyCli.ReadGitDirectoryAsync(AppContext.BaseDirectory, path);
        Assert.True(result.Complete, result.Failure + result.Error);
        Assert.Equal(Path.Combine(path, ".git"), Path.GetFullPath(result.Output.Trim()));
        Assert.Equal(before, Snapshot(path));
        Assert.Equal(
            "UntrustedPath",
            (await ReadOnlyCli.ReadGitDirectoryAsync(path + "2", path)).Failure
        );
        Assert.Equal(
            "UntrustedPath",
            (await ReadOnlyCli.ReadGitDirectoryAsync(path, path + @"\..\other")).Failure
        );
    }

    /// <summary>
    /// 未核实的 gitfile 不得跟随，也不能回退到父仓库
    /// </summary>
    /// <returns>路径边界验证任务</returns>
    [Fact]
    public async Task RejectsGitFile()
    {
        var root = Fixture();
        var child = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        File.WriteAllText(Path.Combine(child, ".git"), "gitdir: ../.git");
        var result = await ReadOnlyCli.ReadGitDirectoryAsync(root, child);
        Assert.Equal("UntrustedPath", result.Failure);
        Assert.Null(result.ExitCode);
    }

    /// <summary>
    /// 未授权的共享存储与重定向一律在派发前跳过
    /// </summary>
    /// <param name="entry">模拟的存储重定向文件</param>
    /// <returns>拒绝读取验证任务</returns>
    [Theory]
    [InlineData("commondir")]
    [InlineData(@"objects\info\alternates")]
    public async Task SkipsExternalStorage(string entry)
    {
        var path = Fixture();
        var target = Path.Combine(path, ".git", entry);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "../outside");
        var result = await ReadOnlyCli.ReadGitDirectoryAsync(path, path);
        Assert.Equal("UnsafeConfig", result.Failure);
        Assert.Null(result.ExitCode);
    }

    /// <summary>
    /// 启动前取消不得访问工具或候选路径
    /// </summary>
    /// <returns>预取消验证任务</returns>
    [Fact]
    public async Task SkipsCancelledRequest()
    {
        var result = await ReadOnlyCli.ReadGitDirectoryAsync(
            "invalid",
            "invalid",
            token: new CancellationToken(true)
        );
        Assert.Equal("Cancelled", result.Failure);
        Assert.Null(result.ExitCode);
        Assert.Equal(TimeSpan.Zero, result.Elapsed);
    }

    /// <summary>
    /// 验证危险配置在进入工作区前被拒绝
    /// </summary>
    /// <param name="extra">模拟不受信任的配置</param>
    /// <returns>预检及快照比较任务</returns>
    [Theory]
    [InlineData("[include]\n path = ../outside")]
    [InlineData("[core]\n fsmonitor = !never")]
    [InlineData("[core]\n hooksPath = scripts")]
    [InlineData("[filter \"custom\"]\n process = never")]
    [InlineData("[remote \"origin\"]\n promisor = true")]
    [InlineData("[credential]\n helper = !never")]
    [InlineData("[safe]\n directory = *")]
    public async Task RejectsUnsafeConfig(string extra)
    {
        var path = Fixture(extra);
        var before = Snapshot(path);
        var result = await ReadOnlyCli.ReadGitDirectoryAsync(path, path);
        Assert.Equal("UnsafeConfig", result.Failure);
        Assert.Null(result.ExitCode);
        Assert.Equal(before, Snapshot(path));
    }

    /// <summary>
    /// 只在测试子进程模拟所有者不一致，验证原生 Git 拒绝及错误分类
    /// </summary>
    /// <returns>所有权拒绝验证任务</returns>
    [Fact]
    public async Task HonorsSafeDirectory()
    {
        var path = Fixture();
        Assert.Null(CliTrust.Check(path, path));
        var git = await ReadOnlyCli.ProbeAsync(ToolKind.Git);
        var info = ReadOnlyCli.StartInfo(git.Executable.Path, ToolKind.Git, path);
        Assert.False(info.UseShellExecute);
        Assert.Contains(path, info.ArgumentList);
        Assert.DoesNotContain("GIT_DIR", info.Environment.Keys);
        Assert.Equal("0", info.Environment["GIT_OPTIONAL_LOCKS"]);
        Assert.Equal("1", info.Environment["GIT_NO_LAZY_FETCH"]);
        Assert.Equal("0", info.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("", info.Environment["GIT_ALLOW_PROTOCOL"]);
        info.Environment["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1";
        using var process = Process.Start(info)!;
        var result = await CliResult.CollectAsync(process, TimeSpan.FromSeconds(10), default);
        Assert.Equal(128, result.ExitCode);
        Assert.Equal("UntrustedPath", result.Failure);
    }

    /// <summary>
    /// 仅在项目内的本轮测试输出目录创建无对象、无提交的最小仓库
    /// </summary>
    /// <param name="extra">附加的配置文本</param>
    /// <returns>独立工作区路径</returns>
    private static string Fixture(string extra = "")
    {
        var root = AppContext.BaseDirectory.TrimEnd('\\');
        Assert.True(CliTrust.Local(root));
        var path = Path.Combine(root, "中文 空格 & (x) %PATH% ! " + Guid.NewGuid().ToString("N"));
        var git = Path.Combine(path, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        Directory.CreateDirectory(Path.Combine(git, "refs"));
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(
            Path.Combine(git, "config"),
            "[core]\n repositoryformatversion = 0\n bare = false\n" + extra
        );
        return path;
    }

    /// <summary>
    /// 核对夹具内目录项、文件内容与修改时间
    /// </summary>
    /// <param name="path">本轮工作区</param>
    /// <returns>按路径排序的快照</returns>
    private static string[] Snapshot(string path) =>
        Directory
            .EnumerateFileSystemEntries(
                path,
                "*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                }
            )
            .Order()
            .Select(p =>
                p + File.GetLastWriteTimeUtc(p).Ticks + (File.Exists(p) ? File.ReadAllText(p) : "")
            )
            .ToArray();
    #endregion

    #region 进程保护
    /// <summary>
    /// 两条流超限时仍能正常退出，且不保留可能含秘密的前缀
    /// </summary>
    /// <returns>管道压力测试任务</returns>
    [Fact]
    public async Task DrainsBothStreams()
    {
        using var child = StartChild(
            "[Console]::Out.Write(('a'*1048576));[Console]::Error.Write(('b'*1048576))"
        );
        var result = await CliResult.CollectAsync(child, TimeSpan.FromSeconds(15), default);
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.Complete);
        Assert.Equal("Truncated", result.Failure);
        Assert.Empty(result.Output + result.Error);
    }

    /// <summary>
    /// 非零退出保留退出码，双流均不得出现凭据
    /// </summary>
    /// <returns>脱敏验证任务</returns>
    [Fact]
    public async Task MasksBothStreams()
    {
        using var child = StartChild(
            "[Console]::Out.Write('https://user:fake@example.invalid');[Console]::Error.Write('Authorization: Bearer fake');exit 23"
        );
        var result = await CliResult.CollectAsync(child, TimeSpan.FromSeconds(15), default);
        Assert.Equal(23, result.ExitCode);
        Assert.Equal("[REDACTED]", result.Output);
        Assert.Equal("[REDACTED]", result.Error);
        Assert.False(result.Complete);
    }

    /// <summary>
    /// 取消和超时都需终止已启动的测试进程
    /// </summary>
    /// <param name="cancel">是否由用户取消触发</param>
    /// <returns>退出验证任务</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopsChild(bool cancel)
    {
        using var child = StartChild("[Threading.Thread]::Sleep(30000)");
        using var stop = new CancellationTokenSource();
        if (cancel)
            stop.CancelAfter(200);
        var result = await CliResult.CollectAsync(
            child,
            TimeSpan.FromMilliseconds(cancel ? 10000 : 200),
            stop.Token
        );
        Assert.Equal(cancel ? "Cancelled" : "TimedOut", result.Failure);
        Assert.True(child.HasExited);
        Assert.False(result.Complete);
    }

    /// <summary>
    /// 仅测试程序集使用固定的本机脚本模拟进程输出和阻塞
    /// </summary>
    /// <param name="script">用例内的常量脚本</param>
    /// <returns>由测试释放的子进程</returns>
    private static Process StartChild(string script)
    {
        var info = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")
        )
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        return Process.Start(info)!;
    }
    #endregion
}
