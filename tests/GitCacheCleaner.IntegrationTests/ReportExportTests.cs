using System.Numerics;
using System.Text;
using System.Text.Json;
using GitCacheCleaner.Core;
using GitCacheCleaner.Infrastructure;
using Microsoft.VisualBasic.FileIO;
using Xunit;

namespace GitCacheCleaner.IntegrationTests;

/// <summary>
/// 仅在独占输出目录中验证模拟快照，无需外部进程
/// </summary>
public sealed class ReportExportTests : IDisposable
{
    #region Field
    /// <summary>
    /// 不可出现在报告中的模拟凭据
    /// </summary>
    private const string Url =
        "https://user:private-value@example.invalid/repo?token=private-value";

    /// <summary>
    /// 每例独立的新目录
    /// </summary>
    private readonly string root = Path.Join(
        AppContext.BaseDirectory,
        "report-" + Guid.NewGuid().ToString("N")
    );
    #endregion

    #region Ctor
    /// <summary>
    /// 逐段检查固定盘和重解析点
    /// </summary>
    public ReportExportTests()
    {
        Assert.True(CliTrust.Local(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)));
        Assert.False(Path.Exists(root));
        Directory.CreateDirectory(root);
        Assert.True(CliTrust.Local(root));
    }
    #endregion

    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        Assert.True(CliTrust.Local(root));
        foreach (var name in new[] { "scan.json", "scan.csv" })
        {
            var path = Path.Join(root, name);
            if (!File.Exists(path))
                continue;
            Assert.True(CliTrust.Local(path));
            File.Delete(path);
        }
        Directory.Delete(root);
    }
    #endregion

    #region 报告验收
    /// <summary>
    /// 构造同一实体别名、工作区子集及不可信诊断
    /// </summary>
    /// <param name="candidate">用于表格转义验证的候选名</param>
    /// <returns>只包含模拟数据的快照</returns>
    private static ScanReport Sample(string candidate = "中文")
    {
        var id = Guid.NewGuid();
        var time = DateTimeOffset.UnixEpoch;
        var location = new StorageLocation("本地", new("volume", "file"));
        var m = new Measurement(
            location,
            StorageCategory.WorkingTree,
            ByteCount.Known(BigInteger.One << 80),
            ByteCount.Unknown("stderr-private"),
            "stderr-private",
            time
        );
        var row = new RepositoryScan(
            id,
            candidate,
            new(location, location, [new(Url, null)], null, false, null, null),
            [],
            [m, m with { Category = StorageCategory.BuildCache, Logical = ByteCount.Known(0) }],
            [
                new("Busy", Url, "stderr-private", [RepositoryAction.Compact], true, Url),
                new("stderr-private", Url, Url, [], false, Url),
            ],
            Completeness.Known
        );
        return new(
            id,
            time,
            time.AddSeconds(1),
            "Done",
            [Url],
            ["password=private-value"],
            [row, row with { CandidatePath = Url }]
        );
    }

    /// <summary>
    /// 用独占文件回读并确认第二次创建不会改变内容
    /// </summary>
    /// <param name="report">模拟快照</param>
    /// <param name="csv">输出格式</param>
    /// <returns>原始文件内容</returns>
    private byte[] Read(ScanReport report, bool csv)
    {
        var path = Path.Join(root, csv ? "scan.csv" : "scan.json");
        ReportExport.WriteNew(report, path, csv);
        var bytes = File.ReadAllBytes(path);
        Assert.Throws<IOException>(() => ReportExport.WriteNew(report, path, !csv));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        return bytes;
    }

    /// <summary>
    /// 核对版本、时间、身份、去重、超大字节和未知值
    /// </summary>
    [Fact]
    public void JsonRoundTrip()
    {
        var report = Sample();
        using var doc = JsonDocument.Parse(Read(report, false));
        var json = doc.RootElement;
        Assert.Equal("1.0", json.GetProperty("SchemaVersion").GetString());
        Assert.Equal("Known", json.GetProperty("Coverage").GetString());
        Assert.Equal(
            "WorkingTree",
            json.GetProperty("AllocatedGaps")[0].GetProperty("Category").GetString()
        );
        Assert.Equal(report.Ended, json.GetProperty("Ended").GetDateTimeOffset());
        Assert.Equal(
            "1208925819614629174706176",
            json.GetProperty("Logical").GetProperty("Bytes").GetString()
        );
        Assert.Equal("Unknown", json.GetProperty("Allocated").GetProperty("State").GetString());
        Assert.Equal(
            JsonValueKind.Null,
            json.GetProperty("Allocated").GetProperty("Bytes").ValueKind
        );
        var row = json.GetProperty("Repositories")[0];
        Assert.Equal("中文", row.GetProperty("Candidate").GetString());
        Assert.Equal(
            "file",
            row.GetProperty("Storage")[0].GetProperty("Location").GetProperty("FileId").GetString()
        );
        Assert.Equal(
            "0",
            row.GetProperty("Measurements")[1]
                .GetProperty("Logical")
                .GetProperty("Bytes")
                .GetString()
        );
        Assert.True(row.GetProperty("Risks")[0].GetProperty("Blocks").GetBoolean());
    }

    /// <summary>
    /// 没有候选的中断扫描不能报告为已知零字节
    /// </summary>
    [Fact]
    public void InterruptedWithoutRows()
    {
        var time = DateTimeOffset.UnixEpoch;
        var report = new ScanReport(Guid.NewGuid(), time, time, "Cancelled", [], [], []);
        using var doc = JsonDocument.Parse(Read(report, false));
        var json = doc.RootElement;
        Assert.Equal("Partial", json.GetProperty("Coverage").GetString());
        Assert.Equal("Cancelled", json.GetProperty("Outcome").GetString());
        Assert.Equal(
            JsonValueKind.Null,
            json.GetProperty("Logical").GetProperty("Bytes").ValueKind
        );
        Assert.Empty(json.GetProperty("Repositories").EnumerateArray());
        Assert.Contains("\"Partial\"", Encoding.UTF8.GetString(Read(report, true)));
    }

    /// <summary>
    /// 用独立解析器检查换行、双引号、中文和危险前缀
    /// </summary>
    /// <param name="prefix">候选名前缀</param>
    [Theory]
    [InlineData("")]
    [InlineData("=")]
    [InlineData(" +")]
    [InlineData("-")]
    [InlineData("@")]
    [InlineData("\t=")]
    [InlineData("\uFEFF＝")]
    [InlineData("\r\n+")]
    public void CsvCells(string prefix)
    {
        var name = prefix + "中文,\"仓库\"\r\n下一行";
        var bytes = Read(Sample(name), true);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        using var parser = new TextFieldParser(new MemoryStream(bytes), Encoding.UTF8)
        {
            TrimWhiteSpace = false,
        };
        parser.SetDelimiters(",");
        var header = parser.ReadFields()!;
        var total = parser.ReadFields()!;
        Assert.Equal("1208925819614629174706176", total[11]);
        Assert.Equal("Unknown", total[12]);
        Assert.Empty(total[13]);
        int count = 0;
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields()!;
            Assert.Equal(header.Length, fields.Length);
            if (fields[2] != "Repository" || fields[3] != "1")
                continue;
            count++;
            Assert.Equal(
                prefix == "@" ? "[redacted]"
                    : prefix == "" ? name
                    : "'" + name,
                fields[4]
            );
        }
        Assert.Equal(1, count);
    }

    /// <summary>
    /// 自由文本、凭据 URL 和本地路径不进入剪贴板
    /// </summary>
    [Fact]
    public void Redaction()
    {
        var report = Sample();
        var log = ReportExport.Log(report);
        Assert.DoesNotContain("中文", log);
        foreach (
            var text in new[]
            {
                log,
                Encoding.UTF8.GetString(Read(report, true)),
                Encoding.UTF8.GetString(Read(report, false)),
            }
        )
        {
            Assert.Contains("Busy", text);
            Assert.DoesNotContain("private-value", text);
            Assert.DoesNotContain("example.invalid", text);
            Assert.DoesNotContain("stderr-private", text);
        }
    }

    /// <summary>
    /// 拒绝向扫描根及非本地地址导出
    /// </summary>
    [Fact]
    public void RejectUnsafeDestination()
    {
        var report = Sample() with { Roots = [root] };
        Assert.Throws<UnauthorizedAccessException>(() => ReportExport.Save(report, root, false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ReportExport.Save(report, @"\\invalid\share", true)
        );
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }
    #endregion
}
