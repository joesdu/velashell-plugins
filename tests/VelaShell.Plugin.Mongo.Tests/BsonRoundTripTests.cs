using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Bson;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// Shell 写法的往返:<see cref="BsonText.Pretty" />(Shell)写出的文本经 <see cref="ShellJson.ParseDocument" /> 读回来,
/// 每个字段的值与类型都不变 —— 文档编辑器就是这么存的,没动过的字段不许被悄悄改类型或改值。
/// </summary>
[TestClass]
public sealed class BsonRoundTripTests
{
    private static BsonDocument AllTypes() => new()
    {
        { "_id", ObjectId.Parse("66f5c2a1b4d3e2f1a0b9e3b7") },
        { "str", "带 \"引号\"、反斜杠 \\ 、换行\n、制表\t 与控制字符 \u0001" },
        { "int", 42 },
        { "intNeg", -7 },
        { "long", 9_007_199_254_740_993L },
        { "longSmall", new BsonInt64(5) },
        { "doubleIntegral", 5.0 },
        { "doubleZero", 0.0 },
        { "doubleFraction", 0.1 },
        { "doubleHuge", 1e300 },
        { "doubleTiny", 5e-324 },
        { "doubleNaN", double.NaN },
        { "doublePosInf", double.PositiveInfinity },
        { "doubleNegInf", double.NegativeInfinity },
        { "decimal", Decimal128.Parse("0.0035") },
        { "decimalScaled", Decimal128.Parse("8740.00") },
        { "bool", true },
        { "date", new BsonDateTime(new DateTime(2026, 8, 27, 10, 30, 5, 123, DateTimeKind.Utc)) },
        { "dateWhole", new BsonDateTime(new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc)) },
        { "dateBeforeYear1", new BsonDateTime(-62135596800001L) },
        { "dateAfterYear9999", new BsonDateTime(253402300800000L) },
        { "dateMax", new BsonDateTime(long.MaxValue) },
        { "null", BsonNull.Value },
        { "uuid", new BsonBinaryData(Guid.Parse("3b241101-e2bb-4255-8caf-4136c566a962"), GuidRepresentation.Standard) },
        { "binary", new BsonBinaryData([1, 2, 3, 250], BsonBinarySubType.Binary) },
        { "binaryUser", new BsonBinaryData([9, 8], BsonBinarySubType.UserDefined) },
        { "binaryLegacyUuid", new BsonBinaryData(new byte[16], BsonBinarySubType.UuidLegacy) },
        { "regex", new BsonRegularExpression("^a/b.*", "im") },
        { "timestamp", new BsonTimestamp(1_787_788_800, 7) },
        { "minKey", BsonMinKey.Value },
        { "maxKey", BsonMaxKey.Value },
        { "nested", new BsonDocument { { "a", 1.0 }, { "b", new BsonArray { 1, 2.0, "x", BsonMinKey.Value } } } },
        { "array", new BsonArray { new BsonDocument("t", new BsonTimestamp(1, 2)), BsonMaxKey.Value, 3.0 } },
        { "code", new BsonJavaScript("function () { return 1; }") },
        { "dotted key", "ok" }
    };

    [TestMethod]
    public void ShellPretty_RoundTripsEveryType()
    {
        BsonDocument original = AllTypes();
        string text = BsonText.Pretty(original, EjsonMode.Shell);
        BsonDocument back = ShellJson.ParseDocument(text);
        AssertSame(original, back);
    }

    [TestMethod]
    public void ShellCompact_RoundTripsEveryType()
    {
        BsonDocument original = AllTypes();
        BsonDocument back = ShellJson.ParseDocument(BsonText.Compact(original, EjsonMode.Shell));
        AssertSame(original, back);
    }

    [TestMethod]
    public void IntegralDoubleIsWrittenWithADecimalPoint()
    {
        Assert.AreEqual("5.0", BsonText.Literal(new BsonDouble(5)));
        Assert.AreEqual(BsonType.Double, ShellJson.ParseValue(BsonText.Literal(new BsonDouble(5))).BsonType);
    }

    [TestMethod]
    public void MongoshConstructorsParse()
    {
        BsonDocument doc = ShellJson.ParseDocument("{ ts: Timestamp({ t: 10, i: 3 }), lo: MinKey(), hi: MaxKey(), list: [MinKey(), Timestamp({t:1,i:2})], s: \"Timestamp({ t: 1, i: 2 })\" }");
        Assert.AreEqual(new BsonTimestamp(10, 3), doc["ts"]);
        Assert.AreEqual(BsonMinKey.Value, doc["lo"]);
        Assert.AreEqual(BsonMaxKey.Value, doc["hi"]);
        Assert.AreEqual(BsonMinKey.Value, doc["list"][0]);
        Assert.AreEqual(new BsonTimestamp(1, 2), doc["list"][1]);
        Assert.AreEqual("Timestamp({ t: 1, i: 2 })", doc["s"].AsString, "字符串里的不动");
        Assert.AreEqual(new BsonTimestamp(4, 5), ShellJson.ParseValue("Timestamp(4, 5)"), "驱动自己的写法照旧");
    }

    [TestMethod]
    public void OutOfRangeDatesDoNotThrow()
    {
        var early = new BsonDateTime(-62135596800001L);
        Assert.AreEqual("new Date(-62135596800001)", BsonText.Literal(early));
        Assert.AreEqual("-62135596800001", BsonText.IsoDate(early));
        Assert.AreEqual("2026-08-27T00:00:00Z", BsonText.IsoDate(new BsonDateTime(new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc))));
    }

    private static void AssertSame(BsonDocument expected, BsonDocument actual)
    {
        Assert.AreEqual(expected.ElementCount, actual.ElementCount);
        foreach (BsonElement element in expected)
        {
            Assert.IsTrue(actual.TryGetValue(element.Name, out BsonValue value), element.Name);
            AssertSameValue(element.Value, value, element.Name);
        }
    }

    private static void AssertSameValue(BsonValue expected, BsonValue actual, string path)
    {
        Assert.AreEqual(expected.BsonType, actual.BsonType, path);
        switch (expected)
        {
            case BsonDocument doc:
                AssertSame(doc, actual.AsBsonDocument);
                break;
            case BsonArray array:
                Assert.AreEqual(array.Count, actual.AsBsonArray.Count, path);
                for (int i = 0; i < array.Count; i++)
                {
                    AssertSameValue(array[i], actual.AsBsonArray[i], $"{path}[{i}]");
                }
                break;
            case BsonDouble d when double.IsNaN(d.Value):
                Assert.IsTrue(double.IsNaN(actual.AsDouble), path);
                break;
            case BsonDecimal128 m:
                Assert.AreEqual(m.Value.ToString(), actual.AsDecimal128.ToString(), path + " 小数位要保留");
                break;
            default:
                Assert.AreEqual(expected, actual, path);
                break;
        }
    }
}
