using FSendDesktop.Models;
using FSendDesktop.Services;

// 文件闪传 API 冒烟测试：对真实 WSA 设备跑全链路（只创建/删除自己的测试文件）
var baseUrl = args.Length > 0 ? args[0] : "http://172.30.75.143:2333";
var client = new FSendClient(baseUrl);
int pass = 0, fail = 0;

void Check(string name, bool ok, string extra = "")
{
    if (ok) { pass++; Console.WriteLine($"  ✓ {name} {extra}"); }
    else { fail++; Console.WriteLine($"  ✗ {name} {extra}"); }
}

Console.WriteLine($"== 文件闪传 API 冒烟测试 → {baseUrl} ==\n");

// 1. deviceInfo
var info = await client.GetDeviceInfoAsync();
Check("deviceInfo", info is { Code: 0 }, $"{info?.DeviceName} v{info?.AppVersion}");

// 2. 列目录
var root = await client.ListPathAsync("/storage/emulated/0");
Check("path 列目录", (root?.Children.Count ?? 0) > 0, $"{root?.Children.Count} 项");

// 3. 分类
var cats = await client.GetCategoryListAsync();
Check("categoryList", cats?.CategoryList.Count > 0, string.Join(",", cats?.CategoryList.Take(3) ?? Array.Empty<string>()));
var photos = await client.ListAllPhotosAsync();
Check("images/list", photos is not null, $"{photos?.Children.Count} 张");
var videos = await client.ListAllVideosAsync();
Check("videos", videos is not null, $"{videos?.Children.Count} 个");
var music = await client.ListMusicAsync();
Check("musicsV2", music is not null, $"{music.Count} 首");
var apps = await client.ListAppsAsync();
Check("installedAppListV2", apps is not null, $"{apps?.Children.Count} 个");

// 4. 单文件下载（拿一张图片）
var img = photos?.Children.FirstOrDefault(c => FileIcons_IsImage(c.Name)) ?? root?.Children.FirstOrDefault(c => !c.IsFolder);
if (img is not null)
{
    var tmp = Path.Combine(Path.GetTempPath(), "fsend_test_dl.bin");
    using (var s = await client.DownloadFileStreamAsync(img.AbsolutePath))
    using (var f = File.Create(tmp))
        await s.CopyToAsync(f);
    var size = new FileInfo(tmp).Length;
    Check("单文件下载", size == img.Size, $"{img.Name} {size}B");
    File.Delete(tmp);
}
else Check("单文件下载", false, "无测试文件");

// 5. 创建测试文件 → 上传 → 验证 → 重命名 → 复制 → 移动 → 删除
var testDir = "/storage/emulated/0/Download";
var localFile = Path.Combine(Path.GetTempPath(), "fsend_e2e_test.txt");
await File.WriteAllTextAsync(localFile, $"文件闪传桌面端冒烟测试 {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n");

// 上传（走 preUpload + upload 全 header 流程）
try
{
    await client.PreUploadAsync("fsend_e2e_test.txt", false, testDir);
    await client.UploadFileAsync(localFile, testDir, "fsend_e2e_test.txt", null);
    Check("preUpload+upload", true, testDir);
}
catch (Exception ex) { Check("preUpload+upload", false, ex.Message); }

var after = await client.ListPathAsync(testDir);
var uploaded = after?.Children.FirstOrDefault(c => c.Name == "fsend_e2e_test.txt");
Check("上传结果验证", uploaded is not null, $"size={uploaded?.Size}");

if (uploaded is not null)
{
    // 重命名
    var rn = await client.RenameAsync(uploaded.AbsolutePath, "fsend_e2e_test_renamed.txt");
    Check("rename", rn.Code == 0, rn.NewFilePath);

    // 复制
    var cp = await client.CopyMoveAsync(rn.NewFilePath ?? uploaded.AbsolutePath, testDir, 2, false);
    Check("copyFile", cp.Code == 0, cp.DestFilePath);

    // 移动（把复制件移到 内部存储/文件闪传 目录，官方接收目录）
    var moveDir = "/storage/emulated/0/Download/文件闪传";
    var mv = await client.CopyMoveAsync(cp.DestFilePath ?? "", moveDir, 2, true);
    Check("moveFile", mv.Code == 0, mv.DestFilePath);

    // 清理：删除移动件 + 重命名件
    var paths = new List<string> { moveDir + "/fsend_e2e_test_renamed.txt" };
    try { await client.DeleteAsync(paths); Check("delete", true, "已清理移动件"); }
    catch (Exception ex) { Check("delete", false, ex.Message); }
    try { await client.DeleteAsync(new List<string> { testDir + "/fsend_e2e_test_renamed.txt" }); Check("delete", true, "已清理重命名件"); }
    catch (Exception ex) { Check("delete", false, ex.Message); }
}

// 6. 打包下载（zip 流程）
try
{
    var id = await client.CreateZipDownloadAsync(new[] { testDir + "/文件闪传" });
    using var zip = await client.DownloadZipStreamAsync(id);
    var tmpZip = Path.Combine(Path.GetTempPath(), "fsend_test.zip");
    using (var f = File.Create(tmpZip)) await zip.CopyToAsync(f);
    var magic = new byte[4];
    using (var fs = File.OpenRead(tmpZip)) { await fs.ReadAsync(magic); }
    bool isZip = magic[0] == 'P' && magic[1] == 'K';
    Check("zip 打包下载", isZip, $"{new FileInfo(tmpZip).Length}B");
    File.Delete(tmpZip);
}
catch (Exception ex) { Check("zip 打包下载", false, ex.Message); }

// 7. 消息
var msgs = await client.GetMessageListAsync();
Check("messageList", msgs is { Code: 0 }, $"{msgs?.MessageList.Count} 条");

// 启动 WS 接收循环（与 DeviceSession 同构）
var wsCts = new CancellationTokenSource();
var wsTask = client.RunWebSocketAsync(null, null, null, null, null, _ => { }, wsCts.Token);
await Task.Delay(1500);   // 等连接建立

await client.SendTextAsync($"冒烟测试消息 {DateTime.Now:HH:mm:ss}");
await Task.Delay(800);
var msgs2 = await client.GetMessageListAsync();
Check("WS 文本消息", (msgs2?.MessageList.Count ?? 0) > (msgs?.MessageList.Count ?? 0), "已在服务器落库");
var last = msgs2?.MessageList.LastOrDefault();
if (last is not null)
{
    await client.DeleteMessageAsync(last.Id);
    var msgs3 = await client.GetMessageListAsync();
    Check("deleteMessage", (msgs3?.MessageList.Count ?? 0) == (msgs2?.MessageList.Count ?? 0) - 1, "已清理测试消息");
}
wsCts.Cancel();
try { await wsTask; } catch { }

Console.WriteLine($"\n== 结果: {pass} 通过, {fail} 失败 ==");
return fail == 0 ? 0 : 1;

static bool FileIcons_IsImage(string name)
{
    var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
    return ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp";
}
