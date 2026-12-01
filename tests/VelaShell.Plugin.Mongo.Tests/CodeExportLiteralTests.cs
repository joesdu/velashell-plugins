using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Shell;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 「导出为代码」的字面量:UUID 要求的客户端设置、Timestamp / Binary / MinKey 的构造器、Int64、NaN / ∞、越界日期,
/// 以及四种语言里字符串的转义(引号、换行、控制字符、U+2028)。
/// </summary>
[TestClass]
public sealed class CodeExportLiteralTests
{
    private static ShellCommand Parse(string text) => ShellParser.Parse(ShellScript.Split(text)[0]);

    private static readonly ShellCommand Insert = Parse(
        "db.events.insertOne({ u: UUID(\"3b241101-e2bb-4255-8caf-4136c566a962\"), b: BinData(0, \"AQID\"), ts: Timestamp(1700000000, 3), " +
        "n: NumberLong(\"5\"), d: 5.0, nan: NaN, inf: Infinity, ninf: -Infinity, lo: MinKey(), hi: MaxKey() })");

    [TestMethod]
    public void Python_ConstructorsAndUuidRepresentation()
    {
        string code = CodeExport.Generate(Insert, "shop", CodeTarget.Python);
        Assert.Contains("MongoClient(\"mongodb://localhost:27017\", uuidRepresentation=\"standard\")", code);
        Assert.Contains("uuid.UUID(\"3b241101-e2bb-4255-8caf-4136c566a962\")", code);
        Assert.Contains("Binary(base64.b64decode(\"AQID\"), 0)", code);
        Assert.Contains("Timestamp(1700000000, 3)", code);
        Assert.Contains("from bson.timestamp import Timestamp", code);
        Assert.Contains("Int64(5)", code);
        Assert.Contains("\"d\": 5.0", code);
        Assert.Contains("float(\"nan\")", code);
        Assert.Contains("float(\"inf\")", code);
        Assert.Contains("float(\"-inf\")", code);
        Assert.Contains("MinKey()", code);
        Assert.DoesNotContain("NaN.0", code);

        string plain = CodeExport.Generate(Parse("db.events.find({ a: 1 })"), "shop", CodeTarget.Python);
        Assert.DoesNotContain("uuidRepresentation", plain, "没用到 UUID 就不改客户端设置");
    }

    [TestMethod]
    public void Java_ConstructorsAndUuidRepresentation()
    {
        string code = CodeExport.Generate(Insert, "shop", CodeTarget.Java);
        Assert.Contains(".uuidRepresentation(UuidRepresentation.STANDARD)", code);
        Assert.Contains("import org.bson.UuidRepresentation;", code);
        Assert.Contains("UUID.fromString(\"3b241101-e2bb-4255-8caf-4136c566a962\")", code);
        Assert.Contains("new Binary((byte) 0, Base64.getDecoder().decode(\"AQID\"))", code);
        Assert.Contains("new BsonTimestamp(1700000000, 3)", code);
        Assert.Contains("Double.NaN", code);
        Assert.Contains("Double.POSITIVE_INFINITY", code);
        Assert.Contains("Double.NEGATIVE_INFINITY", code);
        Assert.Contains("new MaxKey()", code);
        Assert.DoesNotContain("NaN.0", code);
        Assert.DoesNotContain("\"Timestamp", code, "不再把 Timestamp 写成字符串");
    }

    [TestMethod]
    public void Node_And_CSharp_Constructors()
    {
        string node = CodeExport.Generate(Insert, "shop", CodeTarget.NodeJs);
        Assert.Contains("new Binary(Buffer.from(\"AQID\", \"base64\"), 0)", node);
        Assert.Contains("new Timestamp({ t: 1700000000, i: 3 })", node);
        Assert.Contains("new Double(5)", node);
        Assert.Contains("nan: NaN", node);
        Assert.Contains("inf: Infinity", node);
        Assert.Contains("new MinKey()", node);

        string csharp = CodeExport.Generate(Insert, "shop", CodeTarget.CSharp);
        Assert.Contains("double.NaN", csharp);
        Assert.Contains("double.PositiveInfinity", csharp);
        Assert.Contains("new BsonTimestamp(1700000000, 3)", csharp);
        Assert.DoesNotContain("NaN.0", csharp);
    }

    [TestMethod]
    public void OutOfRangeDatesUseMillisecondConstructors()
    {
        var command = new ShellCommand
        {
            Statement = new ShellStatement(0, "", 0),
            Kind = ShellCommandKind.Collection,
            Collection = "events",
            Method = new ShellCall("insertOne", 0, [new ShellArgument("", 0, new BsonDocument("at", new BsonDateTime(253402300800000L)))])
        };
        Assert.Contains("new BsonDateTime(253402300800000L)", CodeExport.Generate(command, "shop", CodeTarget.CSharp));
        Assert.Contains("DatetimeMS(253402300800000)", CodeExport.Generate(command, "shop", CodeTarget.Python));
        Assert.Contains("new Date(253402300800000)", CodeExport.Generate(command, "shop", CodeTarget.NodeJs));
        Assert.Contains("new Date(253402300800000L)", CodeExport.Generate(command, "shop", CodeTarget.Java));
    }

    [TestMethod]
    [DataRow(CodeTarget.CSharp)]
    [DataRow(CodeTarget.Python)]
    [DataRow(CodeTarget.NodeJs)]
    [DataRow(CodeTarget.Java)]
    public void StringsAreEscaped(CodeTarget target)
    {
        var command = new ShellCommand
        {
            Statement = new ShellStatement(0, "", 0),
            Kind = ShellCommandKind.Collection,
            Collection = "c\"q",
            Method = new ShellCall("find", 0, [new ShellArgument("", 0, new BsonDocument("note", "a\"b\\c\nd\re\tf\u0001g" + (char)0x2028 + "h"))])
        };
        string code = CodeExport.Generate(command, "shop", target);
        Assert.Contains("\"a\\\"b\\\\c\\nd\\re\\tf\\u0001g\\u2028h\"", code, target.ToString());
        Assert.Contains("\"c\\\"q\"", code, "集合名同样转义");
        Assert.DoesNotContain(((char)0x2028).ToString(), code);
        Assert.DoesNotContain("\u0001", code);
    }
}
