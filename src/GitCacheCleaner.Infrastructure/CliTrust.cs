using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using GitCacheCleaner.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 在启动前静态检查 Windows 安装来源和用户授权的仓库边界
/// </summary>
internal static class CliTrust
{
    #region 安装来源
    /// <summary>
    /// 仅从机器安装目录定位原生程序，手选启动器也映射到对应的原生程序
    /// </summary>
    /// <param name="tool">待定位的工具</param>
    /// <param name="selected">手选绝对路径，空引用表示自动查找</param>
    /// <returns>通过检查的程序路径，缺失或来源不可信时为空</returns>
    internal static string? Locate(ToolKind tool, string? selected)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (tool == ToolKind.GitSizer)
        {
            var sizer = Path.Combine(programs, "git-sizer", "git-sizer.exe");
            return
                (selected == null || sizer.Equals(selected, StringComparison.OrdinalIgnoreCase))
                && Local(sizer)
                && File.Exists(sizer)
                ? sizer
                : null;
        }
        if (tool is not (ToolKind.Git or ToolKind.GitLfs))
            return null;
        var name = tool == ToolKind.Git ? "git.exe" : "git-lfs.exe";
        var installed =
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\GitForWindows", "InstallPath", null)
            as string;
        foreach (var root in new[] { installed, Path.Combine(programs, "Git") })
        {
            if (string.IsNullOrEmpty(root))
                continue;
            foreach (var platform in new[] { "ucrt64", "mingw64" })
            {
                var exe = Path.Combine(root, platform, "bin", name);
                var launcher = Path.Combine(root, "cmd", name);
                if (
                    selected != null
                    && !exe.Equals(selected, StringComparison.OrdinalIgnoreCase)
                    && !(
                        launcher.Equals(selected, StringComparison.OrdinalIgnoreCase)
                        && Local(launcher)
                        && File.Exists(launcher)
                    )
                )
                    continue;
                if (Local(exe) && File.Exists(exe))
                    return exe;
            }
        }
        return null;
    }

    #endregion


    #region 存储身份
    /// <summary>
    /// 从保持打开的文件句柄取得卷序列号与文件索引
    /// </summary>
    /// <param name="file">本次探测和执行期间锁定的工具</param>
    /// <returns>无法确认时为空</returns>
    internal static StorageId? Identity(FileStream file) => Identity(file.SafeFileHandle);

    /// <summary>
    /// 为已通过边界检查的目录或索引读取实体键，不跟随末级重解析点
    /// </summary>
    /// <param name="path">已核实的本地路径</param>
    /// <returns>无法取得实体键时为空</returns>
    internal static StorageId? StorageIdentity(string path)
    {
        using var handle = CreateFileW(
            path,
            0,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            0x02200000,
            IntPtr.Zero
        );
        return handle.IsInvalid ? null : Identity(handle);
    }

    /// <summary>
    /// 以目录兼容模式打开文件系统实体
    /// </summary>
    /// <param name="path">实体路径</param>
    /// <param name="access">请求的访问权限</param>
    /// <param name="share">共享方式</param>
    /// <param name="security">默认安全属性</param>
    /// <param name="mode">仅打开已有实体</param>
    /// <param name="flags">目录访问与重解析控制</param>
    /// <param name="template">空模板句柄</param>
    /// <returns>由调用方释放的句柄</returns>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string path,
        uint access,
        FileShare share,
        IntPtr security,
        FileMode mode,
        uint flags,
        IntPtr template
    );

    /// <summary>
    /// 对文件和目录采用相同的卷序列号与文件索引编码
    /// </summary>
    /// <param name="handle">打开的实体</param>
    /// <returns>无法核实时为空</returns>
    private static StorageId? Identity(SafeFileHandle handle)
    {
        var info = new uint[13];
        return
            GetFileInformationByHandle(handle, info)
            && info[7] != 0
            && (info[0] & (uint)FileAttributes.ReparsePoint) == 0
            && (info[11] != 0 || info[12] != 0)
            ? new StorageId(info[7].ToString("X8"), $"{info[11]:X8}{info[12]:X8}")
            : null;
    }

    /// <summary>
    /// 读取 Win32 的 BY_HANDLE_FILE_INFORMATION 固定布局
    /// </summary>
    /// <param name="handle">文件句柄</param>
    /// <param name="info">按 DWORD 存放的十三个字段</param>
    /// <returns>系统调用是否成功</returns>
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, [Out] uint[] info);
    #endregion

    #region 路径边界
    /// <summary>
    /// 从盘根逐层核查固定盘路径，遇到重解析点即停止
    /// </summary>
    /// <param name="path">未经展开的本地路径</param>
    /// <returns>是否为存在的规范路径</returns>
    internal static bool Local(string path)
    {
        if (
            !OperatingSystem.IsWindows()
            || path.Length < 4
            || !char.IsAsciiLetter(path[0])
            || path[1] != ':'
            || path[2] != '\\'
            || path.AsSpan(3).Contains(':')
            || Path.GetFullPath(path) != path
            || new DriveInfo(path[..3]).DriveType != DriveType.Fixed
        )
            return false;
        string current = path[..3];
        foreach (var part in path[3..].Split('\\'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' '))
                return false;
            current = Path.Combine(current, part);
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 限定在指定根下的普通仓库，不允许向父目录回退或跳转到其他存储
    /// </summary>
    /// <param name="root">用户明确批准的根目录</param>
    /// <param name="path">候选工作区</param>
    /// <returns>阻断原因，允许读取时为空</returns>
    internal static string? Check(string root, string path)
    {
        if (
            !(path == root || path.StartsWith(root + "\\", StringComparison.Ordinal))
            || !Local(root)
            || !Local(path)
        )
            return "UntrustedPath";
        string git = Path.Combine(path, ".git");
        foreach (
            var directory in new[] { git, Path.Combine(git, "objects"), Path.Combine(git, "refs") }
        )
            if (!Local(directory) || !Directory.Exists(directory))
                return "UntrustedPath";
        if (!Local(Path.Combine(git, "HEAD")) || !File.Exists(Path.Combine(git, "HEAD")))
            return "UntrustedPath";
        foreach (var entry in new[] { "commondir", "config.worktree", "objects\\info\\alternates" })
        {
            var current = git;
            foreach (var part in entry.Split('\\'))
            {
                current = Path.Combine(current, part);
                try
                {
                    if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                        return "UntrustedPath";
                }
                catch (FileNotFoundException)
                {
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    break;
                }
                if (current == Path.Combine(git, entry))
                    return "UnsafeConfig";
            }
        }
        var config = Path.Combine(git, "config");
        return Local(config) ? null : "UnsafeConfig";
    }
    #endregion

    #region 配置审查
    /// <summary>
    /// 仅接受基础仓库和远程跟踪配置，拒绝包含、续行及未知扩展
    /// </summary>
    /// <param name="file">由调用方保持只读打开至查询结束的本地配置</param>
    /// <returns>是否只含已知的被动配置</returns>
    internal static bool SafeConfig(FileStream file) => SafeConfig(file, null, null, out _);

    /// <summary>
    /// 仅身份查询接受与已核实布局一致的工作区、裸库及部分克隆声明
    /// </summary>
    /// <param name="file">查询期间保持打开的配置</param>
    /// <param name="bare">预期裸库状态，空值沿用普通目录查询规则</param>
    /// <param name="root">允许的子模块工作区</param>
    /// <param name="partial">是否声明部分克隆或承诺远端</param>
    /// <returns>所有配置项是否通过审查</returns>
    internal static bool SafeConfig(FileStream file, bool? bare, string? root, out bool partial) =>
        SafeConfig(file, bare, root, out partial, out _);

    /// <summary>
    /// 只接受单一、未转义的 LFS 存储路径，调用工具前仍需核实路径边界
    /// </summary>
    /// <param name="file">仓库配置</param>
    /// <param name="bare">预期裸库状态</param>
    /// <param name="root">已核实的工作区</param>
    /// <param name="partial">部分克隆标志</param>
    /// <param name="storage">本地媒体存储基目录</param>
    /// <returns>是否符合白名单</returns>
    internal static bool SafeConfig(
        FileStream file,
        bool? bare,
        string? root,
        out bool partial,
        out string? storage
    )
    {
        storage = null;
        partial = false;
        if (file.Length > 65536)
            return false;
        using var reader = new StreamReader(
            file,
            new UTF8Encoding(false, true),
            false,
            leaveOpen: true
        );
        string section = "";
        const RegexOptions options =
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        foreach (var raw in reader.ReadToEnd().Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Contains('\\') || raw.Contains('\0') || raw.Contains('\r'))
                return false;
            var line = raw.Trim(' ', '\t');
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;
            if (line[0] == '[')
            {
                var header = Regex.Match(
                    line,
                    @"^\[(core|lfs|extensions|remote ""[^""]+""|branch ""[^""]+""|submodule ""[^""]+"")\]$",
                    options
                );
                if (!header.Success)
                    return false;
                section = header.Groups[1].Value.Split(' ')[0].ToLowerInvariant();
                if (bare == null && section is "extensions" or "submodule" or "lfs")
                    return false;
                continue;
            }
            if (bare != null)
            {
                if (
                    section == "lfs"
                    && storage == null
                    && Regex.IsMatch(line, @"^storage\s*=\s*[^""#;~%\t]+$", options)
                )
                {
                    storage = line[(line.IndexOf('=') + 1)..].Trim();
                    if (storage.Length == 0)
                        return false;
                    continue;
                }
                if (section == "core" && Regex.IsMatch(line, @"^bare\s*=\s*(true|false)$", options))
                {
                    if (line.EndsWith("true", StringComparison.OrdinalIgnoreCase) != bare)
                        return false;
                    continue;
                }
                if (
                    section == "core"
                    && Regex.IsMatch(line, @"^repositoryformatversion\s*=\s*1$", options)
                )
                    continue;
                if (
                    section == "core"
                    && root != null
                    && Regex.IsMatch(line, @"^worktree\s*=\s*[^""#;~%]+$", options)
                )
                {
                    var target = line[(line.IndexOf('=') + 1)..].Trim();
                    if (
                        (
                            Path.IsPathRooted(target)
                            && (
                                !Path.IsPathFullyQualified(target) || !char.IsAsciiLetter(target[0])
                            )
                        )
                        || Path.GetFullPath(target, Path.GetDirectoryName(file.Name)!) != root
                    )
                        return false;
                    continue;
                }
                if (
                    section == "submodule"
                    && Regex.IsMatch(line, @"^(active\s*=\s*(true|false)$|url\s*=)", options)
                )
                    continue;
                if (
                    (
                        section == "extensions"
                        && Regex.IsMatch(line, @"^partialclone\s*=\s*\S+$", options)
                    )
                    || (
                        section == "remote"
                        && Regex.IsMatch(
                            line,
                            @"^(promisor\s*=\s*true|partialclonefilter\s*=\s*\S+)$",
                            options
                        )
                    )
                )
                {
                    partial = true;
                    continue;
                }
            }
            var pattern = section switch
            {
                "core" =>
                    @"^(repositoryformatversion\s*=\s*0|bare\s*=\s*false|(filemode|ignorecase|logallrefupdates|symlinks|autocrlf|longpaths|precomposeunicode)\s*=\s*(true|false))$",
                "remote" => @"^(url|fetch)\s*=",
                "branch" => @"^(remote|merge)\s*=",
                _ => null,
            };
            if (pattern == null || !Regex.IsMatch(line, pattern, options))
                return false;
        }
        return true;
    }
    #endregion
}
