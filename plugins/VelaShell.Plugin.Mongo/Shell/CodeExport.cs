using System.Globalization;
using System.Text;
using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Bson;

namespace VelaShell.Plugin.Mongo.Shell;

/// <summary>导出为代码的目标语言。</summary>
public enum CodeTarget
{
    /// <summary>mongosh(规范化后的原语句)。</summary>
    Mongosh,

    /// <summary>C#(MongoDB.Driver)。</summary>
    CSharp,

    /// <summary>Python(PyMongo)。</summary>
    Python,

    /// <summary>Node.js(官方 mongodb 驱动)。</summary>
    NodeJs,

    /// <summary>Java(mongodb-driver-sync)。</summary>
    Java
}

/// <summary>
/// 一条语句 → 各语言驱动的等价代码(设计稿 03「导出为代码」/ code lens「复制为 C#」)。
/// <para>
/// 字面量逐个类型翻成目标语言的构造写法 —— <c>ObjectId</c>、<c>ISODate</c>、<c>NumberDecimal</c>、正则在每种驱动里
/// 都有自己的类型,一份"差不多的 JSON 字符串"贴过去,日期会变成字符串、金额会丢精度。
/// 认不出的操作明确写一行注释,而不是生成一段看起来对、跑起来错的代码。
/// </para>
/// </summary>
public static class CodeExport
{
    /// <summary>生成代码。</summary>
    /// <param name="command">语句。</param>
    /// <param name="database">语句作用的库(会话当前库)。</param>
    /// <param name="target">目标语言。</param>
    /// <param name="connectionString">示例里用的连接串(不含凭据)。</param>
    public static string Generate(ShellCommand command, string database, CodeTarget target, string connectionString = "mongodb://localhost:27017")
    {
        Op op = Describe(command, command.Database ?? database);
        return target switch
        {
            CodeTarget.Mongosh => Mongosh(command, op),
            CodeTarget.CSharp => new CSharpWriter(op, connectionString).Write(),
            CodeTarget.Python => new PythonWriter(op, connectionString).Write(),
            CodeTarget.NodeJs => new NodeWriter(op, connectionString).Write(),
            _ => new JavaWriter(op, connectionString).Write()
        };
    }

    /// <summary>各语言的显示名。</summary>
    public static string Name(CodeTarget target) => target switch
    {
        CodeTarget.Mongosh => "mongosh",
        CodeTarget.CSharp => "C#",
        CodeTarget.Python => "Python",
        CodeTarget.NodeJs => "Node.js",
        _ => "Java"
    };

    // ── 语句 → 中间形态 ─────────────────────────────────────────────────────

    /// <summary>与语言无关的操作描述。</summary>
    private sealed class Op
    {
        public required string Name { get; init; }
        public required string Database { get; init; }
        public string? Collection { get; init; }
        public BsonDocument? Filter { get; init; }
        public BsonDocument? Projection { get; init; }
        public BsonDocument? Sort { get; init; }
        public int Skip { get; init; }
        public int Limit { get; init; }
        public BsonValue? Hint { get; init; }
        public int MaxTimeMs { get; init; }
        public BsonArray? Pipeline { get; init; }
        public BsonValue? Document { get; init; }
        public BsonValue? Update { get; init; }
        public string? Field { get; init; }
        public bool Upsert { get; init; }
        public bool ReturnNew { get; init; }
        public bool Count { get; init; }
        public BsonValue? Index { get; init; }
        public BsonDocument? Command { get; init; }
    }

    private static Op Describe(ShellCommand command, string database)
    {
        ShellCall? method = command.Method;
        if (command.Kind == ShellCommandKind.Database && method is { Name: "runCommand" or "adminCommand" })
        {
            return new Op
            {
                Name = "runCommand",
                Database = method.Name == "adminCommand" ? "admin" : database,
                Command = method.Arg(0) switch
                {
                    BsonDocument d => d,
                    BsonString s => new BsonDocument(s.Value, 1),
                    _ => []
                }
            };
        }
        if (command.Kind != ShellCommandKind.Collection || method is null)
        {
            return new Op { Name = "unsupported", Database = database };
        }
        BsonDocument settings2 = method.Document(2) ?? [];
        BsonDocument settings1 = method.Document(1) ?? [];
        switch (method.Name)
        {
            case "find" or "findOne":
                {
                    Core.FindRequest request = ShellExecutor.BuildFindRequest(command, database, 0);
                    return new Op
                    {
                        Name = method.Name,
                        Database = database,
                        Collection = command.Collection,
                        Filter = request.Filter,
                        Projection = request.Projection,
                        Sort = request.Sort,
                        Skip = request.Skip,
                        Limit = method.Name == "findOne" ? 0 : request.Limit,
                        Hint = request.Hint,
                        MaxTimeMs = request.MaxTimeMs,
                        Count = command.Modifier("count") is not null
                    };
                }
            case "aggregate":
                return new Op
                {
                    Name = "aggregate",
                    Database = database,
                    Collection = command.Collection,
                    Pipeline = method.Arg(0) as BsonArray ?? (method.Arg(0) is BsonDocument single ? [single] : [])
                };
            case "countDocuments" or "deleteOne" or "deleteMany" or "findOneAndDelete":
                return new Op { Name = method.Name, Database = database, Collection = command.Collection, Filter = method.Document(0) ?? [] };
            case "estimatedDocumentCount" or "getIndexes" or "drop" or "stats":
                return new Op { Name = method.Name, Database = database, Collection = command.Collection };
            case "distinct":
                return new Op
                {
                    Name = "distinct",
                    Database = database,
                    Collection = command.Collection,
                    Field = method.Arg(0)?.ToString(),
                    Filter = method.Document(1) ?? []
                };
            case "insertOne" or "insertMany":
                return new Op { Name = method.Name, Database = database, Collection = command.Collection, Document = method.Arg(0) };
            case "updateOne" or "updateMany" or "replaceOne" or "findOneAndUpdate" or "findOneAndReplace":
                return new Op
                {
                    Name = method.Name,
                    Database = database,
                    Collection = command.Collection,
                    Filter = method.Document(0) ?? [],
                    Update = method.Arg(1),
                    Upsert = settings2.GetValue("upsert", false).ToBoolean(),
                    ReturnNew = settings2.GetValue("returnNewDocument", false).ToBoolean() || settings2.GetValue("returnDocument", "").ToString() == "after"
                };
            case "createIndex":
                return new Op { Name = "createIndex", Database = database, Collection = command.Collection, Document = method.Arg(0), Command = settings1 };
            case "dropIndex":
                return new Op { Name = "dropIndex", Database = database, Collection = command.Collection, Index = method.Arg(0) };
            default:
                return new Op { Name = "unsupported", Database = database, Collection = command.Collection };
        }
    }

    // ── mongosh ─────────────────────────────────────────────────────────────

    private static string Mongosh(ShellCommand command, Op op)
    {
        var b = new StringBuilder();
        _ = b.Append("use(").Append(BsonText.Quote(op.Database)).Append(");\n\n");
        switch (command.Kind)
        {
            case ShellCommandKind.Use:
                return $"use({BsonText.Quote(command.Target ?? op.Database)});";
            case ShellCommandKind.Show:
                return $"show {command.Target}";
        }
        _ = b.Append("db");
        if (command.Collection is { } collection)
        {
            _ = b.Append(BsonText.IsIdentifier(collection)
                ? "." + collection
                : $".getCollection({BsonText.Quote(collection)})");
        }
        if (command.Explain is { } verbosity)
        {
            _ = b.Append(".explain(").Append(BsonText.Quote(verbosity)).Append(')');
        }
        if (command.Method is { } method)
        {
            AppendCall(b, method, multiline: method.Arguments.Count > 0 && method.Arguments.Sum(static a => a.Text.Length) > 60);
        }
        foreach (ShellCall call in command.Chain)
        {
            AppendCall(b, call, multiline: false);
        }
        _ = b.Append(';');
        return b.ToString();
    }

    private static void AppendCall(StringBuilder b, ShellCall call, bool multiline)
    {
        _ = b.Append('.').Append(call.Name).Append('(');
        if (multiline)
        {
            _ = b.Append('\n');
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                _ = b.Append("  ").Append(Indent(BsonText.Pretty(call.Arguments[i].Value), "  "));
                _ = b.Append(i < call.Arguments.Count - 1 ? ",\n" : "\n");
            }
        }
        else
        {
            _ = b.Append(string.Join(", ", call.Arguments.Select(static a => BsonText.Literal(a.Value))));
        }
        _ = b.Append(')');
    }

    private static string Indent(string text, string indent) => text.Replace("\n", "\n" + indent, StringComparison.Ordinal);

    // ── 公共写出器 ──────────────────────────────────────────────────────────

    private abstract class Writer(Op op, string connectionString)
    {
        protected Op Op { get; } = op;

        protected string ConnectionString { get; } = connectionString;

        protected readonly StringBuilder Body = new();

        protected readonly SortedSet<string> Imports = [with(StringComparer.Ordinal)];

        /// <summary>
        /// 字面量里出现过 UUID(子类型 4)。PyMongo 与 Java 驱动默认的 uuidRepresentation 是 unspecified,
        /// 直接编码 <c>uuid.UUID</c> / <c>java.util.UUID</c> 会抛错 —— 生成的客户端要设成 standard。
        /// </summary>
        protected bool UsesUuid { get; set; }

        /// <summary>没有对应字面量、只能写成空值的 BSON 类型(在代码前面写一行注释说明)。</summary>
        protected readonly SortedSet<string> Unmapped = [with(StringComparer.Ordinal)];

        public abstract string Write();

        /// <summary>四种语言共用的双引号字符串字面量。<c>\uXXXX</c> 四种语言都认;U+0085 / U+2028 / U+2029 在 C# 源码里算换行,也转义。</summary>
        protected static string Escape(string text)
        {
            var b = new StringBuilder(text.Length + 2);
            _ = b.Append('"');
            foreach (char c in text)
            {
                _ = b.Append(c switch
                {
                    '"' => "\\\"",
                    '\\' => "\\\\",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    (char)0x85 or (char)0x2028 or (char)0x2029 => $"\\u{(int)c:x4}",
                    _ => c < ' ' || c == (char)0x7f ? $"\\u{(int)c:x4}" : c.ToString()
                });
            }
            _ = b.Append('"');
            return b.ToString();
        }

        protected static string IsoString(BsonValue value) => BsonText.IsoDate(value);

        /// <summary>日期能用 .NET / ISO 8601 表示(公元 1–9999 年);否则各语言退回毫秒构造。</summary>
        protected static bool Representable(BsonValue value) => BsonText.IsRepresentableDate(value.AsBsonDateTime.MillisecondsSinceEpoch);

        protected static long Millis(BsonValue value) => value.AsBsonDateTime.MillisecondsSinceEpoch;

        protected static DateTime Utc(BsonValue value) =>
            DateTimeOffset.FromUnixTimeMilliseconds(value.AsBsonDateTime.MillisecondsSinceEpoch).UtcDateTime;

        /// <summary>double 字面量(整数值补 <c>.0</c>,免得变成整型)。NaN / ±∞ 由各语言自己写。</summary>
        protected static string Number(double d) => d.ToString("R", CultureInfo.InvariantCulture) is var s && (s.Contains('.') || s.Contains('E')) ? s : s + ".0";

        /// <summary>double → 目标语言字面量;<paramref name="nan" />、<paramref name="positive" />、<paramref name="negative" /> 是该语言的写法。</summary>
        protected static string DoubleLiteral(double d, string nan, string positive, string negative) =>
            double.IsNaN(d) ? nan : double.IsPositiveInfinity(d) ? positive : double.IsNegativeInfinity(d) ? negative : Number(d);

        /// <summary>二进制的 base64 文本。</summary>
        protected static string Base64(BsonValue value) => Convert.ToBase64String(value.AsBsonBinaryData.Bytes);

        /// <summary>记一个没有字面量的类型,返回该语言的空值。</summary>
        protected string Unsupported(BsonValue value, string nullLiteral)
        {
            _ = Unmapped.Add(value.BsonType.ToString());
            return nullLiteral;
        }

        /// <summary>代码前面的说明注释(有没有字面量可写的类型时)。</summary>
        protected string UnmappedNote(string commentPrefix) => Unmapped.Count == 0
            ? ""
            : $"{commentPrefix} Note: BSON type(s) {string.Join(", ", Unmapped)} have no literal in this language; they are written as null below.\n";

        protected static string Pad(int level) => new(' ', level * 4);
    }

    // ── C# ──────────────────────────────────────────────────────────────────

    private sealed class CSharpWriter(Op op, string connectionString) : Writer(op, connectionString)
    {
        public override string Write()
        {
            _ = Imports.Add("MongoDB.Bson");
            _ = Imports.Add("MongoDB.Driver");
            var head = new StringBuilder();
            _ = head.Append("var client = new MongoClient(").Append(Escape(ConnectionString)).Append(");\n");
            _ = head.Append("var database = client.GetDatabase(").Append(Escape(Op.Database)).Append(");\n");
            if (Op.Collection is { } c)
            {
                _ = head.Append("var collection = database.GetCollection<BsonDocument>(").Append(Escape(c)).Append(");\n");
            }
            _ = head.Append('\n');
            Statement();
            var output = new StringBuilder();
            foreach (string import in Imports)
            {
                _ = output.Append("using ").Append(import).Append(";\n");
            }
            return output.Append('\n').Append(head).Append(Body).ToString().TrimEnd() + "\n";
        }

        private void Var(string name, BsonValue value) => Body.Append("var ").Append(name).Append(" = ").Append(Lit(value, 0)).Append(";\n");

        private void Statement()
        {
            switch (Op.Name)
            {
                case "find" or "findOne":
                    {
                        Var("filter", Op.Filter ?? []);
                        if (Op.Count)
                        {
                            _ = Body.Append("\nvar count = await collection.CountDocumentsAsync(filter);\n");
                            return;
                        }
                        if (Op.Projection is { } p)
                        {
                            Var("projection", p);
                        }
                        if (Op.Sort is { } s)
                        {
                            Var("sort", s);
                        }
                        _ = Body.Append('\n');
                        var options = new List<string>();
                        if (Op.Hint is { } hint)
                        {
                            options.Add("Hint = " + Lit(hint, 1));
                        }
                        if (Op.MaxTimeMs > 0)
                        {
                            options.Add($"MaxTime = TimeSpan.FromMilliseconds({Op.MaxTimeMs})");
                        }
                        _ = Body.Append(Op.Name == "findOne" ? "var document = await collection.Find(filter" : "var documents = await collection.Find(filter");
                        if (options.Count > 0)
                        {
                            _ = Body.Append(", new FindOptions { ").Append(string.Join(", ", options)).Append(" }");
                        }
                        _ = Body.Append(')');
                        if (Op.Projection is not null)
                        {
                            _ = Body.Append("\n    .Project(projection)");
                        }
                        if (Op.Sort is not null)
                        {
                            _ = Body.Append("\n    .Sort(sort)");
                        }
                        if (Op.Skip > 0)
                        {
                            _ = Body.Append("\n    .Skip(").Append(Op.Skip).Append(')');
                        }
                        if (Op.Limit > 0)
                        {
                            _ = Body.Append("\n    .Limit(").Append(Op.Limit).Append(')');
                        }
                        _ = Body.Append(Op.Name == "findOne" ? "\n    .FirstOrDefaultAsync();\n" : "\n    .ToListAsync();\n");
                        return;
                    }
                case "aggregate":
                    _ = Body.Append("var pipeline = new[]\n{\n");
                    for (int i = 0; i < Op.Pipeline!.Count; i++)
                    {
                        _ = Body.Append(Pad(1)).Append(Lit(Op.Pipeline[i], 1)).Append(i < Op.Pipeline.Count - 1 ? ",\n" : "\n");
                    }
                    _ = Body.Append("};\n\nvar documents = await collection.Aggregate<BsonDocument>(pipeline).ToListAsync();\n");
                    return;
                case "countDocuments":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nvar count = await collection.CountDocumentsAsync(filter);\n");
                    return;
                case "estimatedDocumentCount":
                    _ = Body.Append("var count = await collection.EstimatedDocumentCountAsync();\n");
                    return;
                case "distinct":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nvar values = await (await collection.DistinctAsync<BsonValue>(").Append(Escape(Op.Field ?? "")).Append(", filter)).ToListAsync();\n");
                    return;
                case "insertOne":
                    Var("document", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\nawait collection.InsertOneAsync(document);\n");
                    return;
                case "insertMany":
                    _ = Body.Append("var documents = new[]\n{\n");
                    BsonArray docs = Op.Document as BsonArray ?? [];
                    for (int i = 0; i < docs.Count; i++)
                    {
                        _ = Body.Append(Pad(1)).Append(Lit(docs[i], 1)).Append(i < docs.Count - 1 ? ",\n" : "\n");
                    }
                    _ = Body.Append("};\n\nawait collection.InsertManyAsync(documents);\n");
                    return;
                case "updateOne" or "updateMany" or "findOneAndUpdate":
                    {
                        Var("filter", Op.Filter!);
                        if (Op.Update is BsonArray stages)
                        {
                            _ = Body.Append("var update = Builders<BsonDocument>.Update.Pipeline(new[]\n{\n");
                            for (int i = 0; i < stages.Count; i++)
                            {
                                _ = Body.Append(Pad(1)).Append(Lit(stages[i], 1)).Append(i < stages.Count - 1 ? ",\n" : "\n");
                            }
                            _ = Body.Append("});\n");
                        }
                        else
                        {
                            Var("update", Op.Update ?? new BsonDocument());
                        }
                        _ = Body.Append('\n');
                        if (Op.Name == "findOneAndUpdate")
                        {
                            _ = Body.Append("var document = await collection.FindOneAndUpdateAsync<BsonDocument>(filter, update, new FindOneAndUpdateOptions<BsonDocument>\n{\n")
                                .Append(Pad(1)).Append("ReturnDocument = ReturnDocument.").Append(Op.ReturnNew ? "After" : "Before").Append(",\n")
                                .Append(Pad(1)).Append("IsUpsert = ").Append(Op.Upsert ? "true" : "false").Append("\n});\n");
                            return;
                        }
                        _ = Body.Append("var result = await collection.").Append(Op.Name == "updateOne" ? "UpdateOneAsync" : "UpdateManyAsync").Append("(filter, update");
                        if (Op.Upsert)
                        {
                            _ = Body.Append(", new UpdateOptions { IsUpsert = true }");
                        }
                        _ = Body.Append(");\n");
                        return;
                    }
                case "replaceOne" or "findOneAndReplace":
                    Var("filter", Op.Filter!);
                    Var("replacement", Op.Update ?? new BsonDocument());
                    _ = Body.Append('\n').Append(Op.Name == "replaceOne"
                        ? $"var result = await collection.ReplaceOneAsync(filter, replacement{(Op.Upsert ? ", new ReplaceOptions { IsUpsert = true }" : "")});\n"
                        : "var document = await collection.FindOneAndReplaceAsync(filter, replacement);\n");
                    return;
                case "deleteOne" or "deleteMany" or "findOneAndDelete":
                    Var("filter", Op.Filter!);
                    _ = Body.Append('\n').Append(Op.Name switch
                    {
                        "deleteOne" => "var result = await collection.DeleteOneAsync(filter);\n",
                        "deleteMany" => "var result = await collection.DeleteManyAsync(filter);\n",
                        _ => "var document = await collection.FindOneAndDeleteAsync(filter);\n"
                    });
                    return;
                case "createIndex":
                    Var("keys", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\nvar name = await collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys");
                    if (Op.Command is { ElementCount: > 0 } indexOptions)
                    {
                        _ = Body.Append(", new CreateIndexOptions { ").Append(string.Join(", ", indexOptions.Elements.Select(static e => e.Name switch
                        {
                            "unique" => $"Unique = {(e.Value.ToBoolean() ? "true" : "false")}",
                            "sparse" => $"Sparse = {(e.Value.ToBoolean() ? "true" : "false")}",
                            "name" => $"Name = {Escape(e.Value.ToString() ?? "")}",
                            "expireAfterSeconds" => $"ExpireAfter = TimeSpan.FromSeconds({e.Value})",
                            _ => $"/* {e.Name} */"
                        }))).Append(" }");
                    }
                    _ = Body.Append("));\n");
                    return;
                case "dropIndex":
                    _ = Body.Append("await collection.Indexes.DropOneAsync(").Append(Escape(Op.Index?.ToString() ?? "")).Append(");\n");
                    return;
                case "getIndexes":
                    _ = Body.Append("var indexes = await (await collection.Indexes.ListAsync()).ToListAsync();\n");
                    return;
                case "drop":
                    _ = Body.Append("await database.DropCollectionAsync(").Append(Escape(Op.Collection ?? "")).Append(");\n");
                    return;
                case "stats":
                    _ = Body.Append("var stats = await database.RunCommandAsync<BsonDocument>(new BsonDocument(\"collStats\", ")
                        .Append(Escape(Op.Collection ?? "")).Append("));\n");
                    return;
                case "runCommand":
                    Var("command", Op.Command ?? []);
                    _ = Body.Append("\nvar reply = await database.RunCommandAsync<BsonDocument>(command);\n");
                    return;
                default:
                    _ = Body.Append("// This statement has no driver equivalent here.\n");
                    return;
            }
        }

        private static string Lit(BsonValue value, int level)
        {
            switch (value.BsonType)
            {
                case BsonType.Document:
                    {
                        BsonDocument doc = value.AsBsonDocument;
                        if (doc.ElementCount == 0)
                        {
                            return "new BsonDocument()";
                        }
                        if (doc.ElementCount == 1 && !IsContainer(doc[0]))
                        {
                            return $"new BsonDocument({Escape(doc.GetElement(0).Name)}, {Lit(doc[0], level)})";
                        }
                        StringBuilder b = new StringBuilder("new BsonDocument\n").Append(Pad(level)).Append("{\n");
                        for (int i = 0; i < doc.ElementCount; i++)
                        {
                            BsonElement e = doc.GetElement(i);
                            _ = b.Append(Pad(level + 1)).Append("{ ").Append(Escape(e.Name)).Append(", ").Append(Lit(e.Value, level + 1)).Append(" }")
                                .Append(i < doc.ElementCount - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append('}').ToString();
                    }
                case BsonType.Array:
                    {
                        BsonArray array = value.AsBsonArray;
                        if (array.Count == 0)
                        {
                            return "new BsonArray()";
                        }
                        if (!array.Any(IsContainer))
                        {
                            return "new BsonArray { " + string.Join(", ", array.Select(v => Lit(v, level))) + " }";
                        }
                        StringBuilder b = new StringBuilder("new BsonArray\n").Append(Pad(level)).Append("{\n");
                        for (int i = 0; i < array.Count; i++)
                        {
                            _ = b.Append(Pad(level + 1)).Append(Lit(array[i], level + 1)).Append(i < array.Count - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append('}').ToString();
                    }
                case BsonType.String:
                    return Escape(value.AsString);
                case BsonType.Int32:
                    return value.AsInt32.ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64:
                    return value.AsInt64.ToString(CultureInfo.InvariantCulture) + "L";
                case BsonType.Double:
                    return DoubleLiteral(value.AsDouble, "double.NaN", "double.PositiveInfinity", "double.NegativeInfinity");
                case BsonType.Decimal128:
                    return $"Decimal128.Parse({Escape(value.AsDecimal128.ToString())})";
                case BsonType.Boolean:
                    return value.AsBoolean ? "true" : "false";
                case BsonType.Null:
                    return "BsonNull.Value";
                case BsonType.ObjectId:
                    return $"new ObjectId({Escape(value.AsObjectId.ToString())})";
                case BsonType.DateTime when !Representable(value):
                    // DateTime 表示不了(公元 1 年前 / 9999 年后):按毫秒构造 BsonDateTime。
                    return $"new BsonDateTime({Millis(value).ToString(CultureInfo.InvariantCulture)}L)";
                case BsonType.DateTime:
                    {
                        DateTime at = Utc(value);
                        return at.Millisecond == 0
                            ? $"new DateTime({at.Year}, {at.Month}, {at.Day}, {at.Hour}, {at.Minute}, {at.Second}, DateTimeKind.Utc)"
                            : $"new DateTime({at.Year}, {at.Month}, {at.Day}, {at.Hour}, {at.Minute}, {at.Second}, {at.Millisecond}, DateTimeKind.Utc)";
                    }
                case BsonType.RegularExpression:
                    return $"new BsonRegularExpression({Escape(value.AsBsonRegularExpression.Pattern)}, {Escape(value.AsBsonRegularExpression.Options)})";
                case BsonType.Binary when value.AsBsonBinaryData.SubType is BsonBinarySubType.UuidStandard:
                    return $"new BsonBinaryData(Guid.Parse({Escape(value.AsBsonBinaryData.ToGuid().ToString())}), GuidRepresentation.Standard)";
                case BsonType.Timestamp:
                    return $"new BsonTimestamp({value.AsBsonTimestamp.Timestamp}, {value.AsBsonTimestamp.Increment})";
                default:
                    return $"BsonDocument.Parse({Escape("{\"v\": " + value.ToJson() + "}")})[\"v\"]";
            }
        }
    }

    // ── Python ──────────────────────────────────────────────────────────────

    private sealed class PythonWriter(Op op, string connectionString) : Writer(op, connectionString)
    {
        public override string Write()
        {
            _ = Imports.Add("from pymongo import MongoClient");
            Statement();
            var head = new StringBuilder();
            foreach (string import in Imports)
            {
                _ = head.Append(import).Append('\n');
            }
            // uuid.UUID 要求客户端 uuidRepresentation=standard(PyMongo 4 默认 unspecified,编码时直接抛错)。
            _ = head.Append("\nclient = MongoClient(").Append(Escape(ConnectionString))
                .Append(UsesUuid ? ", uuidRepresentation=\"standard\")\n" : ")\n");
            _ = head.Append("db = client[").Append(Escape(Op.Database)).Append("]\n");
            if (Op.Collection is { } c)
            {
                _ = head.Append("collection = db[").Append(Escape(c)).Append("]\n");
            }
            return head.Append('\n').Append(UnmappedNote("#")).Append(Body).ToString().TrimEnd() + "\n";
        }

        private void Var(string name, BsonValue value) => Body.Append(name).Append(" = ").Append(Lit(value, 0)).Append('\n');

        private void Statement()
        {
            switch (Op.Name)
            {
                case "find" or "findOne":
                    {
                        Var("filter", Op.Filter ?? []);
                        if (Op.Count)
                        {
                            _ = Body.Append("\ncount = collection.count_documents(filter)\n");
                            return;
                        }
                        if (Op.Projection is { } p)
                        {
                            Var("projection", p);
                        }
                        _ = Body.Append('\n');
                        string args = Op.Projection is null ? "filter" : "filter, projection";
                        if (Op.Name == "findOne")
                        {
                            _ = Body.Append("document = collection.find_one(").Append(args).Append(")\n");
                            return;
                        }
                        _ = Body.Append("cursor = collection.find(").Append(args).Append(')');
                        if (Op.Sort is { } s)
                        {
                            _ = Body.Append(".sort([").Append(string.Join(", ", s.Elements.Select(e => $"({Escape(e.Name)}, {Lit(e.Value, 0)})"))).Append("])");
                        }
                        if (Op.Skip > 0)
                        {
                            _ = Body.Append(".skip(").Append(Op.Skip).Append(')');
                        }
                        if (Op.Limit > 0)
                        {
                            _ = Body.Append(".limit(").Append(Op.Limit).Append(')');
                        }
                        if (Op.Hint is { } hint)
                        {
                            _ = Body.Append(".hint(").Append(hint is BsonDocument h
                                ? "[" + string.Join(", ", h.Elements.Select(e => $"({Escape(e.Name)}, {Lit(e.Value, 0)})")) + "]"
                                : Lit(hint, 0)).Append(')');
                        }
                        if (Op.MaxTimeMs > 0)
                        {
                            _ = Body.Append(".max_time_ms(").Append(Op.MaxTimeMs).Append(')');
                        }
                        _ = Body.Append("\ndocuments = list(cursor)\n");
                        return;
                    }
                case "aggregate":
                    Var("pipeline", Op.Pipeline!);
                    _ = Body.Append("\ndocuments = list(collection.aggregate(pipeline))\n");
                    return;
                case "countDocuments":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\ncount = collection.count_documents(filter)\n");
                    return;
                case "estimatedDocumentCount":
                    _ = Body.Append("count = collection.estimated_document_count()\n");
                    return;
                case "distinct":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nvalues = collection.distinct(").Append(Escape(Op.Field ?? "")).Append(", filter)\n");
                    return;
                case "insertOne":
                    Var("document", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\nresult = collection.insert_one(document)\n");
                    return;
                case "insertMany":
                    Var("documents", Op.Document ?? new BsonArray());
                    _ = Body.Append("\nresult = collection.insert_many(documents)\n");
                    return;
                case "updateOne" or "updateMany" or "replaceOne":
                    Var("filter", Op.Filter!);
                    Var(Op.Name == "replaceOne" ? "replacement" : "update", Op.Update ?? new BsonDocument());
                    _ = Body.Append("\nresult = collection.").Append(Op.Name switch { "updateOne" => "update_one", "updateMany" => "update_many", _ => "replace_one" })
                        .Append("(filter, ").Append(Op.Name == "replaceOne" ? "replacement" : "update").Append(Op.Upsert ? ", upsert=True" : "").Append(")\n");
                    return;
                case "findOneAndUpdate" or "findOneAndReplace":
                    _ = Imports.Add("from pymongo import ReturnDocument");
                    Var("filter", Op.Filter!);
                    Var("update", Op.Update ?? new BsonDocument());
                    _ = Body.Append("\ndocument = collection.").Append(Op.Name == "findOneAndUpdate" ? "find_one_and_update" : "find_one_and_replace")
                        .Append("(filter, update, return_document=ReturnDocument.").Append(Op.ReturnNew ? "AFTER" : "BEFORE")
                        .Append(Op.Upsert ? ", upsert=True" : "").Append(")\n");
                    return;
                case "deleteOne" or "deleteMany" or "findOneAndDelete":
                    Var("filter", Op.Filter!);
                    _ = Body.Append('\n').Append(Op.Name switch
                    {
                        "deleteOne" => "result = collection.delete_one(filter)\n",
                        "deleteMany" => "result = collection.delete_many(filter)\n",
                        _ => "document = collection.find_one_and_delete(filter)\n"
                    });
                    return;
                case "createIndex":
                    _ = Body.Append("name = collection.create_index([")
                        .Append(string.Join(", ", (Op.Document as BsonDocument ?? []).Elements.Select(e => $"({Escape(e.Name)}, {Lit(e.Value, 0)})")))
                        .Append(']');
                    foreach (BsonElement e in Op.Command ?? [])
                    {
                        _ = Body.Append(", ").Append(e.Name switch { "expireAfterSeconds" => "expireAfterSeconds", _ => e.Name }).Append('=').Append(Lit(e.Value, 0));
                    }
                    _ = Body.Append(")\n");
                    return;
                case "dropIndex":
                    _ = Body.Append("collection.drop_index(").Append(Escape(Op.Index?.ToString() ?? "")).Append(")\n");
                    return;
                case "getIndexes":
                    _ = Body.Append("indexes = list(collection.list_indexes())\n");
                    return;
                case "drop":
                    _ = Body.Append("collection.drop()\n");
                    return;
                case "stats":
                    _ = Body.Append("stats = db.command(\"collStats\", ").Append(Escape(Op.Collection ?? "")).Append(")\n");
                    return;
                case "runCommand":
                    Var("command", Op.Command ?? []);
                    _ = Body.Append("\nreply = db.command(command)\n");
                    return;
                default:
                    _ = Body.Append("# This statement has no driver equivalent here.\n");
                    return;
            }
        }

        private string Lit(BsonValue value, int level)
        {
            switch (value.BsonType)
            {
                case BsonType.Document:
                    {
                        BsonDocument doc = value.AsBsonDocument;
                        if (doc.ElementCount == 0)
                        {
                            return "{}";
                        }
                        string inline = "{" + string.Join(", ", doc.Elements.Select(e => $"{Escape(e.Name)}: {Lit(e.Value, level + 1)}")) + "}";
                        if (inline.Length <= 72 && !inline.Contains('\n'))
                        {
                            return inline;
                        }
                        var b = new StringBuilder("{\n");
                        for (int i = 0; i < doc.ElementCount; i++)
                        {
                            BsonElement e = doc.GetElement(i);
                            _ = b.Append(Pad(level + 1)).Append(Escape(e.Name)).Append(": ").Append(Lit(e.Value, level + 1)).Append(i < doc.ElementCount - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append('}').ToString();
                    }
                case BsonType.Array:
                    {
                        BsonArray array = value.AsBsonArray;
                        string inline = "[" + string.Join(", ", array.Select(v => Lit(v, level + 1))) + "]";
                        if (inline.Length <= 72 && !inline.Contains('\n'))
                        {
                            return inline;
                        }
                        var b = new StringBuilder("[\n");
                        for (int i = 0; i < array.Count; i++)
                        {
                            _ = b.Append(Pad(level + 1)).Append(Lit(array[i], level + 1)).Append(i < array.Count - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append(']').ToString();
                    }
                case BsonType.String:
                    return Escape(value.AsString);
                case BsonType.Int32:
                    return value.AsInt32.ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64:
                    // 裸 int 在 PyMongo 里按大小编码:装得进 32 位就成了 Int32,类型悄悄变了。
                    _ = Imports.Add("from bson.int64 import Int64");
                    return $"Int64({value.AsInt64.ToString(CultureInfo.InvariantCulture)})";
                case BsonType.Double:
                    return DoubleLiteral(value.AsDouble, "float(\"nan\")", "float(\"inf\")", "float(\"-inf\")");
                case BsonType.Decimal128:
                    _ = Imports.Add("from bson.decimal128 import Decimal128");
                    return $"Decimal128({Escape(value.AsDecimal128.ToString())})";
                case BsonType.Boolean:
                    return value.AsBoolean ? "True" : "False";
                case BsonType.Null:
                    return "None";
                case BsonType.ObjectId:
                    _ = Imports.Add("from bson import ObjectId");
                    return $"ObjectId({Escape(value.AsObjectId.ToString())})";
                case BsonType.DateTime when !Representable(value):
                    // Python 的 datetime 只到 1–9999 年;越界的毫秒值用 DatetimeMS(PyMongo 4.3+)。
                    _ = Imports.Add("from bson.datetime_ms import DatetimeMS");
                    return $"DatetimeMS({Millis(value).ToString(CultureInfo.InvariantCulture)})";
                case BsonType.DateTime:
                    {
                        _ = Imports.Add("from datetime import datetime, timezone");
                        DateTime at = Utc(value);
                        string time = at.TimeOfDay == TimeSpan.Zero ? "" : $", {at.Hour}, {at.Minute}, {at.Second}" + (at.Millisecond > 0 ? $", {at.Millisecond * 1000}" : "");
                        return $"datetime({at.Year}, {at.Month}, {at.Day}{time}, tzinfo=timezone.utc)";
                    }
                case BsonType.RegularExpression:
                    _ = Imports.Add("from bson.regex import Regex");
                    return $"Regex({Escape(value.AsBsonRegularExpression.Pattern)}, {Escape(value.AsBsonRegularExpression.Options)})";
                case BsonType.Binary when value.AsBsonBinaryData.SubType is BsonBinarySubType.UuidStandard:
                    _ = Imports.Add("import uuid");
                    UsesUuid = true;
                    return $"uuid.UUID({Escape(value.AsBsonBinaryData.ToGuid().ToString())})";
                case BsonType.Binary:
                    _ = Imports.Add("import base64");
                    _ = Imports.Add("from bson.binary import Binary");
                    return $"Binary(base64.b64decode({Escape(Base64(value))}), {(int)value.AsBsonBinaryData.SubType})";
                case BsonType.Timestamp:
                    _ = Imports.Add("from bson.timestamp import Timestamp");
                    return $"Timestamp({value.AsBsonTimestamp.Timestamp}, {value.AsBsonTimestamp.Increment})";
                case BsonType.MinKey:
                    _ = Imports.Add("from bson.min_key import MinKey");
                    return "MinKey()";
                case BsonType.MaxKey:
                    _ = Imports.Add("from bson.max_key import MaxKey");
                    return "MaxKey()";
                case BsonType.JavaScript:
                    _ = Imports.Add("from bson.code import Code");
                    return $"Code({Escape(value.AsBsonJavaScript.Code)})";
                case BsonType.JavaScriptWithScope:
                    _ = Imports.Add("from bson.code import Code");
                    return $"Code({Escape(value.AsBsonJavaScriptWithScope.Code)}, {Lit(value.AsBsonJavaScriptWithScope.Scope, level)})";
                case BsonType.Symbol:
                    return Escape(value.AsBsonSymbol.Name);
                default:
                    // Python 没有块注释,行内注释会把同一行后面的代码一起注释掉 —— 写 None,说明放在代码前面。
                    return Unsupported(value, "None");
            }
        }
    }

    // ── Node.js ─────────────────────────────────────────────────────────────

    private sealed class NodeWriter(Op op, string connectionString) : Writer(op, connectionString)
    {
        public override string Write()
        {
            _ = Imports.Add("MongoClient");
            Statement();
            StringBuilder head = new StringBuilder("const { ").Append(string.Join(", ", Imports)).Append(" } = require(\"mongodb\");\n\n");
            _ = head.Append("const client = new MongoClient(").Append(Escape(ConnectionString)).Append(");\n");
            _ = head.Append("const db = client.db(").Append(Escape(Op.Database)).Append(");\n");
            if (Op.Collection is { } c)
            {
                _ = head.Append("const collection = db.collection(").Append(Escape(c)).Append(");\n");
            }
            return head.Append('\n').Append(Body).ToString().TrimEnd() + "\n";
        }

        private void Var(string name, BsonValue value) => Body.Append("const ").Append(name).Append(" = ").Append(Lit(value, 0)).Append(";\n");

        private void Statement()
        {
            switch (Op.Name)
            {
                case "find" or "findOne":
                    {
                        Var("filter", Op.Filter ?? []);
                        if (Op.Count)
                        {
                            _ = Body.Append("\nconst count = await collection.countDocuments(filter);\n");
                            return;
                        }
                        var options = new List<string>();
                        if (Op.Projection is { } p)
                        {
                            options.Add("projection: " + Lit(p, 1));
                        }
                        if (Op.Hint is { } hint)
                        {
                            options.Add("hint: " + Lit(hint, 1));
                        }
                        if (Op.MaxTimeMs > 0)
                        {
                            options.Add($"maxTimeMS: {Op.MaxTimeMs}");
                        }
                        string optionText = options.Count == 0 ? "" : ", { " + string.Join(", ", options) + " }";
                        _ = Body.Append('\n');
                        if (Op.Name == "findOne")
                        {
                            _ = Body.Append("const document = await collection.findOne(filter").Append(optionText).Append(");\n");
                            return;
                        }
                        _ = Body.Append("const documents = await collection\n    .find(filter").Append(optionText).Append(')');
                        if (Op.Sort is { } s)
                        {
                            _ = Body.Append("\n    .sort(").Append(Lit(s, 1)).Append(')');
                        }
                        if (Op.Skip > 0)
                        {
                            _ = Body.Append("\n    .skip(").Append(Op.Skip).Append(')');
                        }
                        if (Op.Limit > 0)
                        {
                            _ = Body.Append("\n    .limit(").Append(Op.Limit).Append(')');
                        }
                        _ = Body.Append("\n    .toArray();\n");
                        return;
                    }
                case "aggregate":
                    Var("pipeline", Op.Pipeline!);
                    _ = Body.Append("\nconst documents = await collection.aggregate(pipeline).toArray();\n");
                    return;
                case "countDocuments":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nconst count = await collection.countDocuments(filter);\n");
                    return;
                case "estimatedDocumentCount":
                    _ = Body.Append("const count = await collection.estimatedDocumentCount();\n");
                    return;
                case "distinct":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nconst values = await collection.distinct(").Append(Escape(Op.Field ?? "")).Append(", filter);\n");
                    return;
                case "insertOne":
                    Var("document", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\nconst result = await collection.insertOne(document);\n");
                    return;
                case "insertMany":
                    Var("documents", Op.Document ?? new BsonArray());
                    _ = Body.Append("\nconst result = await collection.insertMany(documents);\n");
                    return;
                case "updateOne" or "updateMany" or "replaceOne" or "findOneAndUpdate" or "findOneAndReplace":
                    {
                        Var("filter", Op.Filter!);
                        string second = Op.Name is "replaceOne" or "findOneAndReplace" ? "replacement" : "update";
                        Var(second, Op.Update ?? new BsonDocument());
                        var options = new List<string>();
                        if (Op.Upsert)
                        {
                            options.Add("upsert: true");
                        }
                        if (Op.Name.StartsWith("findOneAnd", StringComparison.Ordinal))
                        {
                            options.Add($"returnDocument: \"{(Op.ReturnNew ? "after" : "before")}\"");
                        }
                        _ = Body.Append('\n').Append(Op.Name.StartsWith("findOneAnd", StringComparison.Ordinal) ? "const document" : "const result")
                            .Append(" = await collection.").Append(Op.Name).Append("(filter, ").Append(second)
                            .Append(options.Count > 0 ? ", { " + string.Join(", ", options) + " }" : "").Append(");\n");
                        return;
                    }
                case "deleteOne" or "deleteMany" or "findOneAndDelete":
                    Var("filter", Op.Filter!);
                    _ = Body.Append('\n').Append(Op.Name == "findOneAndDelete" ? "const document" : "const result")
                        .Append(" = await collection.").Append(Op.Name).Append("(filter);\n");
                    return;
                case "createIndex":
                    _ = Body.Append("const name = await collection.createIndex(").Append(Lit(Op.Document ?? new BsonDocument(), 0));
                    if (Op.Command is { ElementCount: > 0 } options2)
                    {
                        _ = Body.Append(", ").Append(Lit(options2, 0));
                    }
                    _ = Body.Append(");\n");
                    return;
                case "dropIndex":
                    _ = Body.Append("await collection.dropIndex(").Append(Escape(Op.Index?.ToString() ?? "")).Append(");\n");
                    return;
                case "getIndexes":
                    _ = Body.Append("const indexes = await collection.indexes();\n");
                    return;
                case "drop":
                    _ = Body.Append("await collection.drop();\n");
                    return;
                case "stats":
                    _ = Body.Append("const stats = await db.command({ collStats: ").Append(Escape(Op.Collection ?? "")).Append(" });\n");
                    return;
                case "runCommand":
                    Var("command", Op.Command ?? []);
                    _ = Body.Append("\nconst reply = await db.command(command);\n");
                    return;
                default:
                    _ = Body.Append("// This statement has no driver equivalent here.\n");
                    return;
            }
        }

        private string Lit(BsonValue value, int level)
        {
            switch (value.BsonType)
            {
                case BsonType.Document:
                    {
                        BsonDocument doc = value.AsBsonDocument;
                        if (doc.ElementCount == 0)
                        {
                            return "{}";
                        }
                        string inline = "{ " + string.Join(", ", doc.Elements.Select(e => $"{Key(e.Name)}: {Lit(e.Value, level + 1)}")) + " }";
                        if (inline.Length <= 72 && !inline.Contains('\n'))
                        {
                            return inline;
                        }
                        var b = new StringBuilder("{\n");
                        for (int i = 0; i < doc.ElementCount; i++)
                        {
                            BsonElement e = doc.GetElement(i);
                            _ = b.Append(Pad(level + 1)).Append(Key(e.Name)).Append(": ").Append(Lit(e.Value, level + 1)).Append(i < doc.ElementCount - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append('}').ToString();
                    }
                case BsonType.Array:
                    {
                        BsonArray array = value.AsBsonArray;
                        string inline = "[" + string.Join(", ", array.Select(v => Lit(v, level + 1))) + "]";
                        if (inline.Length <= 72 && !inline.Contains('\n'))
                        {
                            return inline;
                        }
                        var b = new StringBuilder("[\n");
                        for (int i = 0; i < array.Count; i++)
                        {
                            _ = b.Append(Pad(level + 1)).Append(Lit(array[i], level + 1)).Append(i < array.Count - 1 ? ",\n" : "\n");
                        }
                        return b.Append(Pad(level)).Append(']').ToString();
                    }
                case BsonType.String:
                    return Escape(value.AsString);
                case BsonType.Int32:
                    return value.AsInt32.ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64:
                    _ = Imports.Add("Long");
                    return $"Long.fromString({Escape(value.AsInt64.ToString(CultureInfo.InvariantCulture))})";
                case BsonType.Double when double.IsFinite(value.AsDouble) && Math.Floor(value.AsDouble) == value.AsDouble:
                    // JS 里 5 与 5.0 是同一个数,驱动按整数存成 Int32:整数值的 double 包一层 Double 保住类型。
                    _ = Imports.Add("Double");
                    return $"new Double({value.AsDouble.ToString("R", CultureInfo.InvariantCulture)})";
                case BsonType.Double:
                    return DoubleLiteral(value.AsDouble, "NaN", "Infinity", "-Infinity");
                case BsonType.Decimal128:
                    _ = Imports.Add("Decimal128");
                    return $"Decimal128.fromString({Escape(value.AsDecimal128.ToString())})";
                case BsonType.Boolean:
                    return value.AsBoolean ? "true" : "false";
                case BsonType.Null:
                    return "null";
                case BsonType.ObjectId:
                    _ = Imports.Add("ObjectId");
                    return $"new ObjectId({Escape(value.AsObjectId.ToString())})";
                case BsonType.DateTime when !Representable(value):
                    return $"new Date({Millis(value).ToString(CultureInfo.InvariantCulture)})";
                case BsonType.DateTime:
                    return $"new Date({Escape(IsoString(value))})";
                case BsonType.RegularExpression:
                    _ = Imports.Add("BSONRegExp");
                    // 用 BSONRegExp 而不是 /…/ 字面量:BSON 正则的选项(x、s、u…)与 JS 正则的不完全一样,模式里的换行也写得进字符串。
                    return $"new BSONRegExp({Escape(value.AsBsonRegularExpression.Pattern)}, {Escape(value.AsBsonRegularExpression.Options)})";
                case BsonType.Binary when value.AsBsonBinaryData.SubType is BsonBinarySubType.UuidStandard:
                    _ = Imports.Add("UUID");
                    return $"new UUID({Escape(value.AsBsonBinaryData.ToGuid().ToString())})";
                case BsonType.Binary:
                    _ = Imports.Add("Binary");
                    return $"new Binary(Buffer.from({Escape(Base64(value))}, \"base64\"), {(int)value.AsBsonBinaryData.SubType})";
                case BsonType.Timestamp:
                    _ = Imports.Add("Timestamp");
                    return $"new Timestamp({{ t: {value.AsBsonTimestamp.Timestamp}, i: {value.AsBsonTimestamp.Increment} }})";
                case BsonType.MinKey:
                    _ = Imports.Add("MinKey");
                    return "new MinKey()";
                case BsonType.MaxKey:
                    _ = Imports.Add("MaxKey");
                    return "new MaxKey()";
                case BsonType.JavaScript:
                    _ = Imports.Add("Code");
                    return $"new Code({Escape(value.AsBsonJavaScript.Code)})";
                case BsonType.JavaScriptWithScope:
                    _ = Imports.Add("Code");
                    return $"new Code({Escape(value.AsBsonJavaScriptWithScope.Code)}, {Lit(value.AsBsonJavaScriptWithScope.Scope, level)})";
                case BsonType.Symbol:
                    return Escape(value.AsBsonSymbol.Name);
                default:
                    return $"null /* {value.BsonType}: no literal */";
            }
        }

        private static string Key(string name) =>
            BsonText.IsIdentifier(name) ? name : Escape(name);
    }

    // ── Java ────────────────────────────────────────────────────────────────

    private sealed class JavaWriter(Op op, string connectionString) : Writer(op, connectionString)
    {
        public override string Write()
        {
            _ = Imports.Add("com.mongodb.client.MongoClient");
            _ = Imports.Add("com.mongodb.client.MongoClients");
            _ = Imports.Add("com.mongodb.client.MongoDatabase");
            _ = Imports.Add("org.bson.Document");
            if (Op.Collection is not null)
            {
                _ = Imports.Add("com.mongodb.client.MongoCollection");
            }
            Statement();
            if (UsesUuid)
            {
                _ = Imports.Add("com.mongodb.ConnectionString");
                _ = Imports.Add("com.mongodb.MongoClientSettings");
                _ = Imports.Add("org.bson.UuidRepresentation");
            }
            var head = new StringBuilder();
            foreach (string import in Imports)
            {
                _ = head.Append("import ").Append(import).Append(";\n");
            }
            if (UsesUuid)
            {
                // UUID.fromString 编码要求 uuidRepresentation=STANDARD(Java 驱动默认 UNSPECIFIED,编码 java.util.UUID 时抛错)。
                _ = head.Append("\nMongoClient client = MongoClients.create(MongoClientSettings.builder()\n")
                    .Append(Pad(1)).Append(".applyConnectionString(new ConnectionString(").Append(Escape(ConnectionString)).Append("))\n")
                    .Append(Pad(1)).Append(".uuidRepresentation(UuidRepresentation.STANDARD)\n")
                    .Append(Pad(1)).Append(".build());\n");
            }
            else
            {
                _ = head.Append("\nMongoClient client = MongoClients.create(").Append(Escape(ConnectionString)).Append(");\n");
            }
            _ = head.Append("MongoDatabase database = client.getDatabase(").Append(Escape(Op.Database)).Append(");\n");
            if (Op.Collection is { } c)
            {
                _ = head.Append("MongoCollection<Document> collection = database.getCollection(").Append(Escape(c)).Append(");\n");
            }
            return head.Append('\n').Append(Body).ToString().TrimEnd() + "\n";
        }

        private void Var(string name, BsonValue value) => Body.Append("Document ").Append(name).Append(" = ").Append(Lit(value, 0)).Append(";\n");

        private void Statement()
        {
            switch (Op.Name)
            {
                case "find" or "findOne":
                    {
                        Var("filter", Op.Filter ?? []);
                        if (Op.Count)
                        {
                            _ = Body.Append("\nlong count = collection.countDocuments(filter);\n");
                            return;
                        }
                        if (Op.Projection is { } p)
                        {
                            Var("projection", p);
                        }
                        if (Op.Sort is { } s)
                        {
                            Var("sort", s);
                        }
                        _ = Body.Append('\n');
                        if (Op.Name == "findOne")
                        {
                            _ = Body.Append("Document document = collection.find(filter)").Append(Op.Projection is null ? "" : ".projection(projection)").Append(".first();\n");
                            return;
                        }
                        _ = Imports.Add("java.util.ArrayList");
                        _ = Imports.Add("java.util.List");
                        _ = Body.Append("List<Document> documents = collection.find(filter)");
                        if (Op.Projection is not null)
                        {
                            _ = Body.Append("\n    .projection(projection)");
                        }
                        if (Op.Sort is not null)
                        {
                            _ = Body.Append("\n    .sort(sort)");
                        }
                        if (Op.Skip > 0)
                        {
                            _ = Body.Append("\n    .skip(").Append(Op.Skip).Append(')');
                        }
                        if (Op.Limit > 0)
                        {
                            _ = Body.Append("\n    .limit(").Append(Op.Limit).Append(')');
                        }
                        if (Op.Hint is { } hint)
                        {
                            _ = Body.Append(hint is BsonString ? "\n    .hintString(" : "\n    .hint(").Append(Lit(hint, 1)).Append(')');
                        }
                        if (Op.MaxTimeMs > 0)
                        {
                            _ = Imports.Add("java.util.concurrent.TimeUnit");
                            _ = Body.Append("\n    .maxTime(").Append(Op.MaxTimeMs).Append(", TimeUnit.MILLISECONDS)");
                        }
                        _ = Body.Append("\n    .into(new ArrayList<>());\n");
                        return;
                    }
                case "aggregate":
                    _ = Imports.Add("java.util.ArrayList");
                    _ = Imports.Add("java.util.Arrays");
                    _ = Imports.Add("java.util.List");
                    _ = Body.Append("List<Document> pipeline = Arrays.asList(\n");
                    for (int i = 0; i < Op.Pipeline!.Count; i++)
                    {
                        _ = Body.Append(Pad(1)).Append(Lit(Op.Pipeline[i], 1)).Append(i < Op.Pipeline.Count - 1 ? ",\n" : "\n");
                    }
                    _ = Body.Append(");\n\nList<Document> documents = collection.aggregate(pipeline).into(new ArrayList<>());\n");
                    return;
                case "countDocuments":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nlong count = collection.countDocuments(filter);\n");
                    return;
                case "estimatedDocumentCount":
                    _ = Body.Append("long count = collection.estimatedDocumentCount();\n");
                    return;
                case "distinct":
                    _ = Imports.Add("java.util.ArrayList");
                    _ = Imports.Add("java.util.List");
                    _ = Imports.Add("org.bson.BsonValue");
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nList<BsonValue> values = collection.distinct(").Append(Escape(Op.Field ?? "")).Append(", BsonValue.class).filter(filter).into(new ArrayList<>());\n");
                    return;
                case "insertOne":
                    Var("document", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\ncollection.insertOne(document);\n");
                    return;
                case "insertMany":
                    {
                        _ = Imports.Add("java.util.Arrays");
                        _ = Imports.Add("java.util.List");
                        BsonArray docs = Op.Document as BsonArray ?? [];
                        _ = Body.Append("List<Document> documents = Arrays.asList(\n");
                        for (int i = 0; i < docs.Count; i++)
                        {
                            _ = Body.Append(Pad(1)).Append(Lit(docs[i], 1)).Append(i < docs.Count - 1 ? ",\n" : "\n");
                        }
                        _ = Body.Append(");\n\ncollection.insertMany(documents);\n");
                        return;
                    }
                case "updateOne" or "updateMany" or "replaceOne" or "findOneAndUpdate" or "findOneAndReplace":
                    {
                        Var("filter", Op.Filter!);
                        string second = Op.Name is "replaceOne" or "findOneAndReplace" ? "replacement" : "update";
                        Var(second, Op.Update ?? new BsonDocument());
                        _ = Body.Append('\n');
                        if (Op.Name.StartsWith("findOneAnd", StringComparison.Ordinal))
                        {
                            string optionsType = Op.Name == "findOneAndUpdate" ? "FindOneAndUpdateOptions" : "FindOneAndReplaceOptions";
                            _ = Imports.Add("com.mongodb.client.model." + optionsType);
                            _ = Imports.Add("com.mongodb.client.model.ReturnDocument");
                            _ = Body.Append("Document document = collection.").Append(Op.Name).Append("(filter, ").Append(second).Append(", new ").Append(optionsType)
                                .Append("()\n    .returnDocument(ReturnDocument.").Append(Op.ReturnNew ? "AFTER" : "BEFORE").Append(")\n    .upsert(")
                                .Append(Op.Upsert ? "true" : "false").Append("));\n");
                            return;
                        }
                        string optionsName = Op.Name == "replaceOne" ? "ReplaceOptions" : "UpdateOptions";
                        if (Op.Upsert)
                        {
                            _ = Imports.Add("com.mongodb.client.model." + optionsName);
                        }
                        _ = Body.Append(Op.Name == "replaceOne" ? "UpdateResult" : "UpdateResult").Append(" result = collection.").Append(Op.Name).Append("(filter, ").Append(second)
                            .Append(Op.Upsert ? $", new {optionsName}().upsert(true)" : "").Append(");\n");
                        _ = Imports.Add("com.mongodb.client.result.UpdateResult");
                        return;
                    }
                case "deleteOne" or "deleteMany":
                    _ = Imports.Add("com.mongodb.client.result.DeleteResult");
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nDeleteResult result = collection.").Append(Op.Name).Append("(filter);\n");
                    return;
                case "findOneAndDelete":
                    Var("filter", Op.Filter!);
                    _ = Body.Append("\nDocument document = collection.findOneAndDelete(filter);\n");
                    return;
                case "createIndex":
                    Var("keys", Op.Document ?? new BsonDocument());
                    _ = Body.Append("\nString name = collection.createIndex(keys");
                    if (Op.Command is { ElementCount: > 0 } options)
                    {
                        _ = Imports.Add("com.mongodb.client.model.IndexOptions");
                        _ = Body.Append(", new IndexOptions()");
                        foreach (BsonElement e in options)
                        {
                            _ = Body.Append(e.Name switch
                            {
                                "unique" => $".unique({(e.Value.ToBoolean() ? "true" : "false")})",
                                "sparse" => $".sparse({(e.Value.ToBoolean() ? "true" : "false")})",
                                "name" => $".name({Escape(e.Value.ToString() ?? "")})",
                                _ => $" /* {e.Name} */"
                            });
                        }
                    }
                    _ = Body.Append(");\n");
                    return;
                case "dropIndex":
                    _ = Body.Append("collection.dropIndex(").Append(Escape(Op.Index?.ToString() ?? "")).Append(");\n");
                    return;
                case "getIndexes":
                    _ = Imports.Add("java.util.ArrayList");
                    _ = Imports.Add("java.util.List");
                    _ = Body.Append("List<Document> indexes = collection.listIndexes().into(new ArrayList<>());\n");
                    return;
                case "drop":
                    _ = Body.Append("collection.drop();\n");
                    return;
                case "stats":
                    _ = Body.Append("Document stats = database.runCommand(new Document(\"collStats\", ").Append(Escape(Op.Collection ?? "")).Append("));\n");
                    return;
                case "runCommand":
                    Var("command", Op.Command ?? []);
                    _ = Body.Append("\nDocument reply = database.runCommand(command);\n");
                    return;
                default:
                    _ = Body.Append("// This statement has no driver equivalent here.\n");
                    return;
            }
        }

        private string Lit(BsonValue value, int level)
        {
            switch (value.BsonType)
            {
                case BsonType.Document:
                    {
                        BsonDocument doc = value.AsBsonDocument;
                        if (doc.ElementCount == 0)
                        {
                            return "new Document()";
                        }
                        StringBuilder b = new StringBuilder("new Document(").Append(Escape(doc.GetElement(0).Name)).Append(", ").Append(Lit(doc[0], level + 1)).Append(')');
                        for (int i = 1; i < doc.ElementCount; i++)
                        {
                            BsonElement e = doc.GetElement(i);
                            _ = b.Append('\n').Append(Pad(level + 1)).Append(".append(").Append(Escape(e.Name)).Append(", ").Append(Lit(e.Value, level + 1)).Append(')');
                        }
                        return b.ToString();
                    }
                case BsonType.Array:
                    _ = Imports.Add("java.util.Arrays");
                    return "Arrays.asList(" + string.Join(", ", value.AsBsonArray.Select(v => Lit(v, level + 1))) + ")";
                case BsonType.String:
                    return Escape(value.AsString);
                case BsonType.Int32:
                    return value.AsInt32.ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64:
                    return value.AsInt64.ToString(CultureInfo.InvariantCulture) + "L";
                case BsonType.Double:
                    return DoubleLiteral(value.AsDouble, "Double.NaN", "Double.POSITIVE_INFINITY", "Double.NEGATIVE_INFINITY");
                case BsonType.Decimal128:
                    _ = Imports.Add("java.math.BigDecimal");
                    _ = Imports.Add("org.bson.types.Decimal128");
                    return $"new Decimal128(new BigDecimal({Escape(value.AsDecimal128.ToString())}))";
                case BsonType.Boolean:
                    return value.AsBoolean ? "true" : "false";
                case BsonType.Null:
                    return "null";
                case BsonType.ObjectId:
                    _ = Imports.Add("org.bson.types.ObjectId");
                    return $"new ObjectId({Escape(value.AsObjectId.ToString())})";
                case BsonType.DateTime when !Representable(value):
                    _ = Imports.Add("java.util.Date");
                    return $"new Date({Millis(value).ToString(CultureInfo.InvariantCulture)}L)";
                case BsonType.DateTime:
                    _ = Imports.Add("java.time.Instant");
                    _ = Imports.Add("java.util.Date");
                    return $"Date.from(Instant.parse({Escape(IsoString(value))}))";
                case BsonType.RegularExpression:
                    _ = Imports.Add("org.bson.BsonRegularExpression");
                    return $"new BsonRegularExpression({Escape(value.AsBsonRegularExpression.Pattern)}, {Escape(value.AsBsonRegularExpression.Options)})";
                case BsonType.Binary when value.AsBsonBinaryData.SubType is BsonBinarySubType.UuidStandard:
                    _ = Imports.Add("java.util.UUID");
                    UsesUuid = true;
                    return $"UUID.fromString({Escape(value.AsBsonBinaryData.ToGuid().ToString())})";
                case BsonType.Binary:
                    _ = Imports.Add("java.util.Base64");
                    _ = Imports.Add("org.bson.types.Binary");
                    return $"new Binary((byte) {(int)value.AsBsonBinaryData.SubType}, Base64.getDecoder().decode({Escape(Base64(value))}))";
                case BsonType.Timestamp:
                    _ = Imports.Add("org.bson.BsonTimestamp");
                    return $"new BsonTimestamp({value.AsBsonTimestamp.Timestamp}, {value.AsBsonTimestamp.Increment})";
                case BsonType.MinKey:
                    _ = Imports.Add("org.bson.types.MinKey");
                    return "new MinKey()";
                case BsonType.MaxKey:
                    _ = Imports.Add("org.bson.types.MaxKey");
                    return "new MaxKey()";
                case BsonType.JavaScript:
                    _ = Imports.Add("org.bson.types.Code");
                    return $"new Code({Escape(value.AsBsonJavaScript.Code)})";
                case BsonType.JavaScriptWithScope:
                    _ = Imports.Add("org.bson.types.CodeWithScope");
                    return $"new CodeWithScope({Escape(value.AsBsonJavaScriptWithScope.Code)}, {Lit(value.AsBsonJavaScriptWithScope.Scope, level)})";
                case BsonType.Symbol:
                    return Escape(value.AsBsonSymbol.Name);
                default:
                    return $"null /* {value.BsonType}: no literal */";
            }
        }
    }

    private static bool IsContainer(BsonValue value) => value.BsonType is BsonType.Document or BsonType.Array;
}
