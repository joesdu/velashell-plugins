using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Transfer;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>分片集合的统计合并、XLSX 列名、复制器整批共用的已有名字集合。</summary>
[TestClass]
public sealed class CatalogAndCopierTests
{
    [TestMethod]
    public void CollStatsFromEveryShardAreSummed()
    {
        BsonDocument Shard(string name, long count, long size, long storage, long indexes, long idIndex) => new()
        {
            { "shard", name },
            {
                "storageStats", new BsonDocument
                {
                    { "count", count }, { "size", size }, { "storageSize", storage }, { "totalIndexSize", indexes },
                    { "nindexes", 2 }, { "avgObjSize", size / Math.Max(1, count) }, { "indexSizes", new BsonDocument { { "_id_", idIndex }, { "sku_1", indexes - idIndex } } }
                }
            }
        };
        BsonDocument merged = MongoConnection.MergeShardStorage([Shard("rs0", 100, 10_000, 4096, 2048, 1024), Shard("rs1", 300, 30_000, 8192, 4096, 3072)]);
        Assert.AreEqual(400L, merged["count"].ToInt64());
        Assert.AreEqual(40_000L, merged["size"].ToInt64());
        Assert.AreEqual(12_288L, merged["storageSize"].ToInt64());
        Assert.AreEqual(6144L, merged["totalIndexSize"].ToInt64());
        Assert.AreEqual(100L, merged["avgObjSize"].ToInt64());
        Assert.AreEqual(2L, merged["nindexes"].ToInt64());
        Assert.AreEqual(4096L, merged["indexSizes"]["_id_"].ToInt64());
        Assert.AreEqual(2, merged["shards"].AsBsonDocument.ElementCount);

        BsonDocument single = MongoConnection.MergeShardStorage([Shard("rs0", 5, 50, 4096, 100, 50)]);
        Assert.AreEqual(5L, single["count"].ToInt64());
        Assert.IsFalse(single.Contains("shards"), "未分片原样返回");
        Assert.AreEqual(0, MongoConnection.MergeShardStorage([]).ElementCount);
    }

    [TestMethod]
    public void XlsxColumnNames()
    {
        Assert.AreEqual("A", XlsxWriter.ColumnName(0));
        Assert.AreEqual("Z", XlsxWriter.ColumnName(25));
        Assert.AreEqual("AA", XlsxWriter.ColumnName(26));
        Assert.AreEqual("AZ", XlsxWriter.ColumnName(51));
        Assert.AreEqual("ZZ", XlsxWriter.ColumnName(701));
        Assert.AreEqual("AAA", XlsxWriter.ColumnName(702));
        Assert.AreEqual("XFD", XlsxWriter.ColumnName(16383));
    }

    [TestMethod]
    public async Task CopierUsesAndUpdatesTheBatchNameSet()
    {
        await TestServer.RequireAsync();
        await using MongoConnection source = await TestServer.OpenAsync();
        await using MongoConnection target = await MongoConnection.ConnectAsync(TestServer.Uri, CancellationToken.None);
        string from = $"velashell_copyset_{Guid.NewGuid():N}"[..28];
        string to = from[..^2] + "to";
        try
        {
            await source.Collection(from, "a").InsertManyAsync(Enumerable.Range(0, 10).Select(static i => new BsonDocument("i", i)));
            CollectionInfo info = (await source.ListCollectionsAsync(from)).Single(static c => c.Name == "a");
            HashSet<string> existing = await CollectionCopier.ExistingNamesAsync(target, to, CancellationToken.None);
            Assert.IsEmpty(existing);
            var loc = new Loc("zh-CN");
            XferOutcome first = await CollectionCopier.CopyAsync(source, from, target, to, new XferItem("a", XferObjectKind.Collection, info, XferAction.Create),
                new XferOptions(), new XferPauseGate(), static _ => { }, static (_, _) => { }, loc, CancellationToken.None, existing);
            Assert.AreEqual(10, first.Copied);
            Assert.Contains("a", existing, "建了新集合要补进整批的名字集合");
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => CollectionCopier.CopyAsync(source, from, target, to,
                new XferItem("a", XferObjectKind.Collection, info, XferAction.Create), new XferOptions(), new XferPauseGate(), static _ => { }, static (_, _) => { },
                loc, CancellationToken.None, existing));
            XferOutcome appended = await CollectionCopier.CopyAsync(source, from, target, to, new XferItem("a", XferObjectKind.Collection, info, XferAction.Append),
                new XferOptions(), new XferPauseGate(), static _ => { }, static (_, _) => { }, loc, CancellationToken.None);
            Assert.AreEqual(10, appended.Copied + appended.Failed, "不给集合时逐个按名字问服务器:已存在,不重建,照常追加(同 _id 记失败)");
            long count = await target.Collection(to, "a").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
            Assert.AreEqual(10L, count);
        }
        finally
        {
            await source.Client.DropDatabaseAsync(from);
            await target.Client.DropDatabaseAsync(to);
        }
    }
}
