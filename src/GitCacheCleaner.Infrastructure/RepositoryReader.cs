using System.Runtime.CompilerServices;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 只解析用户信任的候选，读取结果不授予维护权限
/// </summary>
public sealed class RepositoryReader : IRepositoryReader
{
    #region Field
    /// <summary>
    /// 本轮允许读取的根目录
    /// </summary>
    private readonly string _root;

    /// <summary>
    /// 发现阶段传入的排除子树快照
    /// </summary>
    private readonly string[] _excluded;

    /// <summary>
    /// 仅把同一次读取的工作树交给对应的身份实例
    /// </summary>
    private readonly ConditionalWeakTable<RepositoryIdentity, IReadOnlyList<Worktree>> _trees =
        new();
    #endregion


    #region Ctor
    /// <summary>
    /// 固定本轮授权边界，不从仓库配置扩大范围
    /// </summary>
    /// <param name="trustedRoot">用户明确授权的本地绝对根</param>
    /// <param name="exclusions">排除的绝对路径</param>
    public RepositoryReader(string trustedRoot, IReadOnlyList<string> exclusions)
    {
        _root = Path.TrimEndingDirectorySeparator(trustedRoot);
        _excluded = exclusions.Select(Path.TrimEndingDirectorySeparator).ToArray();
    }
    #endregion


    #region Override IRepositoryReader
    /// <inheritdoc />
    public async Task<RepositoryIdentity?> IdentifyAsync(
        string path,
        CancellationToken cancellationToken
    ) =>
        (await ReadAsync(Guid.NewGuid(), path, cancellationToken).ConfigureAwait(false)).Repository;

    /// <inheritdoc />
    public Task<IReadOnlyList<Worktree>> GetWorktreesAsync(
        RepositoryIdentity repository,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_trees.TryGetValue(repository, out var trees))
            throw new ArgumentException("请先在当前读取器中解析该仓库", nameof(repository));
        return Task.FromResult(trees);
    }
    #endregion


    #region 仓库身份解析
    /// <summary>
    /// 联合校验静态布局和 Git 输出，保留未识别原因和只读限制
    /// </summary>
    /// <param name="scanId">本轮扫描标识</param>
    /// <param name="path">已获信任的候选根</param>
    /// <param name="token">终止本次解析</param>
    /// <returns>身份和工作树快照，空间与工作状态尚未测量</returns>
    public async Task<RepositoryScan> ReadAsync(
        Guid scanId,
        string path,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        var issues = new List<Diagnostic>();
        void Block(string code, string evidence) =>
            issues.Add(
                new(
                    code,
                    path,
                    evidence,
                    [RepositoryAction.Compact, RepositoryAction.Expire, RepositoryAction.PruneLfs],
                    true,
                    "仅展示，核实存储及仓库状态后重新扫描"
                )
            );
        var reason = "IdentityUnknown";
        try
        {
            using var scope = new RepositoryScope(_root, _excluded);
            scope.DirectoryAt(path);
            var bare = scope.Check(Path.Join(path, ".git")) == null;
            if (bare && scope.Check(Path.Join(path, "objects")) == null)
            {
                reason = "Uninitialized";
                throw new InvalidDataException();
            }
            var git = bare ? path : scope.GitDirectory(path);
            var pointer = Path.Join(git, "commondir");
            var common = scope.DirectoryAt(
                scope.Check(pointer) == null ? git : scope.Resolve(git, scope.Read(pointer))
            );
            if (scope.Check(Path.Join(common.Path, "objects")) == null)
            {
                reason = "Uninitialized";
                throw new InvalidDataException();
            }
            var objects = scope.DirectoryAt(Path.Join(common.Path, "objects"));
            scope.DirectoryAt(Path.Join(common.Path, "refs"));
            scope.Check(Path.Join(common.Path, "packed-refs"));
            scope.Check(Path.Join(common.Path, "shallow"));
            var pack = Path.Join(objects.Path, "pack");
            var promisor =
                scope.Check(pack) != null && Directory.EnumerateFiles(pack, "*.promisor").Any();
            reason = "SharedStorage";
            var alternates = scope.Alternates(objects.Path);
            reason = "IdentityUnknown";
            if (alternates.Count != 0)
                Block("SharedStorage", "存在替代对象库");
            var main = common.Path == git ? path : Path.GetDirectoryName(common.Path)!;
            var registered = Registrations(scope, common.Path, main, bare, token);
            if (!registered.TryGetValue(path, out var current) || current.Path != git)
                throw new InvalidDataException();
            if (registered.Count > 1)
                Block("SharedStorage", "多棵工作树共用对象库");
            foreach (var directory in registered.Values)
            {
                token.ThrowIfCancellationRequested();
                if (scope.CheckHead(directory.Path, common.Path) is { } failure)
                {
                    reason = failure;
                    throw new InvalidDataException();
                }
            }
            reason = "UnsafeConfig";
            if (
                !CliTrust.SafeConfig(
                    scope.Open(Path.Join(common.Path, "config")),
                    bare,
                    bare ? null : main,
                    out var partial
                )
            )
                throw new InvalidDataException();
            partial |= promisor;
            reason = "ToolChanged";
            var probe = await ReadOnlyCli
                .ProbeAsync(ToolKind.Git, token: token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!probe.Verified)
                throw new InvalidDataException();
            var exe = probe.Executable.Path;
            using var tool = File.OpenRead(exe);
            if (CliTrust.Identity(tool) != probe.Executable.Id)
                throw new InvalidDataException();
            reason = "IdentityUnknown";
            async Task<string> Query(bool list)
            {
                var result = await ReadOnlyCli
                    .ReadIdentityAsync(exe, path, bare, list, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!result.Complete || result.Error.Length != 0)
                {
                    reason = result.Failure ?? "IdentityUnknown";
                    throw new InvalidDataException();
                }
                return result.Output;
            }
            var fields = (await Query(false).ConfigureAwait(false))
                .TrimEnd('\r', '\n')
                .Replace("\r\n", "\n")
                .Split('\n');
            if (
                fields.Length != (bare ? 5 : 6)
                || Path.GetFullPath(fields[0]) != git
                || Path.GetFullPath(fields[1]) != common.Path
                || Path.GetFullPath(fields[2]) != objects.Path
                || bool.Parse(fields[3]) != bare
                || (!bare && Path.GetFullPath(fields[5]) != path)
            )
                throw new InvalidDataException();
            var shallow = bool.Parse(fields[4]);
            var trees = ParseTrees(
                scope,
                await Query(true).ConfigureAwait(false),
                registered,
                common,
                bare,
                main
            );
            if (
                scope.DirectoryAt(common.Path) != common
                || scope.DirectoryAt(objects.Path) != objects
            )
                throw new InvalidDataException();
            if (shallow)
                Block("Shallow", "历史范围有限");
            if (partial)
                Block("PartialClone", "对象可能仅存在于远端");
            if (trees.Any(t => t.Head == HeadState.Unborn))
                Block("UnbornHead", "工作树尚无提交");
            var identity = new RepositoryIdentity(
                common,
                objects,
                alternates,
                null,
                bare,
                shallow,
                partial
            );
            _trees.Add(identity, trees);
            return new(
                scanId,
                path,
                identity,
                trees,
                [],
                issues.AsReadOnly(),
                Completeness.Partial
            );
        }
        catch (Exception error)
            when (error
                    is IOException
                        or InvalidDataException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
                        or FormatException
                        or System.ComponentModel.Win32Exception
            )
        {
            token.ThrowIfCancellationRequested();
            Block(
                error is UnauthorizedAccessException ? "UntrustedPath" : reason,
                reason == "SharedStorage"
                    ? "替代对象库越界或无法核实"
                    : "未能在授权边界内核实仓库身份"
            );
            return new(scanId, path, null, [], [], issues.AsReadOnly(), Completeness.Unknown);
        }
    }
    #endregion


    #region 工作树登记
    /// <summary>
    /// 在 Git 枚举前核实登记文件的双向指向及共享目录
    /// </summary>
    /// <param name="scope">本次只读范围</param>
    /// <param name="common">共享管理目录</param>
    /// <param name="main">主工作区或裸库</param>
    /// <param name="bare">是否为裸库</param>
    /// <param name="token">取消信号</param>
    /// <returns>工作区到独立管理目录的映射</returns>
    private static Dictionary<string, StorageLocation> Registrations(
        RepositoryScope scope,
        string common,
        string main,
        bool bare,
        CancellationToken token
    )
    {
        if (!bare && scope.GitDirectory(main) != common)
            throw new InvalidDataException();
        var entries = new Dictionary<string, StorageLocation>
        {
            { main, scope.DirectoryAt(common) },
        };
        var folder = Path.Join(common, "worktrees");
        if (scope.Check(folder) == null)
            return entries;
        foreach (var dir in Directory.EnumerateDirectories(folder))
        {
            token.ThrowIfCancellationRequested();
            var admin = scope.DirectoryAt(dir);
            var marker = scope.Resolve(dir, scope.Read(Path.Join(dir, "gitdir")));
            var root = Path.GetDirectoryName(marker)!;
            if (
                Path.GetFileName(marker) != ".git"
                || scope.GitDirectory(root) != dir
                || scope.Resolve(dir, scope.Read(Path.Join(dir, "commondir"))) != common
            )
                throw new InvalidDataException();
            scope.Check(Path.Join(dir, "locked"));
            entries.Add(root, admin);
        }
        return entries;
    }

    /// <summary>
    /// 按 NUL 分隔的登记记录关联各工作区，拒绝缺项和重复项
    /// </summary>
    /// <param name="scope">本次只读范围</param>
    /// <param name="output">工作树清单</param>
    /// <param name="entries">已核验的登记</param>
    /// <param name="common">仓库实体</param>
    /// <param name="bare">主登记是否为裸库</param>
    /// <param name="main">子模块清单可能以管理目录代替已核实的工作区根</param>
    /// <returns>各独立工作区的快照</returns>
    private static IReadOnlyList<Worktree> ParseTrees(
        RepositoryScope scope,
        string output,
        Dictionary<string, StorageLocation> entries,
        StorageLocation common,
        bool bare,
        string main
    )
    {
        var trees = new List<Worktree>();
        foreach (var record in output.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var items = record.Split('\0');
            if (!items[0].StartsWith("worktree ", StringComparison.Ordinal))
                throw new InvalidDataException();
            var root = Path.GetFullPath(items[0][9..]);
            if (!bare && root == common.Path)
                root = main;
            if (!entries.Remove(root, out var admin))
                throw new InvalidDataException();
            if (items.Contains("bare"))
            {
                if (!bare || admin != common)
                    throw new InvalidDataException();
                continue;
            }
            if (items.Length < 3 || !items[1].StartsWith("HEAD ", StringComparison.Ordinal))
                throw new InvalidDataException();
            var oid = items[1][5..];
            if (oid.Length is not (40 or 64) || !oid.All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            var state =
                oid.All(c => c == '0') ? HeadState.Unborn
                : items.Contains("detached") ? HeadState.Detached
                : HeadState.Attached;
            var index = Path.Join(admin.Path, "index");
            var indexId = scope.Check(index) == null ? null : CliTrust.StorageIdentity(index);
            trees.Add(
                new(
                    common.Id,
                    scope.DirectoryAt(root),
                    admin,
                    new(index, indexId),
                    state,
                    state == HeadState.Unborn ? null : oid,
                    null,
                    null,
                    null
                )
            );
        }
        if (entries.Count != 0 || (!bare && trees.Count == 0))
            throw new InvalidDataException();
        return trees.AsReadOnly();
    }
    #endregion
}
