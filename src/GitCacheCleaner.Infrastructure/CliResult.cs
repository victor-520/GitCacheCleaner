using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("GitCacheCleaner.IntegrationTests")]

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 保留只读进程的退出证据，异常或不完整的输出禁止参与解析
/// </summary>
/// <param name="ExitCode">未启动或无法确认退出时为空</param>
/// <param name="Elapsed">进程执行与读取耗时</param>
/// <param name="Output">已脱敏的标准输出</param>
/// <param name="Error">已脱敏的错误输出</param>
/// <param name="Failure">未取得完整结果的原因码</param>
public sealed record CliResult(
    int? ExitCode,
    TimeSpan Elapsed,
    string Output,
    string Error,
    string? Failure
)
{
    #region Prop
    /// <summary>
    /// 两条流均完整且命令执行成功时才允许消费结果
    /// </summary>
    public bool Complete => ExitCode == 0 && Failure == null;
    #endregion

    #region 进程监控
    /// <summary>
    /// 返回未启动进程的阻断原因
    /// </summary>
    /// <param name="reason">固定原因码</param>
    /// <returns>无进程输出的结果</returns>
    internal static CliResult Blocked(string reason) => new(null, TimeSpan.Zero, "", "", reason);

    /// <summary>
    /// 并行排空已启动进程的双流，超时或取消时终止只读进程树
    /// </summary>
    /// <param name="process">由调用方持有的只读进程</param>
    /// <param name="timeout">包含管道排空在内的等待上限</param>
    /// <param name="token">用户取消令牌</param>
    /// <returns>进程退出状态和受限输出</returns>
    internal static async Task<CliResult> CollectAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken token
    )
    {
        var watch = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(timeout);
        try
        {
            process.StandardInput.Close();
            var stdout = DrainAsync(process.StandardOutput.BaseStream, stop.Token);
            var stderr = DrainAsync(process.StandardError.BaseStream, stop.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(stop.Token))
                .WaitAsync(stop.Token)
                .ConfigureAwait(false);
            var (output, outFailure) = await stdout.ConfigureAwait(false);
            var (error, errFailure) = await stderr.ConfigureAwait(false);
            var failure = outFailure ?? errFailure;
            if (
                process.ExitCode != 0
                && error.Contains("detected dubious ownership", StringComparison.Ordinal)
            )
                failure = "UntrustedPath";
            else if (process.ExitCode != 0)
                failure ??= "NonZeroExit";
            return new(process.ExitCode, watch.Elapsed, output, error, failure);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            string reason =
                token.IsCancellationRequested ? "Cancelled"
                : stop.IsCancellationRequested ? "TimedOut"
                : "ReadFailed";
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                if (process.WaitForExit(2000))
                    return new(process.ExitCode, watch.Elapsed, "", "", reason);
            }
            catch (Exception kill)
                when (kill
                        is InvalidOperationException
                            or System.ComponentModel.Win32Exception
                            or AggregateException
                )
            {
                if (process.HasExited)
                    return new(process.ExitCode, watch.Elapsed, "", "", reason);
            }
            return new(null, watch.Elapsed, "", "", "TerminationUnknown");
        }
    }
    #endregion

    #region 输出保护
    /// <summary>
    /// 每条流最多保留 64 KiB，超限时丢弃整条流以免泄露凭据片段
    /// </summary>
    /// <param name="stream">进程输出管道</param>
    /// <param name="token">读取期限与取消信号</param>
    /// <returns>安全文本与不可用原因</returns>
    private static async Task<(string, string?)> DrainAsync(Stream stream, CancellationToken token)
    {
        var bytes = new byte[65537];
        int count = await stream
            .ReadAtLeastAsync(bytes, bytes.Length, false, token)
            .ConfigureAwait(false);
        if (count == bytes.Length)
        {
            await stream.CopyToAsync(Stream.Null, 8192, token).ConfigureAwait(false);
            return ("", "Truncated");
        }
        string value;
        try
        {
            value = new UTF8Encoding(false, true).GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException)
        {
            return ("", "InvalidEncoding");
        }
        if (
            Regex.IsMatch(
                value,
                @"(?i)://|@|authorization|bearer\s|password|passwd|token|secret|credential|api[-_]?key|gh[pousr]_|github_pat_|glpat-",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
            )
        )
            return ("[REDACTED]", "Redacted");
        return (value, null);
    }
    #endregion
}
