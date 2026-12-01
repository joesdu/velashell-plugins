using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>查询历史落盘前脱敏、截断:口令只在宿主的密钥库里,不躺在明文的历史表里。</summary>
[TestClass]
public sealed class QueryHistoryRedactionTests
{
    [TestMethod]
    [DataRow("db.createUser({ user: \"ops\", pwd: \"s3cr3t\", roles: [] })", "db.createUser({ user: \"ops\", pwd: \"***\", roles: [] })")]
    [DataRow("db.runCommand({ createUser: 'ops', pwd: 'it\\'s', roles: [] })", "db.runCommand({ createUser: 'ops', pwd: '***', roles: [] })")]
    [DataRow("db.updateUser(\"ops\", { \"pwd\" : \"new\" })", "db.updateUser(\"ops\", { \"pwd\" : \"***\" })")]
    [DataRow("db.auth({ user: \"u\", password: \"p\" })", "db.auth({ user: \"u\", password: \"***\" })")]
    [DataRow("db.runCommand({ createUser: \"u\", PasswordDigest: `abc` })", "db.runCommand({ createUser: \"u\", PasswordDigest: `***` })")]
    [DataRow("db.changeUserPassword(\"ops\", \"hunter2\")", "db.changeUserPassword(\"ops\", \"***\")")]
    [DataRow("db.auth('ops', 'hunter2')", "db.auth('ops', '***')")]
    [DataRow("// mongodb://ops:hunter2@10.0.0.1/shop", "// mongodb://ops:****@10.0.0.1/shop")]
    public void PasswordsAreMasked(string input, string expected) =>
        Assert.AreEqual(expected, MongoStore.RedactHistoryText(input));

    [TestMethod]
    [DataRow("db.createUser({ user: \"ops\", pwd: passwordPrompt(), roles: [] })")]
    [DataRow("db.orders.find({ status: \"paid\" })")]
    [DataRow("db.users.find({ passwordHint: \"x\" })")]
    [DataRow("db.changeUserPassword(\"ops\", passwordPrompt())")]
    public void NonSecretsAreUntouched(string input) =>
        Assert.AreEqual(input, MongoStore.RedactHistoryText(input));

    [TestMethod]
    public void LongTextIsTruncated()
    {
        string text = "db.a.find({ x: \"" + new string('y', 20_000) + "\" })";
        string stored = MongoStore.PrepareHistoryText(text);
        Assert.AreEqual(MongoStore.HistoryTextLimit + 1, stored.Length);
        Assert.EndsWith("…", stored);
    }

    [TestMethod]
    public async Task AppendedHistoryIsRedactedOnDisk()
    {
        var context = new TestPluginContext { PluginId = "velashell.mongo" };
        var store = new MongoStore(context);
        await store.AppendQueryHistoryAsync("conn", new QueryHistoryEntry(DateTimeOffset.UtcNow, "admin",
            "db.createUser({ user: \"ops\", pwd: \"s3cr3t\", roles: [] })", 3, true));
        IReadOnlyList<QueryHistoryEntry> history = await store.LoadQueryHistoryAsync("conn");
        Assert.HasCount(1, history);
        Assert.DoesNotContain("s3cr3t", history[0].Text);
        Assert.Contains("pwd: \"***\"", history[0].Text);
    }
}
