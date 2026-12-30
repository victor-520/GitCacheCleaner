using GitCacheCleaner.Core;
using static GitCacheCleaner.Core.StorageCategory;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 复核仓库身份后遍历授权范围，独立记录 Git 统计与卷可用量
/// </summary>
/// <param name="trustedRoot">用户授权的本地目录</param>
/// <param name="exclusions">排除路径</param>
public sealed class StorageMeter(string trustedRoot, IReadOnlyList<string> exclusions)
    : IStorageMeter
{
    #region Field
    /// <summary>
    /// 固定本次授权的排除项
    /// </summary>
    private readonly string[] _excluded = exclusions.ToArray();
    #endregion

    #region Override IStorageMeter
    /// <inheritdoc />
    public async Task<IReadOnlyList<Measurement>> MeasureAsync(
        RepositoryIdentity repository,
        IReadOnlyList<Worktree> worktrees,
        CancellationToken cancellationToken
    ) =>
        (
            await ReadAsync(repository, worktrees, cancellationToken).ConfigureAwait(false)
        ).Measurements;
    #endregion

    #region 分类计量
    /// <summary>
    /// 文件分类互斥，构建缓存和卷可用量由汇总层排除
    /// </summary>
    /// <param name="repository">上一步识别的仓库</param>
    /// <param name="worktrees">参与测量的工作树</param>
    /// <param name="token">停止派发和遍历</param>
    /// <returns>分类结果与独立的 Git 核对依据</returns>
    public async Task<StorageReport> ReadAsync(
        RepositoryIdentity repository,
        IReadOnlyList<Worktree> worktrees,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        var common = repository.CommonDirectory;
        var objects = repository.Objects;
        var rows = new List<Measurement>();
        var trees = worktrees.ToArray();
        using var scope = new RepositoryScope(trustedRoot, _excluded);
        var path = repository.IsBare
            ? common.Path
            : trees.FirstOrDefault(t => t.GitDirectory == common)?.Root.Path
                ?? trees.FirstOrDefault()?.Root.Path;
        var media = new StorageLocation(Path.Join(common.Path, "lfs", "objects"), null);
        StorageCategory[] kinds = [LooseObjects, PackedObjects, OtherObjects];
        try
        {
            if (
                path == null
                || scope.DirectoryAt(common.Path) != common
                || scope.DirectoryAt(objects.Path) != objects
            )
                throw new InvalidDataException();
            var config = scope.Open(Path.Join(common.Path, "config"));
            var scan = await new RepositoryReader(trustedRoot, _excluded)
                .ReadAsync(Guid.NewGuid(), path, token)
                .ConfigureAwait(false);
            if (
                scan.Repository is not { } current
                || current.CommonDirectory != common
                || current.Objects != objects
                || current.IsBare != repository.IsBare
                || trees.Any(t =>
                    !scan.Worktrees.Any(x =>
                        x.Root == t.Root
                        && x.GitDirectory == t.GitDirectory
                        && t.RepositoryKey == common.Id
                    )
                )
            )
                throw new InvalidDataException();
            var main = scan.Worktrees.FirstOrDefault(t => t.GitDirectory == common)?.Root.Path;
            if (!CliTrust.SafeConfig(config, repository.IsBare, main, out _, out var storage))
                throw new InvalidDataException();
            string? mediaGap = null;
            try
            {
                if (storage != null)
                    media = new(Path.Join(scope.Resolve(common.Path, storage), "objects"), null);
                if (scope.Check(media.Path) != null)
                {
                    var expected = scope.DirectoryAt(media.Path);
                    if (
                        Inside(media.Path, objects.Path)
                        || Inside(common.Path, media.Path)
                        || current.Alternates.Count != 0
                        || scan.Worktrees.Any(t =>
                            Inside(t.Root.Path, media.Path)
                            || scope.Check(Path.Join(t.Root.Path, ".lfsconfig")) != null
                        )
                        || scope.Check(Path.Join(common.Path, ".lfsconfig")) != null
                    )
                        throw new InvalidDataException();
                    // git-lfs env 会补建缺失的 tmp，不能让探测改变仓库。
                    scope.DirectoryAt(Path.Join(Path.GetDirectoryName(media.Path)!, "tmp"));
                    var actual = await ReadOnlyCli
                        .StorageAsync(path, true, token)
                        .ConfigureAwait(false);
                    if (
                        actual == null
                        || !Path.IsPathFullyQualified(actual)
                        || scope.DirectoryAt(scope.Resolve(common.Path, actual)) != expected
                    )
                        throw new InvalidDataException();
                    media = expected;
                }
                else
                    mediaGap = "媒体目录不存在，未启动 LFS";
            }
            catch (Exception e) when (Unavailable(e))
            {
                mediaGap = "无法安全核实 LocalMediaDir";
            }
            token.ThrowIfCancellationRequested();
            void Collect(StorageLocation location, StorageCategory[] categories)
            {
                var counters = categories.ToDictionary(k => k, _ => new FileUsage());
                string? gap = null;
                try
                {
                    if (scope.DirectoryAt(location.Path) != location)
                        throw new IOException();
                    var pending = new Stack<string>();
                    pending.Push(location.Path);
                    while (pending.TryPop(out var folder))
                    {
                        token.ThrowIfCancellationRequested();
                        scope.Check(folder);
                        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                        {
                            token.ThrowIfCancellationRequested();
                            var attr = scope.Check(entry) ?? throw new IOException();
                            var relative = Path.GetRelativePath(location.Path, entry);
                            if (attr.HasFlag(FileAttributes.Directory))
                            {
                                if (
                                    categories[0] == Metadata
                                    && (Equal(entry, objects.Path) || Equal(relative, "modules"))
                                )
                                    continue;
                                if (
                                    categories[0] == WorkingTree
                                    && (
                                        Equal(entry, common.Path)
                                        || scope.Check(Path.Join(entry, ".git")) != null
                                        || (
                                            scope.Check(Path.Join(entry, "HEAD")) != null
                                            && scope
                                                .Check(Path.Join(entry, "objects"))
                                                ?.HasFlag(FileAttributes.Directory) == true
                                            && scope
                                                .Check(Path.Join(entry, "refs"))
                                                ?.HasFlag(FileAttributes.Directory) == true
                                        )
                                    )
                                )
                                    continue;
                                if (categories[0] != LfsMedia && Equal(entry, media.Path))
                                    continue;
                                pending.Push(entry);
                                continue;
                            }
                            var kind =
                                categories[0] == LooseObjects
                                    ? ObjectKind(relative)
                                    : categories[0];
                            counters[kind].Add(entry, attr);
                            if (
                                kind == WorkingTree
                                && relative
                                    .Split('\\')
                                    .SkipLast(1)
                                    .Any(x => Equal(x, "bin") || Equal(x, "obj"))
                            )
                                counters[BuildCache].Add(entry, attr);
                        }
                    }
                }
                catch (Exception e) when (Unavailable(e))
                {
                    gap = "目录范围不完整或文件不可读";
                }
                foreach (var pair in counters)
                    rows.Add(pair.Value.Result(location, pair.Key, gap));
            }
            Collect(objects, kinds);
            IReadOnlyList<ObjectField>? fields = null;
            if (rows.All(x => x.Logical.State == Completeness.Known))
            {
                if (!scope.Alternates(objects.Path).SequenceEqual(current.Alternates))
                    throw new InvalidDataException();
                try
                {
                    fields = ObjectField.Parse(
                        await ReadOnlyCli.StorageAsync(path, false, token).ConfigureAwait(false)
                    );
                }
                catch (Exception e) when (Unavailable(e))
                {
                    fields = null;
                }
            }
            token.ThrowIfCancellationRequested();
            Collect(common, [Metadata]);
            if (mediaGap == null)
                Collect(media, [LfsMedia]);
            else
                rows.Add(new FileUsage().Result(media, LfsMedia, mediaGap));
            foreach (var tree in trees.DistinctBy(t => t.Root.Id))
                Collect(tree.Root, [WorkingTree, BuildCache]);
            ByteCount free;
            try
            {
                free = ByteCount.Known(
                    new DriveInfo(Path.GetPathRoot(common.Path)!).AvailableFreeSpace
                );
            }
            catch (Exception e) when (Unavailable(e))
            {
                free = ByteCount.Unknown("无法读取卷可用空间");
            }
            rows.Add(
                new(
                    common,
                    VolumeFree,
                    free,
                    ByteCount.NotApplicable("卷可用量不属于文件分配量"),
                    "DriveInfo.AvailableFreeSpace",
                    DateTimeOffset.UtcNow
                )
            );
            return new(rows.AsReadOnly(), fields);
        }
        catch (Exception e) when (Unavailable(e))
        {
            token.ThrowIfCancellationRequested();
            rows.Clear();
            void Missing(StorageLocation location, StorageCategory category) =>
                rows.Add(new FileUsage().Result(location, category, "仓库身份或范围未核实"));
            foreach (var kind in kinds)
                Missing(objects, kind);
            Missing(common, Metadata);
            Missing(common, VolumeFree);
            Missing(media, LfsMedia);
            foreach (var tree in trees)
            {
                Missing(tree.Root, WorkingTree);
                Missing(tree.Root, BuildCache);
            }
            return new(rows.AsReadOnly(), null);
        }
    }

    /// <summary>
    /// 按对象目录布局区分 SHA-1、SHA-256 松散对象和包目录
    /// </summary>
    /// <param name="relative">相对对象根目录的文件路径</param>
    /// <returns>唯一归属分类</returns>
    private static StorageCategory ObjectKind(string relative)
    {
        if (relative.StartsWith("pack\\", StringComparison.OrdinalIgnoreCase))
            return PackedObjects;
        return
            relative.Length is 41 or 65
            && relative[2] == '\\'
            && relative[..2].All(char.IsAsciiHexDigit)
            && relative[3..].All(char.IsAsciiHexDigit)
            ? LooseObjects
            : OtherObjects;
    }
    #endregion

    #region 路径边界
    /// <summary>
    /// 比较 Windows 路径段
    /// </summary>
    /// <param name="left">实际路径</param>
    /// <param name="right">保留路径</param>
    /// <returns>是否相同</returns>
    private static bool Equal(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按完整目录段判断存储范围重叠
    /// </summary>
    /// <param name="path">待核对的路径</param>
    /// <param name="root">目录边界</param>
    /// <returns>是否位于目录内或等于目录</returns>
    private static bool Inside(string path, string root) =>
        Equal(path, root) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 将可预期的读取失败转为未知，取消继续向上传递
    /// </summary>
    /// <param name="error">读取异常</param>
    /// <returns>能否降级</returns>
    private static bool Unavailable(Exception error) =>
        error
            is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidDataException
                or System.ComponentModel.Win32Exception;
    #endregion
}
