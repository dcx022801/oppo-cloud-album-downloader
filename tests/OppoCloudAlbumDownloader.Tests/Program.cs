using System.Text;
using System.Text.RegularExpressions;
using OppoCloudAlbumDownloader.Core.Models;
using OppoCloudAlbumDownloader.Core.Services;

namespace OppoCloudAlbumDownloader.Tests;

/// <summary>零依赖的控制台测试运行器；返回码 0 表示全部通过。</summary>
internal static class Program
{
    private static int _failed;
    private static int _passed;

    /// <summary>测试临时目录放在测试程序自身输出目录下，避免受系统临时目录权限策略影响。</summary>
    private static string NewTestDir() =>
        Path.Combine(AppContext.BaseDirectory, "test-tmp", Guid.NewGuid().ToString("N"));

    private static void Assert(bool condition, string message = "断言失败")
    {
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string? what = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what ?? "值"} 不相等：期望 [{expected}]，实际 [{actual}]");
    }

    private static void Test(string name, Action action)
    {
        try
        {
            action();
            _passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("FAIL " + name + " :: " + ex.Message);
        }
    }

    private static int Main()
    {
        Test("ctoken 与浏览器抓包向量一致", () =>
        {
            Equal(206884322u, OppoEnvelope.ComputeCToken("ocloudweb0123456789abcdef0123456789abcd"));
            Equal(5381u, OppoEnvelope.ComputeCToken(""));
            Equal(5381u, OppoEnvelope.ComputeCToken(null));
        });

        var ctrKey = Encoding.ASCII.GetBytes("abcdefghijklmnop");
        var ctrIv = Encoding.ASCII.GetBytes("0123456789abcdef");
        const string ctrPlain = "{\"ctoken\":12345,\"TOKENKEY\":\"abc\",\"nonce\":42,\"requestId\":\"x\"}";
        const string ctrB64 = "D11BJEzqxpVcivpw+GtTPvgOaniI00cJyUreyx0ADHvFHJYNqKH5EV8HWgTUEVX7LFxqzEn8JzGzpfao";

        Test("AES-CTR 与 pycryptodome 向量一致", () =>
        {
            var ct = OppoEnvelope.AesCtr(ctrKey, ctrIv, Encoding.UTF8.GetBytes(ctrPlain));
            Equal(ctrB64, Convert.ToBase64String(ct));
            var back = Encoding.UTF8.GetString(OppoEnvelope.DecryptV2(ctrB64, ctrKey, ctrIv));
            Equal(ctrPlain, back);
        });

        Test("V2 信封结构：RSA-2048 两段 + AES-CTR 段", () =>
        {
            var (reqData, key, iv) = OppoEnvelope.EncryptV2("{\"hello\":\"世界\"}");
            var parts = reqData.Split('.');
            Equal(3, parts.Length, "段数");
            Equal(256, Convert.FromBase64String(parts[0]).Length, "RSA key 段");
            Equal(256, Convert.FromBase64String(parts[1]).Length, "RSA iv 段");
            Equal(16, key.Length);
            Equal(16, iv.Length);
            var plain = Encoding.UTF8.GetString(OppoEnvelope.DecryptV2(parts[2], key, iv));
            Equal("{\"hello\":\"世界\"}", plain);
        });

        Test("requestId 为 21 位 [0-9a-zA-Z_-]", () =>
        {
            var set = new HashSet<string>();
            var rx = new Regex("^[0-9a-zA-Z_-]{21}$");
            for (int i = 0; i < 200; i++)
            {
                var id = OppoEnvelope.NewRequestId();
                Assert(rx.IsMatch(id), "requestId 格式错误：" + id);
                set.Add(id);
            }
            Assert(set.Count > 190, "requestId 随机性不足");
        });

        Test("文件名清洗与保留名规避", () =>
        {
            Equal("正常 文件.jpg", PathService.SanitizeFileName("正常 文件.jpg"));
            Equal("a_b_c_d_e_f_g_h_i_j.png", PathService.SanitizeFileName("a/b\\c:d*e?f\"g<h>i|j.png"));
            Equal("_CON.txt", PathService.SanitizeFileName("CON.txt"));
            Equal("_com1", PathService.SanitizeFileName("com1"));
            Equal("name", PathService.SanitizeFileName("name. "));
            Equal("未命名文件", PathService.SanitizeFileName("   "));
        });

        Test("下载文件名编码：默认单次编码，保留双重编码回退", () =>
        {
            Equal("%E7%83%AD%E6%B0%B4%E5%99%A8%26%E9%A9%AC%E6%A1%B6.jpg",
                OppoApiClient.EncodeDownloadFileName("热水器&马桶.jpg"), "单次编码应正确转义中文与 &");
            Equal("%E5%9B%BE%E7%89%87%202026-4-23%202257.png",
                OppoApiClient.EncodeDownloadFileName("图片 2026-4-23 2257.png"), "空格应编码为 %20");
            Equal("IMG_20260101_000000.jpg",
                OppoApiClient.EncodeDownloadFileName("IMG_20260101_000000.jpg"), "纯 ASCII 文件名应保持不变");
            var single = OppoApiClient.EncodeDownloadFileName("热水器&马桶.jpg");
            var dbl = OppoApiClient.EncodeDownloadFileName("热水器&马桶.jpg", true);
            Assert(single != dbl, "双重编码回退应与单次编码不同");
            Equal(Uri.EscapeDataString(single), dbl, "双重编码应等于对单次编码结果再编码");
        });

        Test("下载目录解析与 Known Folder", () =>
        {
            Assert(PathService.GetDownloadsFolder().Length > 0, "下载目录为空");
            Equal(Path.GetFullPath(PathService.GetDefaultDownloadRoot()), PathService.ResolveRoot(""));
            Equal(Path.GetFullPath("some-relative-dir"), PathService.ResolveRoot("some-relative-dir"));
            var explicitPath = Path.Combine(NewTestDir(), "oppo-explicit");
            Equal(Path.GetFullPath(explicitPath), PathService.ResolveRoot(explicitPath));
        });

        Test("目录创建与可写性检查", () =>
        {
            var root = NewTestDir();
            var nested = Path.Combine(root, "a", "b");
            Assert(PathService.TryPrepareDirectory(nested, out var err), "创建嵌套目录失败：" + err);
            Assert(Directory.Exists(nested), "目录不存在");
            var asFile = Path.Combine(root, "file.txt");
            File.WriteAllText(asFile, "x");
            Assert(!PathService.TryPrepareDirectory(asFile, out _), "文件路径不应被视为可写目录");
            Directory.Delete(root, true);
        });

        Test("落盘路径规则：年/年-月、完整跳过、重名后缀", () =>
        {
            var root = NewTestDir();
            var ms = new DateTimeOffset(2026, 12, 30, 15, 30, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var item = new AlbumItem { GlobalUniqId = "g1", FileName = "pic.jpg", FileSize = 10, Datetaken = ms };
            var expectedDir = Path.Combine(root, "2026", "2026-12");
            Equal(expectedDir, PathService.BuildDirectory(root, ms));
            var pick = PathService.ChooseTargetPath(root, item);
            Assert(!pick.AlreadyComplete, "不应跳过不存在文件");
            Equal(Path.Combine(expectedDir, "pic.jpg"), pick.Path);

            Directory.CreateDirectory(expectedDir);
            File.WriteAllBytes(pick.Path, new byte[10]);
            var skip = PathService.ChooseTargetPath(root, item);
            Assert(skip.AlreadyComplete, "大小一致且无控制文件应跳过");
            Equal(pick.Path, skip.Path);

            item.FileSize = 11;
            var renamed = PathService.ChooseTargetPath(root, item);
            Assert(!renamed.AlreadyComplete, "大小不一致不应跳过");
            Assert(renamed.Path.EndsWith("pic (1).jpg"), "应使用 (1) 后缀：" + renamed.Path);

            File.WriteAllBytes(renamed.Path, new byte[10]);
            File.WriteAllText(renamed.Path + ".aria2", "");
            var renamed2 = PathService.ChooseTargetPath(root, item);
            Assert(renamed2.Path.EndsWith("pic (2).jpg"), "残留控制文件应继续避让：" + renamed2.Path);
            Directory.Delete(root, true);
        });

        Test("并发预留路径时自动改用后缀", () =>
        {
            var root = NewTestDir();
            var ms = new DateTimeOffset(2026, 12, 30, 15, 30, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var item = new AlbumItem { GlobalUniqId = "g2", FileName = "same.jpg", FileSize = 10, Datetaken = ms };
            var basePath = Path.Combine(root, "2026", "2026-12", "same.jpg");
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { basePath };
            var second = PathService.ChooseTargetPath(root, item, reserved);
            Assert(!second.AlreadyComplete, "被预留的路径不应判定为已完整");
            Assert(second.Path.EndsWith("same (1).jpg"), "应避让已预留路径：" + second.Path);
            reserved.Add(second.Path);
            var third = PathService.ChooseTargetPath(root, item, reserved);
            Assert(third.Path.EndsWith("same (2).jpg"), "应继续避让多个预留路径：" + third.Path);
        });

        Test("时间字段优先级与默认文件名", () =>
        {
            var it = new AlbumItem { Datetaken = 0, CreateTime = 123, UploadTime = 456 };
            Equal(123L, PathService.PickTimestamp(it));
            it.CreateTime = 0;
            Equal(456L, PathService.PickTimestamp(it));
            var noName = new AlbumItem { FileName = "", FileMediaType = 1, Datetaken = 1000 };
            var baseName = PathService.BuildBaseName(noName);
            Assert(baseName.StartsWith("IMG") && baseName.EndsWith(".jpg"), "缺省图片名错误：" + baseName);
            noName.FileMediaType = 3;
            Assert(PathService.BuildBaseName(noName).EndsWith(".mp4"), "缺省视频名错误");
        });

        Test("transparent/isOlive 解析", () =>
        {
            Assert(!new AlbumItem { Transparent = "{\"isOlive\":0}" }.IsOlive);
            Assert(new AlbumItem { Transparent = "{\"isOlive\":1}" }.IsOlive);
            Assert(!new AlbumItem { Transparent = "not-json" }.IsOlive);
            Assert(!new AlbumItem().IsOlive);
            Equal(6L, new AlbumItem { FileMediaType = 3, FileSize = 6, FileName = "v.mp4" }.FileSize);
            Assert(new AlbumItem { FileMediaType = 3 }.IsVideo);
        });

        Test("文件大小格式化", () =>
        {
            Equal("512 B", PathService.FormatSize(512));
            Equal("1 KB", PathService.FormatSize(1024));
            Equal("—", PathService.FormatTime(0));
        });

        Test("设置读写、范围钳制与数据目录重定向", () =>
        {
            var dir = NewTestDir();
            Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", dir);
            try
            {
                var svc = new SettingsService();
                svc.Load();
                Equal(3, svc.Settings.MaxConcurrentDownloads, "默认并发");
                Equal(1, svc.Settings.ConnectionsPerFile, "默认连接");
                Equal(5, svc.Settings.MaxRetries, "默认重试");
                Assert(svc.Settings.RememberLoadedContent, "按账户记住加载位置应默认开启");
                svc.Settings.MaxConcurrentDownloads = 99;
                svc.Settings.ConnectionsPerFile = 0;
                svc.Settings.MaxRetries = 20;
                svc.Settings.DownloadRoot = @"D:\测试目录";
                svc.Settings.SkipStartupDirectoryPrompt = true;
                svc.Settings.RememberLoadedContent = false;
                svc.Save();
                var svc2 = new SettingsService();
                svc2.Load();
                Equal(8, svc2.Settings.MaxConcurrentDownloads);
                Equal(1, svc2.Settings.ConnectionsPerFile);
                Equal(10, svc2.Settings.MaxRetries);
                Equal(@"D:\测试目录", svc2.Settings.DownloadRoot);
                Assert(svc2.Settings.SkipStartupDirectoryPrompt, "跳过提示未保存");
                Assert(!svc2.Settings.RememberLoadedContent, "关闭加载位置记录未保存");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", null);
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        Test("下载索引读写", () =>
        {
            var dir = NewTestDir();
            Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", dir);
            try
            {
                var idx = new IndexStore();
                idx.Load();
                idx.Set(new DownloadRecord { GlobalUniqId = "abc", FileName = "a.jpg", FileSize = 5, FinalPath = @"C:\x\a.jpg", Status = "Completed" });
                var idx2 = new IndexStore();
                idx2.Load();
                var rec = idx2.Get("abc");
                Assert(rec != null && rec.FileSize == 5 && rec.Status == "Completed" && rec.FinalPath.EndsWith("a.jpg"), "索引记录读取失败");
                idx2.Remove("abc");
                Assert(idx2.Get("abc") == null, "索引删除失败");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", null);
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        Test("账户加载缓存：按账户隔离并保存游标与条目", () =>
        {
            var dir = NewTestDir();
            Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", dir);
            try
            {
                var s1 = new OppoSession();
                s1.UpsertCookie("USER_ID_DIGEST", "digest-a", ".oppo.com", "/");
                var s2 = new OppoSession();
                s2.UpsertCookie("USER_ID_DIGEST", "digest-b", ".oppo.com", "/");
                var k1 = AccountLoadCache.GetAccountKey(s1);
                var k2 = AccountLoadCache.GetAccountKey(s2);
                Equal(32, k1.Length, "账户哈希长度");
                Assert(k1 != k2, "不同账户应隔离");
                Equal(k1, AccountLoadCache.GetAccountKey(s1), "同一账户应稳定");
                var fallbackKey = AccountLoadCache.GetAccountKey(new OppoSession(), "user-1");
                Equal(32, fallbackKey.Length, "Cookie 缺失时应可用账户号回退");
                Assert(fallbackKey != k1, "不同来源的账户标识不应冲突");

                var timeline = new SourceOption { Device = new DeviceOption { DeviceId = "syncAll", ModeType = "sync" } };
                var album = new SourceOption { Device = timeline.Device, Album = new AlbumDirItem { AlbumId = "album-1" } };
                var timelineKey = AccountLoadCache.GetSourceKey(timeline);
                var albumKey = AccountLoadCache.GetSourceKey(album);
                Assert(timelineKey != albumKey, "时间线与相册来源应隔离");

                AccountLoadCache.Save(k1, timelineKey, new SourceCacheSnapshot
                {
                    Items = new List<AlbumItem> { new() { GlobalUniqId = "g1", FileName = "a.jpg", UserId = "raw-user" } },
                    TimelineCursor = "cursor-1",
                    FirstTimelinePage = false,
                    TimelineFinal = false,
                });
                var loaded = AccountLoadCache.Load(k1, timelineKey);
                Assert(loaded != null && loaded.Items.Count == 1, "缓存快照应可读取");
                Equal("cursor-1", loaded!.TimelineCursor, "分页游标");
                Assert(!loaded.FirstTimelinePage && !loaded.TimelineFinal, "分页状态应保留");
                Assert(loaded.Items[0].UserId == null, "缓存不应保存原始账户号");
                Assert(AccountLoadCache.Load(k2, timelineKey) == null, "其他账户不应读到该缓存");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", null);
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        Test("批量清理索引只写盘一次且不长时间阻塞", () =>
        {
            var dir = NewTestDir();
            Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", dir);
            try
            {
                const int count = 3000;
                var idx = new IndexStore();
                for (int i = 0; i < count; i++)
                {
                    idx.SetDeferred(new DownloadRecord
                    {
                        GlobalUniqId = "g" + i,
                        FileName = "f" + i + ".jpg",
                        FileSize = 10,
                        FinalPath = Path.Combine(dir, "missing", "f" + i + ".jpg"),
                        Status = i % 3 == 0 ? "Completed" : "Interrupted",
                    });
                }
                idx.Save();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var changed = IndexMaintenance.CleanupIncomplete(idx);
                sw.Stop();
                Equal(count, changed, "应更新全部记录");
                Assert(sw.ElapsedMilliseconds < 5000, "批量清理耗时过长：" + sw.ElapsedMilliseconds + " ms");
                Assert(idx.All.All(r => r.Status == "Interrupted"), "缺失文件的记录应标记为 Interrupted");
                var idx2 = new IndexStore();
                idx2.Load();
                Equal(count, idx2.All.Count(), "清理结果应只写盘一次并完整保存");
                Assert(idx2.All.All(r => r.Status == "Interrupted"), "落盘后的记录状态错误");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", null);
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        Test("启动清理可跳过 Completed 的全量磁盘复查", () =>
        {
            var dir = NewTestDir();
            Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", dir);
            try
            {
                var idx = new IndexStore();
                idx.SetDeferred(new DownloadRecord { GlobalUniqId = "c1", FileName = "a.jpg", FileSize = 10, FinalPath = Path.Combine(dir, "missing", "a.jpg"), Status = "Completed" });
                idx.SetDeferred(new DownloadRecord { GlobalUniqId = "f1", FileName = "b.jpg", FileSize = 10, FinalPath = Path.Combine(dir, "missing", "b.jpg"), Status = "Interrupted" });
                idx.Save();
                var changed = IndexMaintenance.CleanupIncomplete(idx, verifyCompleted: false);
                Equal(1, changed, "只应处理未完成记录");
                Equal("Completed", idx.Get("c1")?.Status, "跳过复查时 Completed 状态不应改写");
                Equal("Interrupted", idx.Get("f1")?.Status, "未完成记录仍应清理");
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPPO_CLOUD_DATA_DIR", null);
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        Console.WriteLine($"\n总计：通过 {_passed}，失败 {_failed}");
        return _failed == 0 ? 0 : 1;
    }
}
