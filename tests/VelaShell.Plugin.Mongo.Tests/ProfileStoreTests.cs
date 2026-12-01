using VelaShell.Plugin.Mongo.Core;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>已保存连接的读改写互斥、只回写"最近连上"、解析缓存的失效。</summary>
[TestClass]
public sealed class ProfileStoreTests
{
    [TestMethod]
    public async Task ConcurrentSavesDoNotLoseEachOther()
    {
        var context = new TestPluginContext { PluginId = "velashell.mongo" };
        var stores = new[] { new MongoProfileStore(context), new MongoProfileStore(context) };
        MongoProfile[] profiles = [.. Enumerable.Range(0, 64).Select(static i => new MongoProfile { Name = $"p{i}", Host = "h" })];
        await Task.WhenAll(profiles.Select((p, i) => Task.Run(() => stores[i % 2].SaveAsync(p, null))));
        IReadOnlyList<MongoProfile> saved = await stores[0].LoadAsync();
        Assert.HasCount(64, saved, "两份 store 共用同一把锁,并发保存一条都不丢");
    }

    [TestMethod]
    public async Task TouchOnlyChangesTheTimestamp()
    {
        var context = new TestPluginContext { PluginId = "velashell.mongo" };
        var store = new MongoProfileStore(context);
        var profile = new MongoProfile { Name = "old", Host = "h" };
        await store.SaveAsync(profile, null);
        MongoProfile stale = profile.Clone();

        profile.Name = "edited in the dialog";
        await store.SaveAsync(profile, null);
        var at = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.IsTrue(await store.TouchLastConnectedAsync(stale.Id, at));

        MongoProfile stored = (await store.LoadAsync()).Single();
        Assert.AreEqual("edited in the dialog", stored.Name, "回写时间不能把对话框刚存的修改盖回去");
        Assert.AreEqual(at, stored.LastConnectedAt);
        Assert.IsFalse(await store.TouchLastConnectedAsync("missing", at));
    }

    [TestMethod]
    public void ParsedIsCachedAndInvalidatedBySet()
    {
        var profile = new MongoProfile();
        MongoSettings first = profile.Parsed;
        Assert.AreSame(first, profile.Parsed, "不重复解析");
        Assert.AreEqual(MongoEnvironment.Development, profile.Environment);
        profile.Set(MongoSettings.KeyEnvironment, "production");
        Assert.AreEqual(MongoEnvironment.Production, profile.Environment);
        Assert.IsTrue(profile.Parsed.ReadOnly);
        profile.Settings = [];
        Assert.AreEqual(MongoEnvironment.Development, profile.Environment);
    }
}
