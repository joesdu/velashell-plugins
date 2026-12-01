using Avalonia.Controls;
using Avalonia.VisualTree;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Shell;
using VelaShell.Plugin.Mongo.Staging;
using VelaShell.Plugin.Mongo.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 编辑 / 查询界面的几处回归:文档编辑器带上网格暂存、URI 里的口令不落盘、限时解锁挂在连接上、
/// JSON 卡片的编辑跨重查保留、冲突对话框排队、日期原样回车不暂存、网格水平虚拟化、示例连接串。
/// </summary>
[TestClass]
public sealed class UiReviewFixesTests
{
    private static readonly Loc Zh = new("zh-CN");

    private static readonly BsonDateTime Stamp = new(new DateTime(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc));

    private static async Task<(IMongoClient Client, string Database, IMongoCollection<BsonDocument> Collection)> SeedAsync()
    {
        var client = new MongoClient(TestServer.Uri);
        string database = "velashell_uifix_" + Guid.NewGuid().ToString("N")[..8];
        IMongoCollection<BsonDocument> collection = client.GetDatabase(database).GetCollection<BsonDocument>("orders");
        await collection.InsertManyAsync(
        [
            new BsonDocument { { "_id", 1 }, { "status", "paid" }, { "qty", 2 }, { "note", "a" }, { "updatedAt", Stamp } },
            new BsonDocument { { "_id", 2 }, { "status", "pending" }, { "qty", 1 }, { "note", "b" }, { "updatedAt", Stamp } }
        ]);
        return (client, database, collection);
    }

    private static async Task<CollectionTabViewModel> OpenTabAsync(Workbench bench, string database, string collection)
    {
        bench.Session.OpenCollection(database, collection);
        var tab = (CollectionTabViewModel)bench.ViewModel.ActiveTab!;
        for (int i = 0; i < 200 && (tab.IsLoading || tab.Rows.Count == 0); i++)
        {
            await Screens.PumpAsync(5);
        }
        await Screens.PumpAsync(20);
        return tab;
    }

    private static CollectionRow RowOf(CollectionTabViewModel tab, int id) => tab.Rows.Single(r => r.Id?.Equals(new BsonInt32(id)) == true);

    // ── 1. 文档编辑器带上网格暂存 ───────────────────────────────────────────

    /// <summary>
    /// 网格里暂存了修改再「在文档编辑器中编辑」:编辑器的原像是服务器版本、表单里是原像 + 暂存,
    /// 所以保存时暂存的修改一起写进去(而不是只写对话框里动过的、再把暂存丢掉);
    /// 暂存里改过的 updatedAt 也不当乐观并发的版本去筛,不会凭空冲突。
    /// </summary>
    [TestMethod]
    public void Opening_a_staged_row_in_the_editor_keeps_the_staged_edits() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        (IMongoClient client, string database, IMongoCollection<BsonDocument> collection) = await SeedAsync();
        try
        {
            await using Workbench bench = await Screens.OpenWorkbenchAsync(database);
            CollectionTabViewModel tab = await OpenTabAsync(bench, database, "orders");
            CollectionRow row = RowOf(tab, 1);
            Assert.IsTrue(tab.Stage(row, "status", "shipped"));
            Assert.IsTrue(tab.Stage(row, "updatedAt", new BsonDateTime(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc))));
            row = RowOf(tab, 1);

            tab.OpenInEditor(row);
            var editor = (DocumentEditorDialogViewModel)bench.ViewModel.Dialog!;
            Assert.AreEqual("paid", editor.Original!["status"].AsString, "the editor's original is the server version");
            Assert.AreEqual(Stamp, editor.BuildFilter()!["updatedAt"], "the concurrency filter uses the server's updatedAt, not the staged one");
            Assert.IsTrue(editor.HasChanges, "the staged edits show up as changes in the editor");
            Assert.Contains("shipped", editor.CommandText);

            await editor.SaveCommand.ExecuteAsync();
            for (int i = 0; i < 100 && tab.HasPending; i++)
            {
                await Screens.PumpAsync(5);
            }
            BsonDocument stored = await collection.Find(new BsonDocument("_id", 1)).FirstAsync();
            Assert.AreEqual("shipped", stored["status"].AsString, "the staged edit was written, not silently dropped");
            Assert.IsFalse(tab.HasPending);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    });

    // ── 2. URI 里的口令不落盘 ──────────────────────────────────────────────

    /// <summary>URI 形态里写的 user:pass@:用户名挪进用户名栏,口令进密钥库,插件存储里只有不带凭据的 URI。</summary>
    [TestMethod]
    public void Saving_a_uri_with_credentials_moves_the_password_to_the_keychain() => Screens.OnUi(static async () =>
    {
        using var context = new TestPluginContext();
        var shell = new MongoWorkspaceViewModel(Zh, context, new MongoStore(context));
        var view = new MongoWorkspaceView(shell);
        var window = new Window { Width = 1440, Height = 836, Content = view };
        window.Show();
        try
        {
            await shell.InitializeAsync();
            shell.NewConnection();
            var dialog = (ConnectionDialogViewModel)shell.Dialog!;
            dialog.Name = "uri-conn";
            dialog.IsUriTopology = true;
            dialog.Uri = "mongodb://alice:s3cret-pw@10.0.0.9:27017/shop?authSource=admin";
            await dialog.SaveCommand.ExecuteAsync();
            await Screens.PumpAsync(5);
            Assert.IsTrue(string.IsNullOrEmpty(dialog.Error), dialog.Error);

            var store = new MongoProfileStore(context);
            MongoProfile saved = (await store.LoadAsync()).Single();
            Assert.IsFalse(saved.Host.Contains("s3cret", StringComparison.Ordinal), saved.Host);
            Assert.Contains("10.0.0.9", saved.Host);
            Assert.AreEqual("alice", saved.Username);
            string password = await store.GetPasswordAsync(saved.Id);
            Assert.AreEqual("s3cret-pw", password);
            foreach (string key in await context.Storage.GetKeysAsync())
            {
                System.Text.Json.JsonElement raw = await context.Storage.GetAsync<System.Text.Json.JsonElement>(key);
                Assert.IsFalse(raw.GetRawText().Contains("s3cret", StringComparison.Ordinal), "口令绝不能落进插件存储");
            }

            // 早先存进来的(URI 里还带着口令)再打开编辑:框里不露口令,用户名回到用户名栏。
            var legacy = new MongoProfile { Name = "legacy", Host = "mongodb://bob:old-pw@10.0.0.8:27017/" };
            legacy.Set(MongoSettings.KeyTopology, "uri");
            var edit = new ConnectionDialogViewModel(shell, legacy, isNew: false);
            Assert.IsFalse(edit.Uri.Contains("old-pw", StringComparison.Ordinal), edit.Uri);
            Assert.IsFalse(edit.Uri.Contains("bob", StringComparison.Ordinal), edit.Uri);
            Assert.AreEqual("bob", edit.Username);
        }
        finally
        {
            window.Close();
            shell.Dispose();
        }
    });

    [TestMethod]
    public void Strip_credentials_leaves_uris_without_credentials_untouched()
    {
        (string clean, string? user, string? password) = ConnectionDialogViewModel.StripCredentials("mongodb://u:p%40ss@h1:27017,h2:27018/db?replicaSet=rs0");
        Assert.AreEqual("u", user);
        Assert.AreEqual("p@ss", password);
        Assert.IsFalse(clean.Contains('@'), clean);
        Assert.Contains("replicaSet=rs0", clean);

        const string plain = "mongodb://h1:27017/?directConnection=true";
        Assert.AreEqual((plain, (string?)null, (string?)null), ConnectionDialogViewModel.StripCredentials(plain));
        Assert.AreEqual(("not a uri", (string?)null, (string?)null), ConnectionDialogViewModel.StripCredentials("not a uri"));
    }

    // ── 4. 限时解锁挂在连接上 ──────────────────────────────────────────────

    /// <summary>「解锁写入 15 分钟」的计时在连接的护栏上:点解锁的那个标签页关了,到点照样锁回去。</summary>
    [TestMethod]
    public void Timed_unlock_relocks_even_after_the_tab_is_closed() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        await using Workbench bench = await Screens.OpenWorkbenchAsync();
        CollectionTabViewModel tab = await OpenTabAsync(bench, Screens.Database, "orders");
        WriteGuard guard = bench.Session.Guard;
        guard.IsReadOnly = true;

        guard.UnlockFor(TimeSpan.FromMilliseconds(150));
        Assert.IsFalse(guard.IsReadOnly);
        Assert.IsNotNull(guard.UnlockedUntil);
        await tab.CloseCommand.ExecuteAsync();
        tab.Dispose();
        for (int i = 0; i < 100 && !guard.IsReadOnly; i++)
        {
            await Screens.PumpAsync(2);
        }
        Assert.IsTrue(guard.IsReadOnly, "the connection goes back to read-only although the tab that unlocked it is gone");
        Assert.IsNull(guard.UnlockedUntil);
        Assert.Contains(static t => t.Title == Zh["State_Relocked"], bench.ViewModel.Toasts);

        // 手动锁回去(或改成一直开着)就作废计时。
        guard.UnlockFor(TimeSpan.FromMilliseconds(100));
        guard.IsReadOnly = false;
        Assert.IsNull(guard.UnlockedUntil, "a manual toggle cancels the timed relock");
        await Screens.PumpAsync(30);
        Assert.IsFalse(guard.IsReadOnly, "the cancelled timer does not relock");
    });

    // ── 5. JSON 卡片的编辑跨重查保留 ───────────────────────────────────────

    [TestMethod]
    public void A_json_card_being_edited_survives_a_requery() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        (IMongoClient client, string database, _) = await SeedAsync();
        try
        {
            await using Workbench bench = await Screens.OpenWorkbenchAsync(database);
            CollectionTabViewModel tab = await OpenTabAsync(bench, database, "orders");
            tab.ViewMode = CollectionViewMode.Json;
            await Screens.PumpAsync(5);
            JsonCardViewModel card = tab.Cards.Single(c => c.Row.Id?.Equals(new BsonInt32(2)) == true);
            card.BeginEdit();
            Assert.IsTrue(card.IsEditing);
            string typed = card.EditText.Replace("\"pending\"", "\"on-hold\"", StringComparison.Ordinal);
            Assert.AreNotEqual(card.EditText, typed);
            card.EditText = typed;

            await tab.RunQueryAsync(resetPage: false);
            await Screens.PumpAsync(5);

            JsonCardViewModel again = tab.Cards.Single(c => c.Row.Id?.Equals(new BsonInt32(2)) == true);
            Assert.AreNotSame(card, again, "the rows are new objects after a re-query");
            Assert.IsTrue(again.IsEditing, "the card stays in edit mode");
            Assert.AreEqual(typed, again.EditText, "the half-typed text is kept");
            Assert.AreSame(again, tab.FocusedCard);
            Assert.IsTrue(again.Update());
            Assert.AreEqual("on-hold", tab.Staging.EditOf(new BsonInt32(2))!.Find("status")!.Value!.AsString);
            tab.Staging.Clear();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    });

    // ── 6. 冲突对话框排队 ──────────────────────────────────────────────────

    /// <summary>
    /// 两份冲突逐份处理;处理第一份时的重新提交又冲突(1′),1′ 排到队尾 ——
    /// 不再当场弹出来又被外层接着弹的冲突 2 顶掉。
    /// </summary>
    [TestMethod]
    public void Conflicts_raised_while_resolving_are_queued_not_lost() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        (IMongoClient client, string database, IMongoCollection<BsonDocument> collection) = await SeedAsync();
        try
        {
            await using Workbench bench = await Screens.OpenWorkbenchAsync(database);
            CollectionTabViewModel tab = await OpenTabAsync(bench, database, "orders");
            Assert.IsTrue(tab.Stage(RowOf(tab, 1), "status", "mine-1"));
            Assert.IsTrue(tab.Stage(RowOf(tab, 2), "status", "mine-2"));
            _ = await collection.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, new BsonDocument("$set", new BsonDocument("status", "theirs")));

            await tab.ApplyCommand.ExecuteAsync();
            await Screens.PumpAsync(5);
            var first = (ConflictDialogViewModel)bench.ViewModel.Dialog!;
            Assert.AreEqual(new BsonInt32(1), first.Conflict.Edit.Id);
            Assert.AreEqual(2, tab.PendingConflictCount);

            // 我看冲突的这几秒里服务器又改了 #1:覆盖时的重新提交会再撞上。
            _ = await collection.UpdateOneAsync(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("status", "theirs-again")));
            await first.OverwriteCommand.ExecuteAsync();
            await Screens.PumpAsync(5);

            var second = (ConflictDialogViewModel)bench.ViewModel.Dialog!;
            Assert.AreEqual(new BsonInt32(2), second.Conflict.Edit.Id, "the outer queue goes on with conflict 2");
            Assert.AreEqual(2, tab.PendingConflictCount, "conflict 1' waits behind it");
            await second.DiscardMineCommand.ExecuteAsync();
            await Screens.PumpAsync(5);

            var third = (ConflictDialogViewModel)bench.ViewModel.Dialog!;
            Assert.AreEqual(new BsonInt32(1), third.Conflict.Edit.Id, "conflict 1' is shown once 2 is resolved");
            await third.OverwriteCommand.ExecuteAsync();
            await Screens.PumpAsync(5);
            Assert.AreEqual(0, tab.PendingConflictCount);
            BsonDocument stored = await collection.Find(new BsonDocument("_id", 1)).FirstAsync();
            Assert.AreEqual("mine-1", stored["status"].AsString);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    });

    // ── 7 / 8. 顶掉查询、停止 ──────────────────────────────────────────────

    [TestMethod]
    public void Interrupted_errors_are_recognised_as_a_stop()
    {
        Assert.IsFalse(CollectionTabViewModel.IsInterrupted(new TimeoutException()));
        Assert.IsFalse(CollectionTabViewModel.IsInterrupted(new InvalidOperationException()));
    }

    /// <summary>查找不再在查询跑着的时候灰掉:新的一次顶掉旧的。</summary>
    [TestMethod]
    public void Find_stays_available_while_a_query_runs() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        await using Workbench bench = await Screens.OpenWorkbenchAsync();
        CollectionTabViewModel tab = await OpenTabAsync(bench, Screens.Database, "orders");
        Task running = tab.RunQueryAsync(resetPage: true);
        Assert.IsTrue(tab.IsLoading);
        Assert.IsTrue(tab.FindCommand.CanExecute(null), "Find can supersede the running query");
        await tab.FindCommand.ExecuteAsync();
        await running;
        for (int i = 0; i < 100 && tab.IsLoading; i++)
        {
            await Screens.PumpAsync(5);
        }
        Assert.IsFalse(tab.IsLoading);
        Assert.DoesNotContain(static t => t.Request.Kind == ToastKind.Error, bench.ViewModel.Toasts, "a superseded query is not a failure");
    });

    // ── 12. 日期原样回车不暂存 ─────────────────────────────────────────────

    [TestMethod]
    public void Committing_an_unchanged_date_editor_stages_nothing() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        (IMongoClient client, string database, _) = await SeedAsync();
        try
        {
            await using Workbench bench = await Screens.OpenWorkbenchAsync(database);
            CollectionTabViewModel tab = await OpenTabAsync(bench, database, "orders");
            CollectionRow row = RowOf(tab, 1);
            CollectionCell cell = row.CellOf(tab.Columns.Single(static c => c.Name == "updatedAt"))!;
            tab.BeginCellEdit(cell);
            Assert.IsNotNull(cell.Editor);
            Assert.AreEqual(cell.Editor.InitialText, cell.Editor.Text);
            Assert.IsTrue(tab.CommitCellEdit(cell));
            Assert.IsTrue(tab.Staging.IsEmpty, "Enter on an untouched date (local time, possibly a repeated DST hour) is not an edit");
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    });

    // ── P1. 网格水平虚拟化 ─────────────────────────────────────────────────

    [TestMethod]
    public void Cell_window_slices_the_row_and_pads_the_rest() => Screens.OnUi(static async () =>
    {
        await TestServer.RequireAsync();
        (IMongoClient client, string database, _) = await SeedAsync();
        try
        {
            await using Workbench bench = await Screens.OpenWorkbenchAsync(database);
            CollectionTabViewModel tab = await OpenTabAsync(bench, database, "orders");
            foreach (CollectionColumn column in tab.Columns)
            {
                column.Width = 700;
            }
            await Screens.PumpAsync(10);
            CellWindow window = tab.CellWindow;
            Assert.IsLessThan(tab.Columns.Count - 1, window.Last, "columns beyond the viewport get no cell controls");
            CollectionRow row = tab.Rows[0];
            Assert.HasCount(window.Last - window.First + 1, row.VisibleCells);
            Assert.AreEqual(700d * (tab.Columns.Count - 1 - window.Last), row.TrailWidth);
            CollectionTabView view = bench.Window.GetVisualDescendants().OfType<CollectionTabView>().First(static v => v.IsEffectivelyVisible);
            int realized = view.Grid.List.GetVisualDescendants().OfType<Border>()
                .Count(b => b.Classes.Contains("gcell") && b.DataContext is CollectionCell c && ReferenceEquals(c.Row, row));
            Assert.AreEqual(row.VisibleCells.Count, realized);

            // 当前列挪到最后一列:横向滚过去,它的单元格建出来,内联编辑照常。
            CollectionColumn last = tab.Columns[^1];
            tab.CurrentColumn = last;
            await Screens.PumpAsync(10);
            Assert.AreEqual(tab.Columns.Count - 1, tab.CellWindow.Last);
            Assert.IsGreaterThan(0, tab.CellWindow.First);
            Assert.AreEqual(700d * tab.CellWindow.First, tab.Rows[0].LeadWidth);
            CollectionCell cell = tab.Rows[0].CellOf(last)!;
            tab.BeginCellEdit(cell);
            await Screens.PumpAsync(5);
            Assert.IsTrue(view.Grid.List.GetVisualDescendants().OfType<GridEditBox>().Any(), "the editor of an off-screen column is realized after scrolling");
            CollectionTabViewModel.CancelCellEdit(cell);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    });

    // ── 13. 阶段片段的占位符 ───────────────────────────────────────────────

    [TestMethod]
    public void Stage_snippet_placeholders_follow_the_ui_language()
    {
        var en = new Loc("en-US");
        Assert.AreEqual("<field>", en["Query_SnipField"]);
        Assert.AreEqual("<字段>", Zh["Query_SnipField"]);
        Assert.AreEqual("<value>", en["Query_SnipValue"]);
    }

    // ── 14. 示例代码的连接串 ───────────────────────────────────────────────

    [TestMethod]
    public void Sample_connection_string_is_a_real_credential_free_uri()
    {
        var hosts = new MongoProfile { Name = "h", Host = "10.0.0.5", Port = 27018, Username = "ops" };
        hosts.Set(MongoSettings.KeyReplicaSet, "rs0");
        (string uri, string? note) = QueryTabViewModel.SampleConnection(hosts, "10.0.0.5:27018", Zh);
        Assert.StartsWith("mongodb://10.0.0.5:27018", uri);
        Assert.Contains("replicaSet=rs0", uri);
        Assert.IsFalse(uri.Contains("ops", StringComparison.Ordinal), uri);
        Assert.IsNull(note);

        var withUri = new MongoProfile { Name = "u", Host = "mongodb://bob:pw@db1:27017/shop" };
        withUri.Set(MongoSettings.KeyTopology, "uri");
        (uri, _) = QueryTabViewModel.SampleConnection(withUri, MongoConnection.RedactUri(withUri.Host), Zh);
        Assert.StartsWith("mongodb://db1:27017", uri);
        Assert.IsFalse(uri.Contains("mongodb://mongodb://", StringComparison.Ordinal), uri);
        Assert.IsFalse(uri.Contains("bob", StringComparison.Ordinal) || uri.Contains("pw", StringComparison.Ordinal), uri);

        var srv = new MongoProfile { Name = "s", Host = "cluster0.example.net" };
        srv.Set(MongoSettings.KeyTopology, "srv");
        (uri, _) = QueryTabViewModel.SampleConnection(srv, "cluster0.example.net", Zh);
        Assert.StartsWith("mongodb+srv://cluster0.example.net", uri);

        var tunnel = new MongoProfile { Name = "t", Host = "10.20.3.21", Port = 27017 };
        tunnel.Set(MongoSettings.KeyJumpSession, "bastion-1");
        (uri, note) = QueryTabViewModel.SampleConnection(tunnel, "10.20.3.21:27017  ↝ bastion", Zh);
        Assert.StartsWith("mongodb://10.20.3.21:27017", uri);
        Assert.IsFalse(uri.Contains('↝'), uri);
        Assert.AreEqual(Zh["Query_CodeTunnelNote"], note);
        string code = CodeExportDialogViewModel.WithNote("x", note, CodeTarget.Python);
        Assert.StartsWith("# ", code);
    }

    // ── P4. 文档编辑器的重算防抖 ───────────────────────────────────────────

    [TestMethod]
    public void Document_editor_recompute_is_debounced() => Screens.OnUi(static async () =>
    {
        var workspace = new DocEditorWorkspace();
        var info = new CollectionInfo("shop", "orders", CollectionKind.Collection, []);
        var original = new BsonDocument { { "_id", 1 }, { "status", "paid" }, { "note", "x" } };
        var vm = new DocumentEditorDialogViewModel(workspace, info, original, null);
        Assert.IsFalse(vm.HasChanges);
        vm.AddFieldCommand.Execute(null);
        Assert.IsTrue(vm.IsRecomputePending, "an edit schedules a recompute instead of running it on the spot");
        for (int i = 0; i < 50 && vm.IsRecomputePending; i++)
        {
            await Screens.PumpAsync(2);
        }
        Assert.IsFalse(vm.IsRecomputePending, "the debounced recompute runs once typing stops");
        await Task.CompletedTask;
    });
}
