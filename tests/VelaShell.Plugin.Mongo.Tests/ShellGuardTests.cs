using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Shell;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 写护栏的白名单与 runCommand 后门、游标修饰落到驱动上。解析部分不连服务器;执行部分每个测试自建
/// <c>velashell_guard_*</c> 库,收尾删掉。
/// </summary>
[TestClass]
public sealed class ShellGuardTests
{
    private sealed class StubGuard : IShellGuard
    {
        public bool Writable { get; set; } = true;

        public bool Answer { get; set; } = true;

        public bool ConfirmWrites { get; set; } = true;

        public bool DisableDropDatabase { get; set; } = true;

        public List<ShellConfirmation> Asked { get; } = [];

        public int WriteChecks { get; private set; }

        public bool EnsureWritable(string database)
        {
            WriteChecks++;
            return Writable;
        }

        public Task<bool> ConfirmAsync(ShellConfirmation confirmation)
        {
            Asked.Add(confirmation);
            return Task.FromResult(Answer);
        }
    }

    private static ShellCommand Parse(string text) => ShellParser.Parse(ShellScript.Split(text)[0]);

    [TestMethod]
    [DataRow("db.runCommand({ aggregate: \"a\", pipeline: [{ $out: \"b\" }], cursor: {} })")]
    [DataRow("db.runCommand({ aggregate: \"a\", pipeline: [{ $match: {} }, { $merge: { into: \"b\" } }], cursor: {} })")]
    [DataRow("db.runCommand({ mapReduce: \"a\", map: \"function(){}\", reduce: \"function(){}\", out: \"b\" })")]
    [DataRow("db.runCommand({ grantPrivilegesToRole: \"r\", privileges: [] })")]
    [DataRow("db.runCommand({ revokePrivilegesFromRole: \"r\", privileges: [] })")]
    [DataRow("db.runCommand({ dropAllUsersFromDatabase: 1 })")]
    [DataRow("db.runCommand({ dropAllRolesFromDatabase: 1 })")]
    [DataRow("db.adminCommand({ bulkWrite: 1, ops: [], nsInfo: [] })")]
    [DataRow("db.adminCommand({ shardCollection: \"a.b\", key: { _id: 1 } })")]
    [DataRow("db.adminCommand({ replSetStepDown: 60 })")]
    [DataRow("db.runCommand({ profile: 2 })")]
    [DataRow("db.runCommand({ validate: \"a\", repair: true })")]
    [DataRow("db.runCommand({ explain: { delete: \"a\", deletes: [{ q: {}, limit: 0 }] } })")]
    [DataRow("db.runCommand({ someFutureCommand: 1 })")]
    [DataRow("db.runCommand(\"dropDatabase\")")]
    [DataRow("db.aggregate([{ $documents: [{ a: 1 }] }, { $out: \"b\" }])")]
    public void WriteCommandsAreRecognised(string text) => Assert.IsTrue(Parse(text).IsWrite, text);

    [TestMethod]
    [DataRow("db.runCommand({ find: \"a\", filter: {} })")]
    [DataRow("db.runCommand({ aggregate: \"a\", pipeline: [{ $match: {} }], cursor: {} })")]
    [DataRow("db.runCommand({ mapReduce: \"a\", map: \"function(){}\", reduce: \"function(){}\", out: { inline: 1 } })")]
    [DataRow("db.runCommand({ count: \"a\" })")]
    [DataRow("db.runCommand({ distinct: \"a\", key: \"x\" })")]
    [DataRow("db.runCommand({ listCollections: 1 })")]
    [DataRow("db.runCommand({ collStats: \"a\" })")]
    [DataRow("db.runCommand({ dbStats: 1 })")]
    [DataRow("db.adminCommand({ serverStatus: 1 })")]
    [DataRow("db.adminCommand({ hello: 1 })")]
    [DataRow("db.adminCommand({ isMaster: 1 })")]
    [DataRow("db.adminCommand({ buildInfo: 1 })")]
    [DataRow("db.adminCommand({ ping: 1 })")]
    [DataRow("db.runCommand({ connectionStatus: 1 })")]
    [DataRow("db.runCommand({ usersInfo: 1 })")]
    [DataRow("db.adminCommand({ getParameter: \"*\" })")]
    [DataRow("db.adminCommand({ currentOp: 1 })")]
    [DataRow("db.adminCommand({ replSetGetStatus: 1 })")]
    [DataRow("db.adminCommand({ listDatabases: 1 })")]
    [DataRow("db.runCommand({ profile: -1 })")]
    [DataRow("db.runCommand({ validate: \"a\" })")]
    [DataRow("db.runCommand({ explain: { find: \"a\", filter: {} }, verbosity: \"executionStats\" })")]
    [DataRow("db.runCommand(\"ping\")")]
    [DataRow("db.aggregate([{ $currentOp: {} }])")]
    public void ReadCommandsStayReadable(string text) => Assert.IsFalse(Parse(text).IsWrite, text);

    private static async Task<(MongoConnection Connection, string Database)> OpenAsync()
    {
        await TestServer.RequireAsync();
        MongoConnection connection = await TestServer.OpenAsync();
        return (connection, "velashell_guard_" + Guid.NewGuid().ToString("N")[..8]);
    }

    private static async Task<ShellResult> RunAsync(ShellExecutor executor, string database, string text) =>
        await executor.ExecuteAsync(Parse(text), new ShellSession(database), new ShellRunOptions { MaxTimeMs = 10_000 });

    [TestMethod]
    public async Task RunCommand_HonoursTheDropGuards()
    {
        (MongoConnection connection, string database) = await OpenAsync();
        await using (connection)
        {
            try
            {
                await connection.Collection(database, "keep").InsertOneAsync(new BsonDocument("a", 1));
                var guard = new StubGuard { DisableDropDatabase = true };
                var executor = new ShellExecutor(connection, guard, new Loc("zh-CN"));

                _ = await Assert.ThrowsAsync<ShellExecutionException>(() => RunAsync(executor, database, "db.runCommand({ dropDatabase: 1 })"));
                _ = await Assert.ThrowsAsync<ShellExecutionException>(() => RunAsync(executor, database, "db.runCommand(\"dropDatabase\")"));
                Assert.AreEqual(1L, await connection.EstimatedCountAsync(database, "keep"), "禁用 dropDatabase 时 runCommand 也不能删库");

                guard.Answer = false;
                ShellResult declined = await RunAsync(executor, database, "db.runCommand({ drop: \"keep\" })");
                Assert.IsTrue(declined.Declined);
                Assert.AreEqual(ShellConfirmKind.Drop, guard.Asked.Single().Kind, "与 db.c.drop() 一样要手打集合名确认");
                Assert.AreEqual("keep", guard.Asked.Single().Collection);
                Assert.AreEqual(1L, await connection.EstimatedCountAsync(database, "keep"));

                guard.Writable = false;
                ShellResult blocked = await RunAsync(executor, database, "db.runCommand({ aggregate: \"keep\", pipeline: [{ $out: \"copy\" }], cursor: {} })");
                Assert.IsTrue(blocked.Declined, "只读模式下 runCommand 的 $out 要拦");
                ShellResult blockedDb = await RunAsync(executor, database, "db.aggregate([{ $documents: [{ a: 1 }] }, { $out: \"copy\" }])");
                Assert.IsTrue(blockedDb.Declined, "库级 aggregate 的 $out 也要拦");
                ShellResult read = await RunAsync(executor, database, "db.runCommand({ count: \"keep\" })");
                Assert.IsFalse(read.Declined, "只读命令照常放行");
                Assert.AreEqual(1, read.Documents[0]["n"].ToInt32());
            }
            finally
            {
                await connection.Client.DropDatabaseAsync(database);
            }
        }
    }

    [TestMethod]
    public async Task Find_CursorModifiersReachTheDriver()
    {
        (MongoConnection connection, string database) = await OpenAsync();
        await using (connection)
        {
            try
            {
                var orders = connection.Collection(database, "orders");
                await orders.InsertManyAsync(Enumerable.Range(0, 10).Select(static i => new BsonDocument { { "n", i }, { "s", i % 2 == 0 ? "even" : "odd" } }));
                _ = await orders.Indexes.CreateOneAsync(new MongoDB.Driver.CreateIndexModel<BsonDocument>(new BsonDocument("n", 1)));
                var executor = new ShellExecutor(connection, new StubGuard(), new Loc("zh-CN"));

                ShellResult range = await RunAsync(executor, database, "db.orders.find().min({ n: 3 }).max({ n: 6 }).hint({ n: 1 })");
                Assert.AreEqual("3,4,5", string.Join(",", range.Documents.Select(static d => d["n"].ToInt32())));

                ShellResult keys = await RunAsync(executor, database, "db.orders.find({ n: { $lt: 2 } }).hint({ n: 1 }).returnKey()");
                Assert.IsTrue(keys.Documents.All(static d => d.Names.SequenceEqual(["n"])), "returnKey 只返回索引键");

                ShellResult withRecordId = await RunAsync(executor, database, "db.orders.find({ n: 1 }).showRecordId()");
                Assert.IsTrue(withRecordId.Documents.Single().Contains("$recordId"));

                ShellResult noTimeout = await RunAsync(executor, database, "db.orders.find().noCursorTimeout().limit(2)");
                Assert.HasCount(2, noTimeout.Documents);

                ShellResult countAll = await RunAsync(executor, database, "db.orders.find().skip(2).limit(3).count()");
                Assert.AreEqual(10L, countAll.Documents[0]["count"].ToInt64());
                ShellResult countApplied = await RunAsync(executor, database, "db.orders.find().skip(2).limit(3).count(true)");
                Assert.AreEqual(3L, countApplied.Documents[0]["count"].ToInt64(), "count(true) 计 skip / limit");

                _ = await Assert.ThrowsAsync<ShellExecutionException>(() => RunAsync(executor, database, "db.orders.find().readPref(\"secondary\")"));
                _ = await Assert.ThrowsAsync<ShellExecutionException>(() => RunAsync(executor, database, "db.orders.find().readConcern(\"majority\")"));
            }
            finally
            {
                await connection.Client.DropDatabaseAsync(database);
            }
        }
    }
}
