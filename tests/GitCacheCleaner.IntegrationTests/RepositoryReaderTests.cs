using System.Runtime.InteropServices;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Xunit;

namespace GitCacheCleaner.IntegrationTests;

/// <summary>
/// 以本轮新建的最小 Git 布局验证真实只读命令，不生成对象或访问远端
/// </summary>
public sealed class RepositoryReaderTests : IDisposable
{
    #region Field
    /// <summary>
    /// 每个用例独占的本地测试目录
    /// </summary>
    private readonly string _root = Path.Join(
        AppContext.BaseDirectory,
        "身份 " + Guid.NewGuid().ToString("N")
    );

    /// <summary>
    /// 仅回收当前用例创建的目录和标记
    /// </summary>
    private readonly Stack<FileSystemInfo> _created = new();
    #endregion


    #region Ctor
    /// <summary>
    /// 确认测试输出路径无重解析点
    /// </summary>
    public RepositoryReaderTests()
    {
        Assert.True(CliTrust.Local(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)));
        Assert.False(Directory.Exists(_root));
        Folder(_root);
    }
    #endregion


    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        while (_created.TryPop(out var item))
        {
            Assert.True(
                item.FullName == _root
                    || item.FullName.StartsWith(_root + "\\", StringComparison.Ordinal)
            );
            Assert.True(CliTrust.Local(item.FullName));
            item.Delete();
        }
    }
    #endregion


    #region 离线风险诊断
    /// <summary>
    /// 空裸库的正常提示不代表损坏，工作区不适用
    /// </summary>
    /// <returns>离线完整性检查任务</returns>
    [Fact]
    public async Task VerifiesEmptyBareRepository()
    {
        Init(_root, true);
        var report = await Diagnose(true);
        Assert.Empty(report.Scan.Worktrees);
        Assert.Equal(0, report.UnreachableObjects);
        Assert.DoesNotContain(report.Scan.Diagnostics, d => d.Code == "FsckUnverified");
    }

    /// <summary>
    /// 独立管理目录的锁和未跟踪状态只属于关联工作树
    /// </summary>
    /// <returns>双工作树状态核验任务</returns>
    [Fact]
    public async Task AttributesLinkedTreeRisk()
    {
        var main = Folder(Path.Join(_root, "main"));
        var git = Init(main);
        var linked = Folder(Path.Join(_root, "second"));
        var admin = Folder(Path.Join(Folder(Path.Join(git, "worktrees")), "second"));
        Write(linked, ".git", "gitdir: ../main/.git/worktrees/second");
        Write(admin, "commondir", "../..");
        Write(admin, "gitdir", Path.Join(linked, ".git").Replace('\\', '/'));
        Write(admin, "HEAD", "ref: refs/heads/other");
        Write(admin, "index.lock", "busy");
        Write(linked, "local", "data");
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), main);
        var report = await new RepositoryDiagnostics(_root, []).ReadAsync(scan);
        Assert.Contains(
            report.Scan.Worktrees,
            t => t.Root.Path == linked && t.HasUntrackedFiles == true
        );
        Assert.Contains(
            report.Scan.Worktrees,
            t => t.Root.Path == main && t.HasUntrackedFiles == false
        );
        Assert.Equal(linked, Assert.Single(report.Scan.Diagnostics, d => d.Code == "Busy").Scope);
    }

    /// <summary>
    /// 无上游的初始分支仍可读取未跟踪状态及独立操作标记
    /// </summary>
    /// <returns>真实状态查询任务</returns>
    [Fact]
    public async Task ReportsLocalRisksWithoutDeepTools()
    {
        var git = Init(_root);
        Write(_root, "notes", "file");
        Write(git, "index.lock", "busy");
        Write(git, "MERGE_HEAD", new string('b', 40));
        Folder(Path.Join(git, "rebase-merge"));
        Write(git, "CHERRY_PICK_HEAD", new string('a', 40));
        var report = await Diagnose();
        var tree = Assert.Single(report.Scan.Worktrees);
        Assert.True(tree.HasUntrackedFiles);
        Assert.False(tree.HasStagedChanges);
        Assert.False(tree.HasUnstagedChanges);
        Assert.Contains(report.Scan.Diagnostics, d => d.Evidence.Contains("无上游"));
        Assert.Equal(4, report.Scan.Diagnostics.Count(d => d.Code == "Busy" && d.Blocks));
        Assert.Contains(report.Scan.Diagnostics, d => d.Code == "FsckUnverified");
        Assert.DoesNotContain(report.Scan.Diagnostics, d => d.Code == "SizerUnavailable");
        Assert.All(
            report.Scan.Diagnostics,
            d => Assert.False(string.IsNullOrWhiteSpace(d.Recommendation))
        );
        Assert.False(File.Exists(Path.Join(git, "index")));
        Assert.True(File.Exists(Path.Join(git, "index.lock")));
    }

    /// <summary>
    /// 缺失提交对象时保留失败和可选工具降级证据
    /// </summary>
    /// <returns>损坏库核查任务</returns>
    [Fact]
    public async Task ReportsBrokenReferencesAndStash()
    {
        var git = Init(_root);
        var heads = Folder(Path.Join(git, "refs", "heads"));
        Write(heads, "main", new string('a', 40));
        Write(Path.Join(git, "refs"), "stash", new string('b', 40));
        var report = await Diagnose(true);
        Assert.Null(report.UnreachableObjects);
        Assert.Null(report.Scan.Worktrees.Single().HasStagedChanges);
        Assert.Contains(report.Scan.Diagnostics, d => d.Evidence.Contains("stash"));
        Assert.Contains(
            report.Scan.Diagnostics,
            d => d.Code == "VerificationFailed" && d.Evidence.Contains("fsck") && d.Blocks
        );
        Assert.Contains(report.Scan.Diagnostics, d => d.Code == "SizerUnavailable" && !d.Blocks);
    }

    /// <summary>
    /// 部分克隆跳过两项深度查询并保留基础结果
    /// </summary>
    /// <returns>受限历史核查任务</returns>
    [Fact]
    public async Task SkipsIncompleteHistory()
    {
        Init(_root, extra: "[remote \"origin\"]\npromisor = true\n");
        var report = await Diagnose(true);
        Assert.Contains(report.Scan.Diagnostics, d => d.Code == "PartialClone");
        Assert.Contains(
            report.Scan.Diagnostics,
            d => d.Code == "SizerUnavailable" && d.Evidence.Contains("跳过")
        );
        Assert.Null(report.UnreachableObjects);
        Assert.False(Assert.Single(report.Scan.Worktrees).HasUntrackedFiles);
    }

    /// <summary>
    /// 状态输出按工作树归属，名称和路径不进入风险文本
    /// </summary>
    [Fact]
    public void SeparatesIndexAndTrackingEvidence()
    {
        var location = new StorageLocation(_root, null);
        string oid = new('a', 40);
        var tree = new Worktree(
            null,
            location,
            location,
            location,
            HeadState.Attached,
            oid,
            null,
            null,
            null
        );
        var errors = new List<Diagnostic>();
        var parsed = RepositoryDiagnostics.ParseStatus(
            tree,
            $"# branch.oid {oid}\0# branch.head main\0# branch.upstream private/main\0# branch.ab +3 -1\01 M. N... 100644 100644 100644 {oid} {oid} private\01 .D N... 100644 100644 000000 {oid} {oid} other\0",
            errors
        );
        Assert.True(parsed.HasStagedChanges);
        Assert.True(parsed.HasUnstagedChanges);
        Assert.False(parsed.HasUntrackedFiles);
        Assert.Contains(errors, d => d.Evidence.Contains("领先 3"));
        Assert.Contains(errors, d => d.Evidence.Contains("可能过时"));
        Assert.DoesNotContain(errors, d => d.Evidence.Contains("private"));
        Assert.Throws<InvalidDataException>(() =>
            RepositoryDiagnostics.ParseStatus(tree, "? file", errors)
        );
    }

    /// <summary>
    /// 三个逻辑字节需要五字节增量，媒体和其他缺失数据不能替代对象证据
    /// </summary>
    [Fact]
    public void ChecksBudgetBoundary()
    {
        var location = new StorageLocation(_root, null);
        var repo = new RepositoryIdentity(location, location, [], null, false, false, false);
        Measurement Row(StorageCategory category, long size) =>
            new(
                location,
                category,
                ByteCount.Known(size),
                ByteCount.Known(0),
                "test",
                DateTimeOffset.UtcNow
            );
        var rows = new List<Measurement>
        {
            Row(StorageCategory.LooseObjects, 1),
            Row(StorageCategory.PackedObjects, 1),
            Row(StorageCategory.OtherObjects, 1),
            Row(StorageCategory.LfsMedia, long.MaxValue),
        };
        Assert.True(RepositoryDiagnostics.Space(repo, rows)?.Blocks);
        rows.Add(Row(StorageCategory.VolumeFree, 536870916));
        Assert.True(RepositoryDiagnostics.Space(repo, rows)?.Blocks);
        rows[^1] = Row(StorageCategory.VolumeFree, 536870917);
        Assert.Null(RepositoryDiagnostics.Space(repo, rows));
    }

    /// <summary>
    /// 不把错误结构、缺失和重复数值解释为零
    /// </summary>
    [Fact]
    public void ValidatesHistoryJson()
    {
        const string json =
            "{\"uniqueCommitCount\":2,\"uniqueTreeCount\":3,\"uniqueBlobCount\":4,\"maxBlobSize\":5000000000}";
        Assert.Equal(new HistorySize(2, 3, 4, 5000000000), HistorySize.Parse(json));
        foreach (
            var invalid in new[]
            {
                "{",
                "[]",
                "{}",
                json.Replace(":2", ":-1"),
                json.Replace(":2", ":{}"),
                json.Replace(":2", ":2,\"uniqueCommitCount\":2"),
            }
        )
            Assert.Null(HistorySize.Parse(invalid));
    }

    /// <summary>
    /// 从隔离目录解析身份并诊断，不接触用户仓库
    /// </summary>
    /// <param name="deep">同时请求两种深度工具</param>
    /// <returns>本轮风险快照</returns>
    private async Task<RiskReport> Diagnose(bool deep = false)
    {
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.NotNull(scan.Repository);
        return await new RepositoryDiagnostics(_root, []).ReadAsync(scan, deep, deep);
    }
    #endregion


    #region 身份与共享统计
    /// <summary>
    /// 从主仓库和关联工作树分别读取，按相同对象键和独立工作区键汇总
    /// </summary>
    /// <returns>实体去重验证任务</returns>
    [Fact]
    public async Task SharesObjectsButPreservesBothTrees()
    {
        var git = Init(_root);
        var linked = Folder(Path.Join(_root, "第二工作区"));
        var admin = Folder(Path.Join(Folder(Path.Join(git, "worktrees")), "second"));
        Write(linked, ".git", "gitdir: ../.git/worktrees/second");
        Write(admin, "commondir", "../..");
        Write(admin, "gitdir", Path.Join(linked, ".git").Replace('\\', '/'));
        Write(admin, "HEAD", new string('a', 40));
        var reader = new RepositoryReader(_root, []);
        var scan = await reader.ReadAsync(Guid.NewGuid(), _root);
        Assert.NotNull(scan.Repository);
        var other = await reader.IdentifyAsync(linked, default);
        Assert.NotNull(other);
        Assert.NotNull(other.CommonDirectory.Id);
        Assert.Equal(scan.Repository.CommonDirectory.Id, other.CommonDirectory.Id);
        var trees = await reader.GetWorktreesAsync(other, default);
        Assert.Equal(2, trees.Count);
        Assert.Equal(2, trees.Select(t => t.GitDirectory.Id).Distinct().Count());
        Assert.Contains(trees, t => t.Head == HeadState.Detached && t.Root.Path == linked);
        Assert.Contains(trees, t => t.Head == HeadState.Unborn && t.Root.Path == _root);
        Assert.Contains(scan.Diagnostics, d => d.Code == "SharedStorage" && d.Blocks);
        Measurement Size(StorageLocation location, StorageCategory kind, int bytes) =>
            new(
                location,
                kind,
                ByteCount.Known(bytes),
                ByteCount.Known(bytes),
                "fixture",
                DateTimeOffset.UtcNow
            );
        var total = StorageTotals.Calculate(
            [
                Size(scan.Repository.Objects, StorageCategory.PackedObjects, 100),
                Size(other.Objects, StorageCategory.PackedObjects, 100),
                Size(trees[0].Root, StorageCategory.WorkingTree, 20),
                Size(trees[1].Root, StorageCategory.WorkingTree, 30),
            ]
        );
        Assert.Equal(150, total.Logical.Size.Bytes);
        Assert.Equal(150, total.Allocated.Size.Bytes);
    }

    /// <summary>
    /// 具有相对工作区配置的子模块独立于父仓库
    /// </summary>
    /// <returns>子模块验证任务</returns>
    [Fact]
    public async Task SeparatesSubmodule()
    {
        var git = Init(_root);
        var child = Folder(Path.Join(_root, "child"));
        var admin = Folder(Path.Join(Folder(Path.Join(git, "modules")), "child"));
        Init(admin, true, "worktree = ../../../child\n", false);
        Write(child, ".git", "gitdir: ../.git/modules/child");
        var reader = new RepositoryReader(_root, []);
        var parent = await reader.IdentifyAsync(_root, default);
        var scan = await reader.ReadAsync(Guid.NewGuid(), child);
        Assert.NotNull(parent);
        Assert.NotNull(scan.Repository);
        Assert.NotEqual(parent.CommonDirectory.Id, scan.Repository.CommonDirectory.Id);
        Assert.Equal(child, Assert.Single(scan.Worktrees).Root.Path);
    }

    /// <summary>
    /// 裸仓库保留对象实体，不产生工作区
    /// </summary>
    /// <returns>裸库验证任务</returns>
    [Fact]
    public async Task BareHasNoTree()
    {
        Init(_root, true);
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.True(scan.Repository?.IsBare);
        Assert.Empty(scan.Worktrees);
    }

    /// <summary>
    /// 识别浅边界、部分克隆和重复声明的共享对象池
    /// </summary>
    /// <returns>特殊存储验证任务</returns>
    [Fact]
    public async Task ReportsRestrictedStorage()
    {
        var git = Init(
            _root,
            false,
            "[remote \"origin\"]\npromisor = true\npartialclonefilter = blob:none\n"
        );
        Write(git, "shallow", new string('a', 40));
        Folder(Path.Join(_root, "pool"));
        Write(Folder(Path.Join(git, "objects", "info")), "alternates", "../../pool\n../../pool");
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.NotNull(scan.Repository);
        Assert.True(scan.Repository.IsShallow);
        Assert.True(scan.Repository.IsPartialClone);
        Assert.NotNull(Assert.Single(scan.Repository.Alternates).Id);
        Assert.Contains(scan.Diagnostics, d => d.Code == "SharedStorage" && d.Blocks);
    }
    #endregion


    #region 空间测量
    /// <summary>
    /// 授权根外的媒体目录不参与查询或统计
    /// </summary>
    /// <returns>媒体范围验证任务</returns>
    [Fact]
    public async Task RejectsOutsideMedia()
    {
        var repo = Folder(Path.Join(_root, "repo"));
        var shared = Folder(Path.Join(_root, "external"));
        Folder(Path.Join(shared, "objects"));
        Init(repo, false, "[lfs]\nstorage = " + shared.Replace('\\', '/') + "\n");
        var scan = await new RepositoryReader(repo, []).ReadAsync(Guid.NewGuid(), repo);
        Assert.NotNull(scan.Repository);
        var rows = await new StorageMeter(repo, []).MeasureAsync(
            scan.Repository,
            scan.Worktrees,
            default
        );
        Assert.Equal(
            Completeness.Unknown,
            rows.Single(x => x.Category == StorageCategory.LfsMedia).Logical.State
        );
        Assert.False(Directory.Exists(Path.Join(shared, "tmp")));
    }

    /// <summary>
    /// 核对默认媒体位置，查询前后文件及目录清单保持一致
    /// </summary>
    /// <param name="hasTemp">是否已存在 LFS 临时目录</param>
    /// <returns>默认存储验证任务</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadsDefaultMediaWithoutCreatingFiles(bool hasTemp)
    {
        var git = Init(_root);
        var lfs = Folder(Path.Join(git, "lfs"));
        if (hasTemp)
            Folder(Path.Join(lfs, "tmp"));
        var media = Folder(Path.Join(lfs, "objects"));
        Write(media, "sample", "abc");
        string[] Snapshot() =>
            Directory
                .GetFileSystemEntries(_root, "*", SearchOption.AllDirectories)
                .Order()
                .ToArray();
        var before = Snapshot();
        var report = await Measure(_root);
        Assert.Equal(before, Snapshot());
        var row = report.Measurements.Single(x => x.Category == StorageCategory.LfsMedia);
        Assert.Equal(media, row.Storage.Path);
        if (hasTemp)
            Assert.Equal(4, row.Logical.Bytes);
        else
            Assert.Equal(Completeness.Unknown, row.Logical.State);
    }

    /// <summary>
    /// 裸库不附加工作区，排除项或取消都不能产生完整估算
    /// </summary>
    /// <returns>边界验证任务</returns>
    [Fact]
    public async Task RestrictsBareStorage()
    {
        Init(_root, true);
        var excluded = Folder(Path.Join(_root, "objects", "private"));
        Write(excluded, "sample", "abc");
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.NotNull(scan.Repository);
        var meter = new StorageMeter(_root, [excluded]);
        var report = await meter.ReadAsync(scan.Repository, []);
        Assert.Null(report.ObjectFields);
        Assert.DoesNotContain(
            report.Measurements,
            x => x.Category is StorageCategory.WorkingTree or StorageCategory.BuildCache
        );
        Assert.Equal(
            Completeness.Unknown,
            report
                .Measurements.Single(x => x.Category == StorageCategory.OtherObjects)
                .Logical.State
        );
        Assert.Equal(
            Completeness.Known,
            report.Measurements.Single(x => x.Category == StorageCategory.Metadata).Logical.State
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            meter.MeasureAsync(scan.Repository, [], new CancellationToken(true))
        );
    }

    /// <summary>
    /// 数量不乘单位，保留替代路径与扩展字段，拒绝残缺和冲突
    /// </summary>
    [Fact]
    public void ParsesObjectFields()
    {
        const string raw =
            "count: 4\nsize: 2\nin-pack: 3\npacks: 1\nsize-pack: 5\nprune-packable: 1\ngarbage: 2\nsize-garbage: 7\nalternate: A\nalternate: B\nfuture: value\n";
        var fields = ObjectField.Parse(raw)!;
        Assert.Equal(11, fields.Count);
        Assert.Equal(4, fields[0].Number);
        Assert.Null(fields[0].Size);
        Assert.Equal(2048, fields[1].Size!.Bytes);
        Assert.Equal(5120, fields[4].Size!.Bytes);
        Assert.Equal(7168, fields[7].Size!.Bytes);
        Assert.Equal("B", fields[9].RawValue);
        Assert.Equal("value", fields[10].RawValue);
        Assert.Null(ObjectField.Parse(raw + "count: 1"));
        Assert.Null(ObjectField.Parse(raw.Replace("size: 2", "size: -2")));
        Assert.Null(ObjectField.Parse("count: 0"));
    }

    /// <summary>
    /// 父子仓库共用媒体目录，子仓库的管理和工作文件都不能计入父库
    /// </summary>
    /// <returns>真实命令和文件尺寸核对任务</returns>
    [Fact]
    public async Task MeasuresSharedMediaAndSubmodule()
    {
        var shared = Folder(Path.Join(_root, "共享"));
        Folder(Path.Join(shared, "tmp"));
        Write(Folder(Path.Join(shared, "objects")), "sample", "123456");
        var extra = "[lfs]\nstorage = " + shared.Replace('\\', '/') + "\n";
        var parent = Folder(Path.Join(_root, "parent"));
        var git = Init(parent, false, extra);
        var objects = Path.Join(git, "objects");
        Write(Folder(Path.Join(objects, "aa")), new string('b', 38), "12");
        Write(Folder(Path.Join(objects, "pack")), "sample.idx", "1234");
        Write(objects, "other", "1");
        Write(parent, "data", "123");
        Write(Folder(Path.Join(parent, "bin")), "build", "12");
        var child = Folder(Path.Join(parent, "child"));
        var admin = Folder(Path.Join(Folder(Path.Join(git, "modules")), "child"));
        Init(admin, true, "worktree = ../../../child\n" + extra, false);
        Write(child, ".git", "gitdir: ../.git/modules/child");
        Write(child, "text", "12345");
        var first = await Measure(parent);
        var second = await Measure(child);
        Assert.NotNull(first.ObjectFields);
        Assert.Equal(1, first.ObjectFields.Single(x => x.Name == "count").Number);
        Measurement Row(StorageCategory kind) => first.Measurements.Single(x => x.Category == kind);
        Assert.Equal(3, Row(StorageCategory.LooseObjects).Logical.Bytes);
        Assert.Equal(5, Row(StorageCategory.PackedObjects).Logical.Bytes);
        Assert.Equal(2, Row(StorageCategory.OtherObjects).Logical.Bytes);
        Assert.Equal(7, Row(StorageCategory.WorkingTree).Logical.Bytes);
        Assert.Equal(3, Row(StorageCategory.BuildCache).Logical.Bytes);
        var metadata =
            new FileInfo(Path.Join(git, "HEAD")).Length
            + new FileInfo(Path.Join(git, "config")).Length;
        Assert.Equal(metadata, Row(StorageCategory.Metadata).Logical.Bytes);
        Assert.Equal(7, Row(StorageCategory.LfsMedia).Logical.Bytes);
        Assert.True(Row(StorageCategory.VolumeFree).Logical.Bytes > 0);
        Assert.Equal(Completeness.NotApplicable, Row(StorageCategory.VolumeFree).Allocated.State);
        var total = StorageTotals.Calculate(first.Measurements.Concat(second.Measurements));
        Assert.Equal(Completeness.Known, total.Logical.Size.State);
        Assert.Equal(
            metadata
                + 24
                + Directory.GetFiles(admin).Sum(x => new FileInfo(x).Length)
                + 6
                + new FileInfo(Path.Join(child, ".git")).Length,
            total.Logical.Size.Bytes
        );
    }

    /// <summary>
    /// 两个目录项指向同一实体时仅计一次，分配量保留未知
    /// </summary>
    /// <returns>硬链接验证任务</returns>
    [Fact]
    public async Task CountsHardLinkOnce()
    {
        Init(_root);
        Write(_root, "data", "12345");
        var alias = new FileInfo(Path.Join(_root, "alias"));
        Assert.True(
            CreateHardLinkW(alias.FullName, Path.Join(_root, "data"), IntPtr.Zero),
            Marshal.GetLastWin32Error().ToString()
        );
        _created.Push(alias);
        var row = (await Measure(_root)).Measurements.Single(x =>
            x.Category == StorageCategory.WorkingTree
        );
        Assert.Equal(6, row.Logical.Bytes);
        Assert.Equal(Completeness.Unknown, row.Allocated.State);
    }

    /// <summary>
    /// 用 NTFS 控制码建立真实稀疏文件或压缩文件
    /// </summary>
    /// <param name="sparse">是否测试稀疏存储</param>
    /// <returns>分配量与文件长度核对任务</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DistinguishesAllocation(bool sparse)
    {
        Init(_root);
        var file = new FileInfo(Path.Join(_root, "data"));
        using (var stream = file.Open(FileMode.CreateNew, FileAccess.ReadWrite))
        {
            _created.Push(file);
            Assert.True(
                DeviceIoControl(
                    stream.SafeFileHandle,
                    sparse ? 0x900C4 : 0x9C040,
                    [1, 0],
                    sparse ? 0 : 2,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero
                ),
                Marshal.GetLastWin32Error().ToString()
            );
            if (sparse)
                stream.SetLength(1048576);
            else
                stream.Write(new byte[1048576]);
            stream.Flush(flushToDisk: true);
        }
        Assert.True(
            File.GetAttributes(file.FullName)
                .HasFlag(sparse ? FileAttributes.SparseFile : FileAttributes.Compressed)
        );
        var row = (await Measure(_root)).Measurements.Single(x =>
            x.Category == StorageCategory.WorkingTree
        );
        Assert.Equal(1048576, row.Logical.Bytes);
        var expected = GetCompressedFileSizeW(file.FullName, out var high);
        Assert.Equal(0u, high);
        Assert.True(expected < 1048576, $"实际分配 {expected} 字节");
        Assert.Equal(expected, row.Allocated.Bytes);
    }

    /// <summary>
    /// 按路径独立核对小型夹具实际占用的字节数
    /// </summary>
    /// <param name="path">隔离文件</param>
    /// <param name="high">字节数高位</param>
    /// <returns>字节数低位</returns>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    /// <summary>
    /// 在隔离目录内创建同一文件的第二个名称
    /// </summary>
    /// <param name="alias">新路径</param>
    /// <param name="source">已有文件</param>
    /// <param name="security">默认安全属性</param>
    /// <returns>是否创建成功</returns>
    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true
    )]
    private static extern bool CreateHardLinkW(string alias, string source, IntPtr security);

    /// <summary>
    /// 设置当前夹具文件的 NTFS 属性
    /// </summary>
    /// <param name="file">本轮文件</param>
    /// <param name="code">控制码</param>
    /// <param name="input">压缩格式</param>
    /// <param name="length">输入长度</param>
    /// <param name="output">空输出地址</param>
    /// <param name="size">输出长度</param>
    /// <param name="returned">返回字节数</param>
    /// <param name="overlap">同步调用</param>
    /// <returns>是否设置成功</returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle file,
        int code,
        byte[] input,
        int length,
        IntPtr output,
        int size,
        out int returned,
        IntPtr overlap
    );

    /// <summary>
    /// 通过身份读取入口取得真实路径和工作树
    /// </summary>
    /// <param name="path">本轮隔离仓库</param>
    /// <returns>空间测量报告</returns>
    private async Task<StorageReport> Measure(string path)
    {
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), path);
        Assert.NotNull(scan.Repository);
        return await new StorageMeter(_root, []).ReadAsync(scan.Repository, scan.Worktrees);
    }
    #endregion

    #region 解析阻断
    /// <summary>
    /// 未授权的工作树登记必须在执行清单查询前阻断
    /// </summary>
    /// <returns>工作树边界验证任务</returns>
    [Fact]
    public async Task RejectsExternalRegistration()
    {
        var git = Init(_root);
        var dir = Folder(Path.Join(Folder(Path.Join(git, "worktrees")), "external"));
        Write(dir, "gitdir", "../../../../other/.git");
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.Null(scan.Repository);
        Assert.Contains(scan.Diagnostics, d => d.Code == "UntrustedPath");
    }

    /// <summary>
    /// 身份查询取消时不应返回空仓库或未知身份
    /// </summary>
    /// <returns>预取消验证任务</returns>
    [Fact]
    public async Task HonorsCancellation()
    {
        var reader = new RepositoryReader(_root, []);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.IdentifyAsync(_root, new CancellationToken(true))
        );
    }

    /// <summary>
    /// 旧的普通仓库查询仍拒绝承诺远端，身份查询单独放行
    /// </summary>
    /// <returns>白名单隔离验证任务</returns>
    [Fact]
    public async Task KeepsLegacyConfigBoundary()
    {
        Init(_root, false, "[remote \"origin\"]\npromisor = true");
        var legacy = await ReadOnlyCli.ReadGitDirectoryAsync(_root, _root);
        Assert.Equal("UnsafeConfig", legacy.Failure);
        Assert.Null(legacy.ExitCode);
        var identity = await new RepositoryReader(_root, []).IdentifyAsync(_root, default);
        Assert.True(identity?.IsPartialClone);
    }

    /// <summary>
    /// 指针越界时先报告边界，目标无需存在
    /// </summary>
    /// <param name="kind">越界入口</param>
    /// <returns>阻断验证任务</returns>
    [Theory]
    [InlineData("gitfile")]
    [InlineData("commondir")]
    [InlineData("alternates")]
    [InlineData("excluded")]
    public async Task RejectsRedirects(string kind)
    {
        var path = Folder(Path.Join(_root, "repo"));
        var excluded = Path.Join(path, "excluded");
        if (kind == "gitfile")
            Write(path, ".git", "gitdir: ../repo2");
        else
        {
            var git = Init(path);
            if (kind == "commondir")
                Write(git, "commondir", "../../repo2");
            else
                Write(
                    Folder(Path.Join(git, "objects", "info")),
                    "alternates",
                    kind == "excluded" ? "../../excluded" : "../../../repo2"
                );
        }
        var scan = await new RepositoryReader(path, [excluded]).ReadAsync(Guid.NewGuid(), path);
        Assert.Null(scan.Repository);
        Assert.Contains(
            scan.Diagnostics,
            d =>
                d.Code == "UntrustedPath"
                && d.Blocks
                && d.Actions.Contains(RepositoryAction.Compact)
        );
    }

    /// <summary>
    /// 未初始化、缺少 HEAD 和不安全配置分别保留阻断原因
    /// </summary>
    /// <param name="code">预期诊断</param>
    /// <returns>未知身份验证任务</returns>
    [Theory]
    [InlineData("Uninitialized")]
    [InlineData("MissingHead")]
    [InlineData("UnsafeConfig")]
    public async Task ReportsIncompleteIdentity(string code)
    {
        if (code == "MissingHead")
        {
            var git = Folder(Path.Join(_root, ".git"));
            Folder(Path.Join(git, "objects"));
            Folder(Path.Join(git, "refs"));
        }
        if (code == "UnsafeConfig")
            Init(_root, false, "[include]\npath = outside");
        var scan = await new RepositoryReader(_root, []).ReadAsync(Guid.NewGuid(), _root);
        Assert.Null(scan.Repository);
        Assert.Contains(scan.Diagnostics, d => d.Code == code && d.Blocks);
    }
    #endregion


    #region 隔离夹具
    /// <summary>
    /// 创建空对象库与未出生分支
    /// </summary>
    /// <param name="path">夹具根</param>
    /// <param name="direct">在根目录直接放置管理文件</param>
    /// <param name="extra">附加配置</param>
    /// <param name="bare">覆盖默认裸库标记</param>
    /// <returns>管理目录</returns>
    private string Init(string path, bool direct = false, string extra = "", bool? bare = null)
    {
        var git = direct ? path : Folder(Path.Join(path, ".git"));
        Folder(Path.Join(git, "objects"));
        Folder(Path.Join(git, "refs"));
        Write(git, "HEAD", "ref: refs/heads/main");
        Write(
            git,
            "config",
            $"[core]\nrepositoryformatversion = 0\nbare = {bare ?? direct}\n" + extra
        );
        return git;
    }

    /// <summary>
    /// 登记新建的单层目录
    /// </summary>
    /// <param name="path">目标位置</param>
    /// <returns>夹具目录路径</returns>
    private string Folder(string path)
    {
        _created.Push(Directory.CreateDirectory(path));
        return path;
    }

    /// <summary>
    /// 新建标记文件并登记回收
    /// </summary>
    /// <param name="parent">所属目录</param>
    /// <param name="name">文件名</param>
    /// <param name="value">标记内容</param>
    private void Write(string parent, string name, string value)
    {
        var file = new FileInfo(Path.Join(parent, name));
        using var writer = new StreamWriter(file.Open(FileMode.CreateNew, FileAccess.Write));
        _created.Push(file);
        writer.Write(value + "\n");
    }
    #endregion
}
