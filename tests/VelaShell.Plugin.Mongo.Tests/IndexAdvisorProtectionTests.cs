using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Analysis;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>索引顾问不建议删的索引:TTL、分片键的支撑索引、排序规则不同的"前缀"。</summary>
[TestClass]
public sealed class IndexAdvisorProtectionTests
{
    private static readonly DateTime Now = new(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc);

    private static AdvisorIndex Index(string name, string key, long? ops = 100, BsonDocument? extra = null)
    {
        BsonDocument keyDoc = BsonDocument.Parse(key);
        var spec = new BsonDocument { { "v", 2 }, { "key", keyDoc }, { "name", name } };
        if (extra is not null)
        {
            _ = spec.Merge(extra);
        }
        return new AdvisorIndex(name, keyDoc, spec, ops, Now.AddDays(-30), 64L << 20);
    }

    [TestMethod]
    public void TtlIndexIsNeverRedundantOrUnused()
    {
        AdvisorIndex[] indexes =
        [
            Index("createdAt_1", "{ createdAt: 1 }", ops: 0, extra: new BsonDocument("expireAfterSeconds", 3600)),
            Index("createdAt_1_status_1", "{ createdAt: 1, status: 1 }")
        ];
        Assert.IsEmpty(IndexAdvisor.Advise([], indexes, Now), "TTL 索引删了过期文档就不再清理");
    }

    [TestMethod]
    public void ShardKeyIndexIsNeverRedundantOrUnused()
    {
        AdvisorIndex[] indexes =
        [
            Index("tenant_1", "{ tenant: 1 }", ops: 0),
            Index("tenant_1_createdAt_-1", "{ tenant: 1, createdAt: -1 }")
        ];
        Assert.IsNotEmpty(IndexAdvisor.Advise([], indexes, Now), "未分片时照常建议");
        IReadOnlyList<AdvisorSuggestion> sharded = IndexAdvisor.Advise([], indexes, Now, BsonDocument.Parse("{ tenant: 1 }"));
        Assert.IsFalse(sharded.Any(static a => a.Index?.Name == "tenant_1"), "分片键的支撑索引不能删");
    }

    [TestMethod]
    public void DifferentCollationIsNotARedundantPrefix()
    {
        var caseInsensitive = new BsonDocument("collation", new BsonDocument { { "locale", "en" }, { "strength", 2 } });
        AdvisorIndex[] indexes =
        [
            Index("name_1", "{ name: 1 }", extra: caseInsensitive),
            Index("name_1_age_1", "{ name: 1, age: 1 }")
        ];
        Assert.IsFalse(IndexAdvisor.Advise([], indexes, Now).Any(static a => a.Kind == AdvisorKind.RedundantIndex));

        AdvisorIndex[] same =
        [
            Index("name_1", "{ name: 1 }", extra: caseInsensitive),
            Index("name_1_age_1", "{ name: 1, age: 1 }", extra: caseInsensitive)
        ];
        Assert.AreEqual("name_1", IndexAdvisor.Advise([], same, Now).Single(static a => a.Kind == AdvisorKind.RedundantIndex).Index!.Name);
    }
}
