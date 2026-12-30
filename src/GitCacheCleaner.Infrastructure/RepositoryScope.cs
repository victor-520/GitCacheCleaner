using System.Text;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 在派发 Git 前检查元数据指向，查询结束前保持已读取的控制文件只读打开
/// </summary>
/// <param name="root">授权目录</param>
/// <param name="exclusions">禁止访问的子树</param>
internal sealed class RepositoryScope(string root, IReadOnlyList<string> exclusions) : IDisposable
{
    #region Field
    /// <summary>
    /// 统一释放本次查询持有的文件句柄
    /// </summary>
    private readonly List<FileStream> _files = [];
    #endregion


    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var file in _files)
            file.Dispose();
    }
    #endregion


    #region 路径边界
    /// <summary>
    /// 先比较路径段再访问磁盘，拒绝跨界、排除项和重解析点
    /// </summary>
    /// <param name="path">规范绝对路径</param>
    /// <returns>末级存在时返回属性，缺失时为空</returns>
    internal FileAttributes? Check(string path)
    {
        if (
            !Path.IsPathFullyQualified(root)
            || Path.GetFullPath(root) != root
            || root.Length <= 3
            || !(path == root || path.StartsWith(root + "\\", StringComparison.Ordinal))
            || exclusions.Any(item =>
                !Path.IsPathFullyQualified(item)
                || Path.GetFullPath(item) != item
                || path.Equals(item, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(
                    Path.EndsInDirectorySeparator(item) ? item : item + "\\",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            || !CliTrust.Local(root)
            || Path.GetFullPath(path) != path
            || path.AsSpan(3).Contains(':')
        )
            throw new UnauthorizedAccessException();
        var current = root;
        foreach (var part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.EndsWith('.') || part.EndsWith(' '))
                throw new UnauthorizedAccessException();
            current = Path.Join(current, part);
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }
        return File.GetAttributes(path);
    }

    /// <summary>
    /// 解析 Git 的相对路径，不展开设备、网络路径或带引号的替代对象路径
    /// </summary>
    /// <param name="parent">相对路径的基准目录</param>
    /// <param name="value">控制文件中的路径</param>
    /// <returns>边界内已存在的路径</returns>
    internal string Resolve(string parent, string value)
    {
        if (
            string.IsNullOrWhiteSpace(value)
            || value.IndexOfAny(['\r', '\n', '\0', '"']) >= 0
            || (
                Path.IsPathRooted(value)
                && (!Path.IsPathFullyQualified(value) || !char.IsAsciiLetter(value[0]))
            )
        )
            throw new UnauthorizedAccessException();
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, parent));
        if (Check(path) == null)
            throw new FileNotFoundException();
        return path;
    }

    /// <summary>
    /// 取得现有目录的卷和文件身份
    /// </summary>
    /// <param name="path">预期的目录位置</param>
    /// <returns>核实后的实体</returns>
    internal StorageLocation DirectoryAt(string path)
    {
        if (Check(path)?.HasFlag(FileAttributes.Directory) != true)
            throw new DirectoryNotFoundException();
        return new(path, CliTrust.StorageIdentity(path) ?? throw new IOException());
    }
    #endregion


    #region 控制文件审查
    /// <summary>
    /// 限制控制文件大小，避免解析期间被改写
    /// </summary>
    /// <param name="path">已定位的控制文件</param>
    /// <returns>由当前范围持有的流</returns>
    internal FileStream Open(string path)
    {
        if (Check(path)?.HasFlag(FileAttributes.Directory) != false)
            throw new FileNotFoundException();
        var file = File.OpenRead(path);
        _files.Add(file);
        if (file.Length > 65536)
            throw new InvalidDataException();
        return file;
    }

    /// <summary>
    /// 严格读取 UTF-8 元数据，保留路径空格
    /// </summary>
    /// <param name="path">必需的控制文件</param>
    /// <returns>去掉末尾换行的内容</returns>
    internal string Read(string path)
    {
        using var reader = new StreamReader(
            Open(path),
            new UTF8Encoding(false, true),
            false,
            leaveOpen: true
        );
        return reader.ReadToEnd().TrimEnd('\r', '\n');
    }

    /// <summary>
    /// 核对工作区入口，禁止 Git 在标记缺失时搜索父仓库
    /// </summary>
    /// <param name="path">工作区根</param>
    /// <returns>管理目录绝对路径</returns>
    internal string GitDirectory(string path)
    {
        var marker = Path.Join(path, ".git");
        if (Check(marker)?.HasFlag(FileAttributes.Directory) == true)
            return marker;
        var line = Read(marker);
        if (!line.StartsWith("gitdir: ", StringComparison.Ordinal))
            throw new InvalidDataException();
        return Resolve(path, line[8..]);
    }

    /// <summary>
    /// 检查主对象库直接声明的替代库，拒绝未经核实的嵌套借用
    /// </summary>
    /// <param name="objects">主对象库</param>
    /// <returns>按实体去重的替代对象目录</returns>
    internal IReadOnlyList<StorageLocation> Alternates(string objects)
    {
        var file = Path.Join(objects, "info", "alternates");
        if (Check(file) == null)
            return [];
        var result = new Dictionary<StorageId, StorageLocation>();
        using var reader = new StreamReader(
            Open(file),
            new UTF8Encoding(false, true),
            false,
            leaveOpen: true
        );
        foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#'))
                continue;
            var location = DirectoryAt(Resolve(objects, line));
            if (Check(Path.Join(location.Path, "info", "alternates")) != null)
                throw new UnauthorizedAccessException();
            result.TryAdd(location.Id!, location);
        }
        return result.Values.ToArray();
    }

    /// <summary>
    /// 在启动前检查所有工作树的 HEAD 与直接引用，拒绝工作树专用配置
    /// </summary>
    /// <param name="directory">工作树管理目录</param>
    /// <param name="common">共享引用根</param>
    /// <returns>阻断原因，成功时为空</returns>
    internal string? CheckHead(string directory, string common)
    {
        var head = Path.Join(directory, "HEAD");
        if (Check(head) == null)
            return "MissingHead";
        var value = Read(head);
        if (value.StartsWith("ref: ", StringComparison.Ordinal))
        {
            var reference = value[5..];
            if (
                !reference.StartsWith("refs/heads/", StringComparison.Ordinal)
                || reference.Contains("..")
                || reference.Contains('\\')
                || reference.Contains(':')
            )
                return "InvalidHead";
            var target = Path.GetFullPath(reference, common);
            if (Check(target) != null && !IsObjectId(Read(target)))
                return "InvalidHead";
        }
        else if (!IsObjectId(value))
            return "InvalidHead";
        return Check(Path.Join(directory, "config.worktree")) != null ? "UnsafeConfig" : null;
    }

    /// <summary>
    /// 拒绝无效或全零的落盘引用
    /// </summary>
    /// <param name="value">引用文件内容</param>
    /// <returns>是否为非零对象标识</returns>
    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit) && value.Any(c => c != '0');
    #endregion
}
