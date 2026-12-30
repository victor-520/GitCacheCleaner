using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 为受信任的本地目录提供固定的离线查询，调用方不能传入命令参数
/// </summary>
public static class ReadOnlyCli
{
    #region 工具探测与仓库查询
    /// <summary>
    /// 验证版本命令，Git 还需实际接受禁止懒加载及可选锁的选项
    /// </summary>
    /// <param name="tool">工具种类</param>
    /// <param name="selected">手选的安装程序路径，省略时自动定位</param>
    /// <param name="token">取消探测</param>
    /// <returns>仅对应本次探测功能的证据</returns>
    public static async Task<ToolCapability> ProbeAsync(
        ToolKind tool,
        string? selected = null,
        CancellationToken token = default
    )
    {
        var (capability, _) = await ExecuteAsync(tool, selected, null, null, token)
            .ConfigureAwait(false);
        return capability;
    }

    /// <summary>
    /// 在用户批准的范围内读取普通仓库的 Git 目录
    /// </summary>
    /// <param name="trustedRoot">用户明确授权的本地根目录</param>
    /// <param name="repository">待检查的工作区绝对路径</param>
    /// <param name="selected">手选 Git 路径，省略时自动定位</param>
    /// <param name="token">取消读取</param>
    /// <returns>只有完整成功时标准输出才可用于定位</returns>
    public static async Task<CliResult> ReadGitDirectoryAsync(
        string trustedRoot,
        string repository,
        string? selected = null,
        CancellationToken token = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        var (_, result) = await ExecuteAsync(
                ToolKind.Git,
                selected,
                Path.TrimEndingDirectorySeparator(trustedRoot),
                Path.TrimEndingDirectorySeparator(repository),
                token
            )
            .ConfigureAwait(false);
        return result;
    }
    #endregion

    #region 只读派发
    /// <summary>
    /// 保持同一工具句柄直到查询结束，避免复用过期的探测结果
    /// </summary>
    /// <param name="tool">白名单工具</param>
    /// <param name="selected">可选的手选路径</param>
    /// <param name="root">授权根目录，仅探测时为空</param>
    /// <param name="repository">探测后需要读取的工作区</param>
    /// <param name="token">取消本轮派发</param>
    /// <returns>工具证据和最后一个步骤的结果</returns>
    private static async Task<(ToolCapability, CliResult)> ExecuteAsync(
        ToolKind tool,
        string? selected,
        string? root,
        string? repository,
        CancellationToken token
    )
    {
        var location = new StorageLocation("", null);
        string feature =
            tool == ToolKind.Git ? "VersionWithoutLazyFetchOrOptionalLocks" : "Version";
        (ToolCapability, CliResult) Skip(string reason) =>
            (
                new(tool, location, null, feature, false, reason, DateTimeOffset.UtcNow),
                CliResult.Blocked(reason)
            );
        if (token.IsCancellationRequested)
            return Skip("Cancelled");
        string failure = "ToolUnavailable";
        try
        {
            string? exe = CliTrust.Locate(tool, selected);
            if (exe == null)
                return Skip(failure);
            using var file = File.OpenRead(exe);
            location = new(exe, CliTrust.Identity(file));
            if (location.Id == null)
                return Skip("ToolChanged");
            var probe = await RunAsync(StartInfo(exe, tool, null), token).ConfigureAwait(false);
            var pattern = tool switch
            {
                ToolKind.Git => @"^git version (\d+\.\d+\.\d+\.windows\.\d+)$",
                ToolKind.GitLfs => @"^git-lfs/(\d+\.\d+\.\d+)(?:\s|$)",
                _ => @"^git-sizer version (\d+\.\d+\.\d+)(?:\s|$)",
            };
            var match = Regex.Match(probe.Output.Trim(), pattern, RegexOptions.NonBacktracking);
            if (!probe.Complete || !match.Success)
            {
                var reason = probe.Failure ?? "UnsupportedVersion";
                return (Skip(reason).Item1, probe with { Failure = reason });
            }
            var capability = new ToolCapability(
                tool,
                location,
                match.Groups[1].Value,
                feature,
                true,
                "VersionProbePassed",
                DateTimeOffset.UtcNow
            );
            if (repository == null)
                return (capability, probe);
            failure = "UntrustedPath";
            if (CliTrust.Check(root!, repository) is { } blocked)
                return (capability, CliResult.Blocked(blocked));
            failure = "UnsafeConfig";
            using var config = File.OpenRead(Path.Combine(repository, ".git", "config"));
            if (!CliTrust.SafeConfig(config))
                return (capability, CliResult.Blocked(failure));
            failure = "LaunchFailed";
            return (
                capability,
                await RunAsync(StartInfo(exe, tool, repository), token).ConfigureAwait(false)
            );
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or Win32Exception
                        or System.Security.SecurityException
                        or NotSupportedException
            )
        {
            return Skip(failure);
        }
    }

    /// <summary>
    /// 使用系统目录启动，Git 经独立参数进入指定工作区，禁止继承用户环境
    /// </summary>
    /// <param name="exe">已核验的程序</param>
    /// <param name="tool">固定的探测命令类型</param>
    /// <param name="repository">仅 Git 目录查询需要的工作区</param>
    /// <returns>隔离的启动参数</returns>
    internal static ProcessStartInfo StartInfo(string exe, ToolKind tool, string? repository)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var env = info.Environment;
        env.Clear();
        env["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        env["PATH"] = Path.GetDirectoryName(exe) + ";" + Environment.SystemDirectory;
        env["LC_ALL"] = "C";
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = "NUL";
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_OPTIONAL_LOCKS"] = "0";
        env["GIT_NO_LAZY_FETCH"] = "1";
        env["GIT_ALLOW_PROTOCOL"] = "";
        env["GIT_LFS_SKIP_SMUDGE"] = "1";
        env["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(repository ?? info.WorkingDirectory);
        var args = info.ArgumentList;
        if (tool == ToolKind.Git)
        {
            foreach (
                var arg in new[]
                {
                    "--no-pager",
                    "--no-lazy-fetch",
                    "--no-optional-locks",
                    "-c",
                    "core.fsmonitor=false",
                    "-c",
                    "core.hooksPath=NUL",
                    "-c",
                    "credential.helper=",
                    "-c",
                    "maintenance.auto=false",
                    "-c",
                    "gc.auto=0",
                }
            )
                args.Add(arg);
            if (repository != null)
            {
                args.Add("-C");
                args.Add(repository);
                args.Add("rev-parse");
                args.Add("--absolute-git-dir");
                return info;
            }
        }
        args.Add(tool == ToolKind.GitLfs ? "version" : "--version");
        return info;
    }

    /// <summary>
    /// 在启动前最后检查取消信号
    /// </summary>
    /// <param name="info">由白名单生成的启动参数</param>
    /// <param name="token">取消信号</param>
    /// <returns>限时采集结果</returns>
    private static async Task<CliResult> RunAsync(ProcessStartInfo info, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return CliResult.Blocked("Cancelled");
        using var process = Process.Start(info);
        return process == null
            ? CliResult.Blocked("LaunchFailed")
            : await CliResult
                .CollectAsync(process, TimeSpan.FromSeconds(10), token)
                .ConfigureAwait(false);
    }
    #endregion
}
