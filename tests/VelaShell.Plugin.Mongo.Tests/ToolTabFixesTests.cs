using System.Collections.ObjectModel;
using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.Plugin.Mongo.Ui;
using VelaShell.Plugin.Mongo.Ui.GridFs;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 工具类标签页的几处纯逻辑:CIDR 前缀按地址族限长、多项下载避让同名、缩略图缓存的 LRU、
/// 当前操作表按 opid 原地同步、验证规则的"会不会拒绝"判定。不连服务器。
/// </summary>
[TestClass]
public sealed class ToolTabFixesTests
{
    [TestMethod]
    public void Cidr_prefix_is_limited_by_address_family()
    {
        Assert.IsNull(UserAdmin.FirstInvalidAddress("10.0.0.0/32, 10.0.0.0/0, ::1/128, fe80::/10"));
        Assert.AreEqual("10.0.0.0/33", UserAdmin.FirstInvalidAddress("10.0.0.1, 10.0.0.0/33"));
        Assert.AreEqual("::1/129", UserAdmin.FirstInvalidAddress("::1/129"));
        Assert.AreEqual("10.0.0.0/", UserAdmin.FirstInvalidAddress("10.0.0.0/"));
    }

    [TestMethod]
    public void Folder_download_never_overwrites_and_uniquifies_collisions()
    {
        string dir = Path.Combine(Path.GetTempPath(), "velashell-gridfs-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "photo.png"), "existing");
            _ = Directory.CreateDirectory(Path.Combine(dir, "docs"));
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 本地已有同名文件 → (2);同一批里再来一个同名 → (3);与已有目录同名也避让。
            Assert.AreEqual(Path.Combine(dir, "photo (2).png"), GridFsTabViewModel.UniqueLocalPath(Path.Combine(dir, "photo.png"), taken));
            Assert.AreEqual(Path.Combine(dir, "photo (3).png"), GridFsTabViewModel.UniqueLocalPath(Path.Combine(dir, "photo.png"), taken));
            Assert.AreEqual(Path.Combine(dir, "docs (2)"), GridFsTabViewModel.UniqueLocalPath(Path.Combine(dir, "docs"), taken));
            Assert.AreEqual(Path.Combine(dir, "new.txt"), GridFsTabViewModel.UniqueLocalPath(Path.Combine(dir, "new.txt"), taken));
            Assert.AreEqual(Path.Combine(dir, "NEW (2).txt"), GridFsTabViewModel.UniqueLocalPath(Path.Combine(dir, "NEW.txt"), taken),
                "names that differ only in case collide on case-insensitive file systems");
            Assert.AreEqual("existing", File.ReadAllText(Path.Combine(dir, "photo.png")), "the existing file is untouched");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void Thumbnail_cache_is_lru_and_keys_on_upload_date()
    {
        var cache = new GridFsThumbnailCache(2);
        var first = new GridFsFile(ObjectId.GenerateNewId(), "a.png", 10, 255 * 1024, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, null);
        GridFsFile reuploaded = first with { UploadDate = first.UploadDate!.Value.AddMinutes(1) };
        Assert.AreNotEqual(GridFsThumbnailCache.Key(first), GridFsThumbnailCache.Key(reuploaded), "a re-upload under the same _id is a different image");

        _ = cache.Add("a", null);
        _ = cache.Add("b", null);
        Assert.IsTrue(cache.TryGet("a", out _), "touch a → b is now the least recently used");
        _ = cache.Add("c", null);
        Assert.AreEqual(2, cache.Count);
        Assert.IsTrue(cache.TryGet("a", out _));
        Assert.IsFalse(cache.TryGet("b", out _), "the least recently used entry is evicted");
        Assert.IsTrue(cache.TryGet("c", out _));
        cache.Dispose();
        Assert.AreEqual(0, cache.Count);
    }

    [TestMethod]
    public void Current_ops_are_synced_in_place_by_opid()
    {
        var ops = new ObservableCollection<ProfilerOpRow> { Op(1, 5), Op(2, 3), Op(3, 1) };
        ProfilerOpRow one = ops[0];
        ProfilerOpRow three = ops[2];
        int resets = 0;
        ops.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                resets++;
            }
        };

        // 2 结束了;3 跑得比 1 还久了;新来一个 4。
        ProfilerTabViewModel.SyncOps(ops, [Op(3, 12), Op(1, 7), Op(4, 0.5)]);

        Assert.AreEqual(0, resets, "no Clear: scroll position and hover survive");
        Assert.AreSequenceEqual(["3", "1", "4"], ops.Select(static o => o.OpIdText).ToArray());
        Assert.AreSame(three, ops[0], "a surviving op keeps its row object");
        Assert.AreSame(one, ops[1]);
        Assert.AreEqual(12, three.Seconds);
        Assert.IsTrue(three.IsLong);
    }

    [TestMethod]
    public void Only_error_actions_reject_writes()
    {
        Assert.IsTrue(DesignTabViewModel.IsRejecting("error"));
        Assert.IsTrue(DesignTabViewModel.IsRejecting("errorAndLog"));
        Assert.IsFalse(DesignTabViewModel.IsRejecting("warn"));
    }

    /// <summary>新建用户的密码要再输一遍:不一致不能保存,生成的密码两栏一起填。</summary>
    [TestMethod]
    [TestCategory("Integration")]
    public void New_user_password_needs_confirmation() => Screens.OnUi(async () =>
    {
        await TestServer.RequireAsync();
        await using Workbench bench = await Screens.OpenWorkbenchAsync();
        bench.Session.OpenUsers("shop");
        var tab = (UsersTabViewModel)bench.ViewModel.ActiveTab!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while ((tab.IsLoading || tab.Users.Count == 0) && DateTime.UtcNow < deadline)
        {
            await Screens.PumpAsync(5);
        }
        tab.NewUserCommand.Execute(null);
        UserEditorViewModel editor = tab.UserEditor!;
        editor.NewName = "velashell_confirm_" + Guid.NewGuid().ToString("N")[..6];
        editor.Roles.Rows.First(static r => r.Database == "shop").Cells[0].IsChecked = true;
        editor.Password = "Typed-Pass-123456";
        Assert.IsFalse(editor.CanSave, "an unconfirmed password can't be saved");
        editor.PasswordConfirm = "Typed-Pass-12345";
        Assert.IsTrue(editor.PasswordMismatch);
        Assert.IsFalse(editor.CanSave);
        editor.PasswordConfirm = editor.Password;
        Assert.IsFalse(editor.PasswordMismatch);
        Assert.IsTrue(editor.CanSave, editor.ValidationError);
        editor.GenerateCommand.Execute(null);
        Assert.AreEqual(editor.Password, editor.PasswordConfirm, "a generated password fills both boxes");
        Assert.IsTrue(editor.CanSave, editor.ValidationError);
    });

    private static ProfilerOpRow Op(int id, double seconds) =>
        new(id, id.ToString(System.Globalization.CultureInfo.InvariantCulture), "query", "shop.orders", "find {}", "10.0.0.1", seconds, 1);
}
