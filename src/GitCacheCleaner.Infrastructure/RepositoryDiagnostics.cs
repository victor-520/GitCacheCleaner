using System.ComponentModel;
using System.Numerics;
using GitCacheCleaner.Core;
using static GitCacheCleaner.Core.StorageCategory;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 复核计量快照的身份后逐树诊断，深度查询默认关闭
/// </summary>
/// <param name="trustedRoot">已授权的本地根目录</param>
/// <param name="exclusions">禁止进入的目录</param>
public sealed class RepositoryDiagnostics(string trustedRoot, IReadOnlyList<string> exclusions)
{
    #region 风险诊断
    /// <summary>
    /// 保留已有诊断，独立记录可选检查的缺口，不提供写入许可
    /// </summary>
    /// <param name="scan">身份解析及空间测量后的快照</param>
    /// <param name="fsck">请求离线完整性检查</param>
    /// <param name="sizer">请求历史规模分析</param>
    /// <param name="token">停止本次诊断</param>
    /// <returns>工作树状态、风险及可选统计</returns>
    public async Task<RiskReport> ReadAsync(
        RepositoryScan scan,
        bool fsck = false,
        bool sizer = false,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        var risks = scan.Diagnostics.ToList();
        var trees = scan
            .Worktrees.Select(t =>
                t with
                {
                    HasStagedChanges = null,
                    HasUnstagedChanges = null,
                    HasUntrackedFiles = null,
                }
            )
            .ToArray();
        HistorySize? history = null;
        int? unreachable = null;
        var path = scan.CandidatePath;
        void Issue(string code, string reason, string advice, bool blocks = true) =>
            risks.Add(Risk(code, path, reason, advice, blocks));
        try
        {
            using var scope = new RepositoryScope(
                Path.TrimEndingDirectorySeparator(trustedRoot),
                exclusions.Select(Path.TrimEndingDirectorySeparator).ToArray()
            );
            var repo = scan.Repository ?? throw new InvalidDataException();
            var common = repo.CommonDirectory.Path;
            scope.Open(Path.Join(common, "config"));
            var current = await new RepositoryReader(trustedRoot, exclusions)
                .ReadAsync(scan.ScanId, path, token)
                .ConfigureAwait(false);
            if (
                current.Repository is not { } verified
                || verified.CommonDirectory != repo.CommonDirectory
                || verified.Objects != repo.Objects
                || verified.IsBare != repo.IsBare
                || !current.Worktrees.SequenceEqual(trees)
            )
                throw new InvalidDataException();
            foreach (var item in current.Diagnostics)
                if (
                    !risks.Any(r =>
                        r.Code == item.Code && r.Scope == item.Scope && r.Evidence == item.Evidence
                    )
                )
                    risks.Add(item);
            if (Space(verified, scan.Measurements) is { } space)
                risks.Add(space);
            if (trees.Length == 0 && verified.IsBare)
                Issue("Bare", "裸库不适用工作区检查", "单独核对引用与备份", false);
            CheckDirectory(scope, common, risks, trees, token);
            if (verified.Alternates.Count != 0)
                throw new InvalidDataException();
            var probe = await ReadOnlyCli
                .ProbeAsync(ToolKind.Git, token: token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!probe.Verified)
                throw new InvalidDataException();
            var git = probe.Executable.Path;
            using var handle = File.OpenRead(git);
            if (CliTrust.Identity(handle) != probe.Executable.Id)
                throw new InvalidDataException();

            async Task<CliResult> Query(string location, DiagnosticQuery query)
            {
                try
                {
                    var result = await ReadOnlyCli
                        .DiagnoseAsync(git, location, query, token)
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception error) when (Unavailable(error))
                {
                    return CliResult.Blocked("Unavailable");
                }
            }
            var stash = await Query(path, DiagnosticQuery.Stash).ConfigureAwait(false);
            if (
                !stash.Complete
                || stash.Error.Length != 0
                || stash.Output.Trim() is not ("" or "refs/stash")
            )
                Issue("IncompleteState", "无法核实 stash 引用", "检查引用及访问权限");
            else if (stash.Output.Length > 0)
                Issue("LocalChanges", "存在仓库共享的 stash", "保留 stash 并核实独立备份", false);
            for (int i = 0; i < trees.Length; i++)
            {
                var tree = trees[i];
                try
                {
                    CheckDirectory(scope, tree.Root.Path, null, trees, token);
                    var status = await Query(tree.Root.Path, DiagnosticQuery.Status)
                        .ConfigureAwait(false);
                    if (!status.Complete || status.Error.Length != 0)
                    {
                        risks.Add(
                            Risk(
                                status.Failure == "NonZeroExit"
                                    ? "VerificationFailed"
                                    : "IncompleteState",
                                tree.Root.Path,
                                "状态读取失败，索引或对象可能不完整",
                                "检查索引、HEAD 和对象可读性"
                            )
                        );
                        continue;
                    }
                    trees[i] = ParseStatus(tree, status.Output, risks);
                }
                catch (Exception error) when (Unavailable(error))
                {
                    risks.Add(
                        Risk(
                            "IncompleteState",
                            tree.Root.Path,
                            "无法完整核查工作树",
                            "检查路径边界、权限和分支状态"
                        )
                    );
                }
            }
            if (verified.IsPartialClone == false && verified.IsShallow == false && (fsck || sizer))
            {
                if (fsck)
                {
                    var check = await Query(path, DiagnosticQuery.Fsck).ConfigureAwait(false);
                    if (
                        check.Complete
                        && check
                            .Error.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .All(line =>
                                line.StartsWith(
                                    "notice: HEAD points to an unborn branch",
                                    StringComparison.Ordinal
                                )
                                || line.TrimEnd('\r') == "notice: No default references"
                            )
                    )
                    {
                        var lines = check.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        if (
                            lines.All(x =>
                                x.TrimEnd('\r').Split(' ')
                                    is [
                                        "unreachable",
                                        "commit"
                                        or "tree"
                                        or "blob"
                                        or "tag",
                                        var id,
                                    ]
                                && id.Length is 40 or 64
                                && id.All(char.IsAsciiHexDigit)
                            )
                        )
                            unreachable = lines.Length;
                    }
                    if (check.Failure == "NonZeroExit")
                        Issue(
                            "VerificationFailed",
                            "fsck 失败，可能存在损坏或缺失对象",
                            "保护现有数据并人工核验对象和备份"
                        );
                    else if (unreachable == null)
                        Issue(
                            "IncompleteState",
                            "fsck 输出不完整或存在异常",
                            "检查工具输出限制和仓库完整性"
                        );
                }
                if (sizer)
                {
                    var result = await Query(common, DiagnosticQuery.Sizer).ConfigureAwait(false);
                    if (result.Complete && result.Error.Length == 0)
                        history = HistorySize.Parse(result.Output);
                    if (history == null)
                        Issue(
                            "SizerUnavailable",
                            result.Complete ? "历史统计格式异常" : "git-sizer 缺失或执行失败",
                            "核对可信工具及 JSON 版本，基础结果仍可查看",
                            false
                        );
                }
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
            Issue(
                "IncompleteState",
                "仓库身份、工具或存储边界无法复核",
                "核实授权路径、共享对象库与仓库状态后重新扫描"
            );
        }
        token.ThrowIfCancellationRequested();
        if (unreachable == null)
            Issue(
                "FsckUnverified",
                fsck ? "未能完成离线完整性检查" : "未请求完整性检查",
                "完整本地库可选用 fsck，部分或浅克隆仅展示已知信息",
                false
            );
        if (sizer && history == null && !risks.Any(r => r.Code == "SizerUnavailable"))
            Issue(
                "SizerUnavailable",
                "历史范围或路径未核实，已跳过规模统计",
                "仅对完整可信的本地库启用",
                false
            );
        return new(
            scan with
            {
                Worktrees = Array.AsReadOnly(trees),
                Diagnostics = risks.AsReadOnly(),
                Coverage = risks.Any(r => r.Code is "IncompleteState" or "VerificationFailed")
                    ? Completeness.Partial
                    : scan.Coverage,
            },
            history,
            unreachable
        );
    }

    /// <summary>
    /// 分类可降级的本地读取故障，取消继续向调用方传播
    /// </summary>
    /// <param name="error">读取异常</param>
    /// <returns>是否保留部分结果</returns>
    private static bool Unavailable(Exception error) =>
        error
            is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or ArgumentException
                or NotSupportedException
                or Win32Exception;

    /// <summary>
    /// 基础检查只约束维护动作，始终保留只读结果
    /// </summary>
    /// <param name="code">风险原因码</param>
    /// <param name="path">受影响范围</param>
    /// <param name="reason">不含原始命令输出的证据</param>
    /// <param name="advice">处理建议</param>
    /// <param name="blocks">是否暂缓维护</param>
    /// <returns>结构化风险</returns>
    private static Diagnostic Risk(
        string code,
        string path,
        string reason,
        string advice,
        bool blocks = true
    ) =>
        new(
            code,
            path,
            reason,
            [RepositoryAction.Compact, RepositoryAction.Expire, RepositoryAction.PruneLfs],
            blocks,
            advice
        );
    #endregion

    #region 工作树检查
    /// <summary>
    /// 派发前拒绝越界和重解析点，仅对管理目录识别操作标记和锁
    /// </summary>
    /// <param name="scope">本轮路径边界</param>
    /// <param name="root">管理目录或工作区</param>
    /// <param name="risks">管理目录的风险列表，工作区传空</param>
    /// <param name="trees">将操作标记对应到独立工作区</param>
    /// <param name="token">取消遍历</param>
    private static void CheckDirectory(
        RepositoryScope scope,
        string root,
        List<Diagnostic>? risks,
        IReadOnlyList<Worktree> trees,
        CancellationToken token
    )
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            scope.DirectoryAt(folder);
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                var attr = scope.Check(entry) ?? throw new IOException();
                var name = Path.GetFileName(entry);
                if (risks != null)
                {
                    var reason = name switch
                    {
                        "MERGE_HEAD" => "合并尚未完成",
                        "rebase-merge" or "rebase-apply" or "REBASE_HEAD" =>
                            "变基或补丁应用尚未完成",
                        "CHERRY_PICK_HEAD" or "sequencer" => "拣选或提交序列尚未完成",
                        "REVERT_HEAD" => "还原提交尚未完成",
                        "locked" or "gc.pid" => "存在工作树锁或维护进程标记",
                        _ when name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) =>
                            "存在 Git 锁文件",
                        _ => null,
                    };
                    if (reason != null)
                    {
                        var owner = trees.FirstOrDefault(t => t.GitDirectory.Path == folder);
                        if (
                            owner != null
                            || folder == root
                            || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
                        )
                            risks.Add(
                                Risk(
                                    "Busy",
                                    owner?.Root.Path ?? folder,
                                    reason,
                                    "等待操作结束并复核，保留锁和恢复记录"
                                )
                            );
                    }
                }
                if (!attr.HasFlag(FileAttributes.Directory))
                    continue;
                if (risks == null && name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    continue;
                // 状态命令忽略子模块，诊断不读取媒体内容和独立子模块仓库。
                if (risks != null && folder == root && name is "lfs" or "modules")
                    continue;
                pending.Push(entry);
            }
        }
    }

    /// <summary>
    /// 解析禁用重命名后的 NUL 分隔状态，只保留标志及本地跟踪差异
    /// </summary>
    /// <param name="tree">当前工作树身份</param>
    /// <param name="output">完整 porcelain v2 输出</param>
    /// <param name="risks">按工作树记录保护建议</param>
    /// <returns>三项状态均已核实的工作树</returns>
    internal static Worktree ParseStatus(Worktree tree, string output, List<Diagnostic> risks)
    {
        if (!output.EndsWith('\0'))
            throw new InvalidDataException();
        bool staged = false,
            unstaged = false,
            untracked = false,
            upstream = false,
            head = false,
            oid = false;
        long? ahead = null;
        foreach (var row in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (row.StartsWith("# branch.oid ", StringComparison.Ordinal))
                oid = row[13..] == (tree.CommitId ?? "(initial)");
            else if (row.StartsWith("# branch.head ", StringComparison.Ordinal))
                head = row.Length > 14;
            else if (row.StartsWith("# branch.upstream ", StringComparison.Ordinal))
                upstream = true;
            else if (row.StartsWith("# branch.ab +", StringComparison.Ordinal))
            {
                var parts = row[13..].Split(" -");
                if (
                    parts.Length != 2
                    || !long.TryParse(parts[0], out var count)
                    || count < 0
                    || !long.TryParse(parts[1], out var behind)
                    || behind < 0
                )
                    throw new InvalidDataException();
                ahead = count;
            }
            else if (row.StartsWith("? ", StringComparison.Ordinal))
                untracked = true;
            else if (row.Length > 5 && row[0] is '1' or 'u' && row[1] == ' ' && row[4] == ' ')
            {
                staged |= row[2] != '.';
                unstaged |= row[3] != '.';
            }
            else
                throw new InvalidDataException();
        }
        if (!head || !oid)
            throw new InvalidDataException();
        void Local(string reason, string advice, bool blocks = true) =>
            risks.Add(Risk("LocalChanges", tree.Root.Path, reason, advice, blocks));
        if (staged)
            Local("存在已暂存变更", "先核实并保存索引中的变更");
        if (unstaged)
            Local("存在未暂存变更", "先保存工作文件并复核差异");
        if (untracked)
            Local("存在未跟踪文件", "单独备份未跟踪文件");
        if (!upstream)
            Local("无上游，无法判断本地领先情况", "核实本地提交是否另有备份", false);
        else
        {
            Local("本地跟踪引用可能过时", "离线比较不能证明远端已备份", false);
            if (ahead == null)
                Local("无法比较上游引用", "核对跟踪分支和本地历史", false);
            else if (ahead > 0)
                Local($"本地领先 {ahead} 个提交", "保留本地提交并核实独立备份", false);
        }
        return tree with
        {
            HasStagedChanges = staged,
            HasUnstagedChanges = unstaged,
            HasUntrackedFiles = untracked,
        };
    }
    #endregion


    #region 空间预算
    /// <summary>
    /// 按对象逻辑量向上取整估算对象卷预算，临时卷仍需写前复核
    /// </summary>
    /// <param name="repo">对象及卷归属</param>
    /// <param name="rows">同轮测量明细</param>
    /// <returns>缺测或低于预算时阻止 Git 维护</returns>
    internal static Diagnostic? Space(RepositoryIdentity repo, IReadOnlyList<Measurement> rows)
    {
        BigInteger? Read(StorageCategory category)
        {
            var location = category == VolumeFree ? repo.CommonDirectory : repo.Objects;
            var values = rows.Where(x => x.Storage == location && x.Category == category).ToArray();
            return values.Length == 1 && values[0].Logical.State == Completeness.Known
                ? values[0].Logical.Bytes
                : null;
        }
        var total = Read(LooseObjects) + Read(PackedObjects) + Read(OtherObjects);
        var required = (total * 3 + 1) / 2 + 512 * 1024 * 1024;
        var free = Read(VolumeFree);
        if (required != null && free >= required)
            return null;
        return new(
            "InsufficientSpace",
            repo.Objects.Path,
            $"对象卷预计需要 {required?.ToString() ?? "未知"} 字节，可用 {free?.ToString() ?? "未知"} 字节",
            [RepositoryAction.Compact, RepositoryAction.Expire],
            true,
            "补全计量并核实对象卷与临时卷余量"
        );
    }
    #endregion
}
