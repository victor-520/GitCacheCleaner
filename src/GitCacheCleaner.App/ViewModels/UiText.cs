using GitCacheCleaner.Core;

namespace GitCacheCleaner.App.ViewModels;

/// <summary>
/// 主窗口中英文文案与逻辑容量显示规则
/// </summary>
/// <param name="english">是否使用英文</param>
public sealed class UiText(bool english)
{
    #region Prop
    /// <summary>
    /// 按稳定键取当前语言的显示文本
    /// </summary>
    /// <param name="key">界面文案键</param>
    public string this[string key] =>
        key switch
        {
            "ReadOnly" => english ? "Read-only analysis" : "只读分析",
            "Add" => english ? "Add folder (_O)" : "添加目录 (_O)",
            "Remove" => english ? "Remove root (_R)" : "移除选中根 (_R)",
            "Refresh" => english ? "Refresh (F5)" : "刷新 (F5)",
            "Pause" => english ? "Pause (_P)" : "暂停 (_P)",
            "Resume" => english ? "Resume (_P)" : "继续 (_P)",
            "Cancel" => english ? "Cancel (Esc)" : "取消 (Esc)",
            "Json" => english ? "Export JSON (_J)" : "导出 JSON (_J)",
            "Csv" => english ? "Export CSV (_V)" : "导出 CSV (_V)",
            "CopyLog" => english ? "Copy redacted log (_L)" : "复制脱敏日志 (_L)",
            "Destination" => english
                ? "Export all results with local paths outside repositories and scan roots"
                : "导出全部结果（含本地路径），请选择仓库和扫描范围外的本地目录",
            "Saved" => english ? "Saved" : "已保存",
            "SaveError" => english
                ? "Export failed. Check the destination and write access."
                : "导出失败，请检查目录范围和写入权限。",
            "CopyError" => english ? "Clipboard unavailable" : "剪贴板不可用",
            "Roots" => english ? "Scan roots" : "扫描根",
            "Hint" => english
                ? "Drop local folders. F5 scans all roots."
                : "拖入本地目录，按 F5 扫描全部根目录。",
            "Search" => english ? "Search paths (Ctrl+F)" : "搜索路径 (Ctrl+F)",
            "Selected" => english ? "Selected" : "已选",
            "All" => english ? "All candidates" : "全部候选",
            "Logical" => english ? "Logical size" : "逻辑大小",
            "Details" => english ? "Diagnostics" : "诊断与建议",
            "Pick" => english ? "Select a row for diagnostics" : "选择仓库查看诊断",
            "Name" => english ? "Repository" : "仓库",
            "Path" => english ? "Path" : "路径",
            "Objects" => english ? "Git objects" : "Git 对象",
            "Work" => english ? "Worktree" : "工作区",
            "Total" => english ? "Total" : "总大小",
            "Estimate" => english ? "Reclaimable" : "预计可回收",
            "Risk" => english ? "Risk" : "风险",
            "Coverage" => english ? "Coverage" : "完整性",
            "Time" => english ? "Scanned" : "扫描时间",
            "Known" => english ? "Complete" : "完整",
            "Partial" => english ? "Partial" : "部分",
            "Unknown" => english ? "Unknown" : "未知",
            "NotApplicable" => english ? "N/A" : "不适用",
            "Blocked" => english ? "Blocked" : "有阻断项",
            "Warning" => english ? "Review" : "需关注",
            "Clear" => english ? "No risks detected" : "未发现风险",
            "Idle" => english ? "Ready" : "等待扫描",
            "Loading" => english ? "Scanning" : "扫描中",
            "Paused" => english ? "Pause requested" : "已请求暂停",
            "Stopping" => english ? "Cancelling" : "正在取消",
            "Cancelled" => english ? "Cancelled · incomplete" : "已取消，范围不完整",
            "Failed" => english ? "Scan failed · incomplete" : "扫描失败，范围不完整",
            "Empty" => english ? "No repositories found" : "未发现仓库",
            "Done" => english ? "Scan finished" : "扫描结束",
            "NoMatch" => english ? "No matches" : "没有匹配项",
            "Invalid" => english ? "Choose a local subfolder" : "请选择本地子目录",
            "Language" => english ? "Switch language" : "切换语言",
            "Theme" => english ? "Toggle theme" : "切换明暗主题",
            "Unavailable" => english ? "Unverified" : "未验证",
            "Advice" => english
                ? "Check the evidence, permissions and scan scope."
                : "请核对诊断证据、访问权限及扫描范围。",
            "Gap" => english ? "Measurement gap" : "计量缺口",
            "Allocated" => english ? "Allocated" : "磁盘分配",
            _ => key,
        };
    #endregion

    #region 容量展示
    /// <summary>
    /// 显示逻辑字节数并保留部分与未知状态
    /// </summary>
    /// <param name="value">按存储身份汇总的结果</param>
    /// <returns>带单位或状态的文本</returns>
    public string Size(ByteCount value)
    {
        if (value.Bytes is not { } bytes)
            return this[value.State.ToString()];
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        double amount = (double)bytes;
        int unit = 0;
        while (amount >= 1024 && unit < units.Length - 1)
        {
            amount /= 1024;
            unit++;
        }
        var label = $"{amount:0.##} {units[unit]}";
        return value.State == Completeness.Partial ? $"{label} ({this["Partial"]})" : label;
    }
    #endregion
}
