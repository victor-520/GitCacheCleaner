using System.Numerics;
using System.Runtime.InteropServices;
using GitCacheCleaner.Core;
using Microsoft.Win32.SafeHandles;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 累计一个分类内的不同文件，跨范围硬链接无法确定独占分配量
/// </summary>
internal sealed class FileUsage
{
    #region Field
    /// <summary>
    /// 仅为存在多个链接的文件保留实体键
    /// </summary>
    private readonly HashSet<StorageId> _links = [];

    /// <summary>
    /// 已读取文件的逻辑长度
    /// </summary>
    private BigInteger _length;

    /// <summary>
    /// 文件系统报告的分配量，缺少证据后停止累计
    /// </summary>
    private BigInteger? _allocated = BigInteger.Zero;
    #endregion

    #region 文件计量
    /// <summary>
    /// 从同一句柄读取长度、链接数和分配量，压缩及稀疏文件另查实际存储量
    /// </summary>
    /// <param name="path">通过范围检查的普通文件</param>
    /// <param name="attributes">枚举时的文件属性</param>
    internal void Add(string path, FileAttributes attributes)
    {
        using var file = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete
        );
        var id = CliTrust.Identity(file) ?? throw new IOException();
        // FILE_STANDARD_INFO 的前两项为分配量和文件长度，随后是 DWORD 链接数。
        var info = new long[3];
        if (!GetFileInformationByHandleEx(file.SafeFileHandle, 1, info, 24))
            throw new IOException();
        if ((uint)info[2] > 1)
        {
            _allocated = null;
            if (!_links.Add(id))
                return;
        }
        _length += info[1];
        if (
            (attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0
            && !GetFileInformationByHandleEx(file.SafeFileHandle, 8, info, 24)
        )
            _allocated = null;
        if (info[0] < 0)
            _allocated = null;
        _allocated += info[0];
    }

    /// <summary>
    /// 范围不完整时不把已读部分伪装成完整值
    /// </summary>
    /// <param name="location">分项根目录</param>
    /// <param name="category">业务分类</param>
    /// <param name="gap">无法完整读取的原因</param>
    /// <returns>两种口径独立标记的计量结果</returns>
    internal Measurement Result(
        StorageLocation location,
        StorageCategory category,
        string? gap = null
    ) =>
        new(
            location,
            category,
            gap == null ? ByteCount.Known(_length) : ByteCount.Unknown(gap),
            gap == null && _allocated is { } bytes
                ? ByteCount.Known(bytes)
                : ByteCount.Unknown(gap ?? "硬链接或分配量无法核实"),
            "文件遍历（分类内按实体去重）",
            DateTimeOffset.UtcNow
        );

    /// <summary>
    /// 读取 Windows 文件标准信息或压缩信息
    /// </summary>
    /// <param name="handle">文件句柄</param>
    /// <param name="kind">信息类别</param>
    /// <param name="buffer">接收原生结构的缓冲区</param>
    /// <param name="size">缓冲区字节数</param>
    /// <returns>系统是否返回有效信息</returns>
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int kind,
        [Out] long[] buffer,
        uint size
    );
    #endregion
}
