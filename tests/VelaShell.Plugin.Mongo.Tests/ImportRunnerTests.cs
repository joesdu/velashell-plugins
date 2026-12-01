using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Plugin.Mongo.Bson;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Transfer;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 导入执行器的边界:出错即停时出错行之前的好行照样落盘、取消返回部分结果而不是抛出、
/// 备份文件名按导出同一套规则清洗(集合名里的 <c>:</c> 不能落成 NTFS 备用数据流)。
/// 写服务器的测试只碰自己建的 <c>velashell_transfer_*</c> 库,收尾 drop 掉。
/// </summary>
[TestClass]
public sealed class ImportRunnerTests
{
    private static readonly ImportColumn[] Columns =
    [
        new() { Source = "n", Index = 0, Target = "n", Kind = BsonKind.Int32 },
        new() { Source = "name", Index = 1, Target = "name", Kind = BsonKind.String }
    ];

    [TestMethod]
    public async Task StopOnError_flushes_the_rows_before_the_bad_one()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        try
        {
            // 第 6 行的 n 不是整数:前 5 行还攒在批里(批大小 1000),叫停时要先写进去。
            string csv = WriteCsv(dir, 10, badRow: 6);
            ImportResult result = await ImportRunner.RunAsync(connection, Job(db, "items", csv, dir) with { StopOnError = true },
                new Loc("zh-CN"), null, CancellationToken.None);
            Assert.IsTrue(result.Stopped);
            Assert.IsFalse(result.Cancelled);
            Assert.IsNull(result.Failure);
            Assert.AreEqual(6, result.Rows);
            Assert.AreEqual(5, result.Inserted);
            Assert.AreEqual(1, result.Skipped);
            Assert.IsNotNull(result.ErrorReport);
            long count = await connection.Collection(db, "items").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
            Assert.AreEqual(5, count);
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Cancellation_returns_a_partial_result_instead_of_throwing()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        try
        {
            string csv = WriteCsv(dir, 10, badRow: 2);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();
            ImportResult result = await ImportRunner.RunAsync(connection, Job(db, "items", csv, dir), new Loc("zh-CN"), null, cts.Token);
            Assert.IsTrue(result.Cancelled);
            Assert.IsNull(result.Failure);
            Assert.AreEqual(0, result.Inserted);
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Backup_file_name_is_sanitized()
    {
        await TestServer.RequireAsync();
        await using MongoConnection connection = await TestServer.OpenAsync();
        string db = $"velashell_transfer_{Guid.NewGuid():N}"[..28];
        string dir = ExportTests.TempDir();
        const string collection = "imp:bk";
        try
        {
            await connection.Collection(db, collection).InsertManyAsync(
                [new BsonDocument { { "n", 1 }, { "name", "old" } }, new BsonDocument { { "n", 2 }, { "name", "old" } }]);
            string csv = WriteCsv(dir, 3, badRow: 0);
            ImportResult result = await ImportRunner.RunAsync(connection, Job(db, collection, csv, dir) with
            {
                Rules = new ImportRules { Mode = ImportWriteMode.Upsert, MatchKey = "n" },
                Backup = true
            }, new Loc("zh-CN"), null, CancellationToken.None);
            Assert.IsNull(result.Failure);
            Assert.IsNotNull(result.BackupFile);
            string name = Path.GetFileName(result.BackupFile);
            Assert.DoesNotContain(":", name);
            Assert.AreEqual(dir, Path.GetDirectoryName(result.BackupFile));
            string[] lines = await File.ReadAllLinesAsync(result.BackupFile);
            Assert.HasCount(2, lines);
        }
        finally
        {
            await connection.Client.DropDatabaseAsync(db);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static ImportJob Job(string db, string collection, string csv, string dir) => new()
    {
        Database = db,
        Collection = collection,
        Source = ImportSource.Sniff(csv),
        Columns = Columns,
        Rules = new ImportRules(),
        ReportDirectory = dir
    };

    /// <summary><c>n,name</c> 两列;<paramref name="badRow" />(从 1 数,0 = 没有)那一行的 n 不是整数。</summary>
    private static string WriteCsv(string dir, int rows, int badRow)
    {
        var text = new StringBuilder("n,name\r\n");
        for (int i = 1; i <= rows; i++)
        {
            _ = text.Append(i == badRow ? "abc" : i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(",row").Append(i).Append("\r\n");
        }
        string path = Path.Combine(dir, "items.csv");
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        return path;
    }
}
