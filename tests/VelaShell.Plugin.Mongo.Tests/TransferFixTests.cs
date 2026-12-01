using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Plugin.Mongo.Bson;
using VelaShell.Plugin.Mongo.Transfer;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>导出的无损默认值、XLSX 的数值精度、导入的千分位、抽样的退路。不连服务器。</summary>
[TestClass]
public sealed class TransferFixTests
{
    [TestMethod]
    public void ExportDefaultsAreLossless()
    {
        Assert.AreEqual(CellConversion.None, XferField.DefaultConversionFor(BsonKind.Decimal128), "保留两位会把 0.0035 写成 0.00");
        Assert.AreEqual(CellConversion.IsoTime, XferField.DefaultConversionFor(BsonKind.Date), "本地时间不带时区、丢毫秒");
        Assert.AreEqual("0.0035", CellFormatter.Format(new BsonDecimal128(Decimal128.Parse("0.0035")), XferField.DefaultConversionFor(BsonKind.Decimal128), true));
        var at = new BsonDateTime(new DateTime(2026, 9, 27, 7, 0, 0, 123, DateTimeKind.Utc));
        Assert.AreEqual("2026-09-27T07:00:00.123Z", CellFormatter.Format(at, XferField.DefaultConversionFor(BsonKind.Date), true));
    }

    [TestMethod]
    public void XlsxNumbersFallBackToTextWhenDoubleWouldChangeTheValue()
    {
        Assert.AreEqual(9_007_199_254_740_992d, CellFormatter.Number(new BsonInt64(1L << 53), CellConversion.None));
        Assert.IsNull(CellFormatter.Number(new BsonInt64((1L << 53) + 1), CellConversion.None), "超过 2^53 的 Int64 写成文本");
        Assert.IsNull(CellFormatter.Number(new BsonInt64(long.MinValue), CellConversion.None));
        Assert.AreEqual(0.0035, CellFormatter.Number(new BsonDecimal128(Decimal128.Parse("0.0035")), CellConversion.None));
        Assert.AreEqual(86.5, CellFormatter.Number(new BsonDecimal128(Decimal128.Parse("86.50")), CellConversion.None));
        Assert.IsNull(CellFormatter.Number(new BsonDecimal128(Decimal128.Parse("1234567890.123456789")), CellConversion.None), "有效位数超过 double");
        Assert.AreEqual(1234567890.12, CellFormatter.Number(new BsonDecimal128(Decimal128.Parse("1234567890.123456789")), CellConversion.Fixed2),
            "显式选了保留两位:舍入之后能精确表示就写数字");
        Assert.AreEqual("1234567890.123456789", CellFormatter.Format(new BsonDecimal128(Decimal128.Parse("1234567890.123456789")), CellConversion.None, true));
    }

    [TestMethod]
    [DataRow("1,580", "1580")]
    [DataRow("-1,580.25", "-1580.25")]
    [DataRow("\"12,345,678.9\"", "12345678.9")]
    [DataRow("¥ 1,580.00", "1580.00")]
    [DataRow("1 580", "1580")]
    [DataRow("1_000_000", "1000000")]
    [DataRow("$42", "42")]
    public void ValidGroupingIsStripped(string input, string expected) =>
        Assert.AreEqual(expected, ImportValues.CleanNumber(input, out _));

    [TestMethod]
    [DataRow("1,5")]
    [DataRow("12,34")]
    [DataRow("1,5000")]
    [DataRow("12,34,567")]
    [DataRow("1,580 000")]
    [DataRow(",580")]
    [DataRow("1,580.")]
    public void InvalidGroupingIsAnErrorNotASilentlyDifferentNumber(string input)
    {
        Assert.AreEqual("", ImportValues.CleanNumber(input, out _));
        ConvertOutcome outcome = ImportValues.FromText(input, BsonKind.Decimal128, null);
        Assert.IsTrue(outcome.IsError, input);
        Assert.AreEqual(ImportIssueKind.BadNumber, outcome.Issue);
    }

    [TestMethod]
    public void SampleFallbackCatchesServerTimeouts()
    {
        // $sample 超时报 MongoExecutionTimeoutException:它是 MongoServerException,不是 MongoCommandException ——
        // SchemaSampler 只接 MongoCommandException 时退路永远走不到。
        Assert.IsTrue(typeof(MongoServerException).IsAssignableFrom(typeof(MongoExecutionTimeoutException)));
        Assert.IsFalse(typeof(MongoCommandException).IsAssignableFrom(typeof(MongoExecutionTimeoutException)));
        Assert.IsFalse(typeof(MongoServerException).IsAssignableFrom(typeof(OperationCanceledException)), "取消不被吞");
    }
}
