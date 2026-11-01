using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>
/// 文件闪传手机端（NanoHTTPD, 默认 :2333）REST + WebSocket 客户端。
/// 协议细节见 research/研究结论.md。
/// </summary>
public sealed class FSendClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private string _token = "";
    private volatile ClientWebSocket? _activeWs;

    public string BaseUrl => _baseUri.ToString().TrimEnd('/');
    public string HostPort => $"{_baseUri.IdnHost}:{_baseUri.Port}";

    public FSendClient(string baseUrl)
    {
        if (!UrlGuard.IsAllowedDeviceUrl(baseUrl, out _baseUri))
            throw new ArgumentException($"拒绝的设备地址：{baseUrl}");
        _http = new HttpClient { BaseAddress = new Uri(BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.ConnectionClose = false;
    }

    public void SetToken(string token) => _token = token ?? "";

    private void AddCommonHeaders(HttpRequestMessage req)
    {
        if (_token.Length > 0) req.Headers.Add("token", _token);
        req.Headers.Add("lang", "zh-CN");
    }

    private async Task<T?> GetJsonAsync<T>(string pathAndQuery, CancellationToken ct = default) where T : ApiResult
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
            AddCommonHeaders(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            Infrastructure.Log.Write("FSendClient.GET", $"{pathAndQuery} -> {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms len={body.Length}");
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{resp.StatusCode} {pathAndQuery}");
            return JsonSerializer.Deserialize<T>(body, JsonOpts);
        }
        catch (Exception ex)
        {
            Infrastructure.Log.Write("FSendClient.GET", $"{pathAndQuery} !! {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            throw;
        }
    }

    private async Task<T?> PostJsonAsync<T>(string path, object payload, CancellationToken ct = default) where T : ApiResult
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json")
        };
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{resp.StatusCode} {path}");
        return JsonSerializer.Deserialize<T>(body, JsonOpts);
    }

    private static void EnsureOk(ApiResult? r, string what)
    {
        if (r is null) throw new InvalidOperationException($"{what}: 空响应");
        if (r.Code != 0) throw new InvalidOperationException($"{what}: {r.Message}（code {r.Code}）");
    }

    // ---------- 基础 ----------

    public async Task<DeviceInfoResult?> GetDeviceInfoAsync(CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Infrastructure.Log.Write("FSendClient", $"deviceInfo -> {BaseUrl}");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "deviceInfo");
            AddCommonHeaders(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            Infrastructure.Log.Write("FSendClient", $"deviceInfo <- {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms len={body.Length}");
            return JsonSerializer.Deserialize<DeviceInfoResult>(body, JsonOpts);
        }
        catch (Exception ex)
        {
            Infrastructure.Log.Write("FSendClient", $"deviceInfo !! {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            throw;
        }
    }

    public Task<PathResult?> ListPathAsync(string path, bool showHidden = false, CancellationToken ct = default)
        => GetJsonAsync<PathResult>($"path?path={Uri.EscapeDataString(path)}&showHiddenFiles={showHidden.ToString().ToLower()}&loadFrom=filesystem", ct);

    public Task<CategoryListResult?> GetCategoryListAsync(CancellationToken ct = default)
        => GetJsonAsync<CategoryListResult>("categoryList", ct);

    public Task<CustomLocationResult?> GetCustomLocationAsync(CancellationToken ct = default)
        => GetJsonAsync<CustomLocationResult>("customLocation", ct);

    // ---------- 分类列表 ----------

    public Task<PathResult?> ListAllPhotosAsync(CancellationToken ct = default) => GetJsonAsync<PathResult>("images/list", ct);
    public Task<PathResult?> ListAllVideosAsync(CancellationToken ct = default) => GetJsonAsync<PathResult>("videos", ct);
    public async Task<List<MusicEntry>> ListMusicAsync(CancellationToken ct = default)
    {
        var r = await GetJsonAsync<MusicListResult>("musicsV2", ct);
        return r?.Children ?? new();
    }
    private sealed class MusicListResult : ApiResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("children")]
        public List<MusicEntry> Children { get; set; } = new();
    }
    public Task<PathResult?> ListAppsAsync(CancellationToken ct = default) => GetJsonAsync<PathResult>("installedAppListV2", ct);
    public Task<PathResult?> ListDocumentsAsync(CancellationToken ct = default)
        => GetJsonAsync<PathResult>("documents?fileType=pdf,doc,docx,ppt,pptx,xls,xlsx,key,pages,numbers,csv,epub,mobi,azw3,txt,md", ct);
    public Task<PathResult?> ListZipsAsync(CancellationToken ct = default) => GetJsonAsync<PathResult>("documents?fileType=zip,rar,7z", ct);
    public Task<PathResult?> ListApksAsync(CancellationToken ct = default) => GetJsonAsync<PathResult>("documents?fileType=apk", ct);
    public Task<PathResult?> ListByFileTypesAsync(string fileTypes, CancellationToken ct = default)
        => GetJsonAsync<PathResult>($"documents?fileType={Uri.EscapeDataString(fileTypes)}", ct);

    /// <summary>高级搜索（官方 /search 全参数）。</summary>
    public Task<PathResult?> SearchAdvancedAsync(SearchQuery q, CancellationToken ct = default)
        => GetJsonAsync<PathResult>($"search?{q.ToQueryString()}", ct);

    /// <summary>新建文件夹（官方协议 GET /newFolder）。</summary>
    public async Task<FileEntry?> NewFolderAsync(string parentPath, string folderName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"newFolder?path={Uri.EscapeDataString(parentPath)}&folderName={Uri.EscapeDataString(folderName)}");
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var r = JsonSerializer.Deserialize<PathResult>(body, JsonOpts);
        if (r is null || r.Code != 0) throw new InvalidOperationException($"新建文件夹失败: {r?.Message ?? body}");
        return r.Children.FirstOrDefault();
    }

    // ---------- 相册（官方 /album 协议） ----------

    public Task<AlbumListResult?> ListAlbumsAsync(string? folderId = null, CancellationToken ct = default)
        => GetJsonAsync<AlbumListResult>(folderId is null ? "album/list" : $"album/list?folderId={Uri.EscapeDataString(folderId)}", ct);

    public Task<PathResult?> ListAlbumPhotosAsync(string albumPath, CancellationToken ct = default)
        => GetJsonAsync<PathResult>($"path?path={Uri.EscapeDataString(albumPath)}&showHiddenFiles=false&loadFrom=gallery", ct);

    public async Task CreateAlbumAsync(string name, int type, string? parentAlbumId, CancellationToken ct = default)
    {
        var payload = new { name, type, parentAlbumId };
        var r = await PostJsonAsync<ApiResult>("album/new", payload, ct);
        EnsureOk(r, "新建相册");
    }

    public async Task DeleteAlbumsAsync(IReadOnlyList<string> albumIds, IReadOnlyList<string> folderIds, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("album/delete", new { albumIds, folderIds }, ct);
        EnsureOk(r, "删除相册");
    }

    public async Task RenameAlbumAsync(string albumId, string newName, bool isFolder, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("album/rename", new { albumId, newName, isFolder }, ct);
        EnsureOk(r, "重命名相册");
    }

    public async Task AddPhotosToAlbumAsync(string albumId, IReadOnlyList<string> photoIds, bool isCopy = true, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("album/addPhoto", new { albumId, photoIds, isCopy }, ct);
        EnsureOk(r, "添加到相册");
    }

    public async Task RemovePhotosFromAlbumAsync(string albumId, IReadOnlyList<string> photoIds, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("album/removePhoto", new { albumId, photoIds }, ct);
        EnsureOk(r, "从相册移除");
    }

    public async Task MoveAlbumsAsync(IReadOnlyList<string> albumIds, string? targetFolderId, string? targetPath, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("album/moveAlbum", new { albumIds, targetFolderId, targetPath }, ct);
        EnsureOk(r, "移动相册");
    }

    // ---------- 测速（官方 /test 协议） ----------

    /// <summary>延迟测试（POST /test/ping → pong）。</summary>
    public async Task<double> PingTestAsync(CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, "test/ping");
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();
        if (!resp.IsSuccessStatusCode || !body.Contains("pong")) throw new InvalidOperationException("ping 失败");
        return sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>下载测速：/test/download 为无限随机流，读取指定时长后按实际字节算速率。</summary>
    public async Task<double> DownloadSpeedTestAsync(int seconds = 3, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds + 5));
        using var req = new HttpRequestMessage(HttpMethod.Get, "test/download");
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        resp.EnsureSuccessStatusCode();
        using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[512 * 1024];
        long total = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read <= 0) break;
                total += read;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        sw.Stop();
        return total / 1024.0 / 1024.0 / Math.Max(0.2, sw.Elapsed.TotalSeconds);   // MB/s
    }

    /// <summary>上传测速：向 /test/upload 发送随机数据。</summary>
    public async Task<double> UploadSpeedTestAsync(int seconds = 3, CancellationToken ct = default)
    {
        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        long total = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var req = new HttpRequestMessage(HttpMethod.Post, "test/upload") { Content = content };
            AddCommonHeaders(req);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            total += payload.Length;
        }
        sw.Stop();
        return total / 1024.0 / 1024.0 / Math.Max(0.2, sw.Elapsed.TotalSeconds);   // MB/s
    }

    public Task<PathResult?> SearchAsync(string keyword, CancellationToken ct = default)
        => GetJsonAsync<PathResult>($"search?keyword={Uri.EscapeDataString(keyword)}", ct);

    // ---------- 下载 ----------

    /// <summary>单文件下载流（调用方负责释放）。</summary>
    public async Task<Stream> DownloadFileStreamAsync(string path, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"file?path={Uri.EscapeDataString(path)}&download=true");
        AddCommonHeaders(req);
        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    /// <summary>多文件/文件夹打包：创建 zip 任务，返回任务 id。</summary>
    public async Task<string> CreateZipDownloadAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<DownloadTaskResult>("file/download", new { paths }, ct);
        EnsureOk(r, "创建打包下载");
        return r!.Id;
    }

    public async Task<Stream> DownloadZipStreamAsync(string id, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"file/download?id={Uri.EscapeDataString(id)}");
        AddCommonHeaders(req);
        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    // ---------- 上传 ----------

    /// <summary>预上传（GET + header 预检），folderPath 可空。</summary>
    public async Task PreUploadAsync(string fileName, bool toGallery, string? folderPath, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "preUpload");
        req.Headers.Add("fname", Uri.EscapeDataString(fileName));
        req.Headers.Add("uploadToGallery", toGallery ? "true" : "false");
        req.Headers.Add("uploadToAlbum", "false");
        req.Headers.Add("albumPath", "");
        if (!string.IsNullOrEmpty(folderPath)) req.Headers.Add("path", Uri.EscapeDataString(folderPath));
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode && body.Contains("\"code\":0")) return;
        throw new InvalidOperationException($"preUpload 失败: {body}");
    }

    /// <summary>上传文件正文到 targetFolder（相对手机存储）。打开文件遇瞬时占用（杀软扫描）自动重试。</summary>
    public async Task UploadFileAsync(
        string localFilePath, string? targetFolder, string? remoteName,
        IProgress<(long done, long total)>? progress, CancellationToken ct = default)
    {
        var fi = new FileInfo(localFilePath);
        remoteName ??= fi.Name;
        var sessionId = Guid.NewGuid().ToString("D");

        System.IO.Stream OpenLocal()
        {
            for (var attempt = 1; ; attempt++)
            {
                try { return fi.OpenRead(); }
                catch (IOException) when (attempt < 4)
                {
                    System.Threading.Thread.Sleep(400);
                }
            }
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, "upload")
        {
            Content = new StreamContent(OpenLocal())
        };
        req.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Headers.Add("fname", Uri.EscapeDataString(remoteName));
        req.Headers.Add("uploadTotalFiles", "1");
        req.Headers.Add("uploadFinishedFiles", "0");
        req.Headers.Add("uploadTotalBytes", fi.Length.ToString());
        req.Headers.Add("uploadSessionId", sessionId);
        req.Headers.Add("part", "1");
        req.Headers.Add("uploadToGallery", "false");
        req.Headers.Add("uploadToAlbum", "false");
        if (!string.IsNullOrEmpty(targetFolder)) req.Headers.Add("path", Uri.EscapeDataString(targetFolder));
        req.Headers.Add("last", "true");
        AddCommonHeaders(req);

        if (progress is not null && fi.Length > 0)
        {
            var buffer = new byte[256 * 1024];
            var ms = new MemoryStream();
            using (var src = OpenLocal())
            {
                long done = 0; int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await ms.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress.Report((done, fi.Length));
                }
            }
            ms.Position = 0;
            req.Content = new StreamContent(ms);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode || !body.Contains("\"code\":0"))
            throw new InvalidOperationException($"上传失败: {body}");
    }

    /// <summary>发送文件消息（手机「已接收」里出现）：addFileMessage → upload 到返回目录。</summary>
    public async Task<long> SendFileMessageAsync(string localFilePath, IProgress<(long done, long total)>? progress, CancellationToken ct = default)
    {
        var fi = new FileInfo(localFilePath);
        var add = await PostJsonAsync<AddFileMessageResult>("addFileMessage",
            new { fileName = fi.Name, fileSize = fi.Length }, ct);
        EnsureOk(add, "创建文件消息");
        await UploadFileAsync(localFilePath, add!.UploadFolder, add.FileName, progress, ct);
        return add.MsgId;
    }

    // ---------- 文件管理 ----------

    public async Task DeleteAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("deleteFile", new { type = "files", paths }, ct);
        EnsureOk(r, "删除");
    }

    public async Task<RenameResult> RenameAsync(string filePath, string newName, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<RenameResult>("rename", new { filePath, newName }, ct);
        EnsureOk(r, "重命名");
        return r!;
    }

    /// <summary>existsAction: 0=询问(冲突时服务端返回 -18) -1=跳过 1=替换 2=保留两者 3=停止</summary>
    public async Task<CopyMoveResult> CopyMoveAsync(string srcPath, string destFolderPath, int existsAction, bool move, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<CopyMoveResult>(move ? "moveFile" : "copyFile",
            new { srcFilePath = srcPath, destFolderPath, existsAction }, ct);
        EnsureOk(r, move ? "移动" : "复制");
        return r!;
    }

    // ---------- 消息 ----------

    public Task<MessageListResult?> GetMessageListAsync(CancellationToken ct = default)
        => GetJsonAsync<MessageListResult>("messageList", ct);

    public async Task DeleteMessageAsync(long id, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"deleteMessage?deleteAll=false&messageId={id}");
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteAllMessagesAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, "deleteMessage?deleteAll=true");
        AddCommonHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteMessagesAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var r = await PostJsonAsync<ApiResult>("deleteMessages", new { messageIds = ids }, ct);
        EnsureOk(r, "删除消息");
    }

    // ---------- WebSocket ----------

    /// <summary>
    /// 连接 ws://host:port/ws 并进入接收循环。
    /// 事件：新消息 / 更新 / 删除 / 清空 / 上传进度。
    /// </summary>
    public async Task RunWebSocketAsync(
        Action<MessageItem>? onNewMessage,
        Action<MessageItem>? onMessageUpdated,
        Action<long>? onMessageDeleted,
        Action? onMessagesCleared,
        Action<UploadProgressMsg>? onUploadProgress,
        Action<bool> onConnected,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                var wsUri = new UriBuilder(_baseUri) { Scheme = _baseUri.Scheme == "https" ? "wss" : "ws", Path = "/ws" }.Uri;
                await ws.ConnectAsync(wsUri, ct);
                _activeWs = ws;

                using var heartbeat = new CancellationTokenSource();
                var hbTask = Task.Run(async () =>
                {
                    var buf = Array.Empty<byte>();
                    while (!heartbeat.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        try { await ws.SendAsync(buf, WebSocketMessageType.Text, true, heartbeat.Token); }
                        catch { break; }
                        await Task.Delay(1000, heartbeat.Token);
                    }
                }, CancellationToken.None);
                onConnected(true);

                var buffer = new byte[256 * 1024];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                            break;
                        }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    if (ms.Length == 0) continue; // 心跳空串

                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    HandleWsMessage(json, onNewMessage, onMessageUpdated, onMessageDeleted, onMessagesCleared, onUploadProgress);
                }

                heartbeat.Cancel();
                _activeWs = null;
                onConnected(false);
            }
            catch (OperationCanceledException) { break; }
            catch { onConnected(false); }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(2000, ct); } catch { break; }
        }
    }

    /// <summary>通过活动 WebSocket 发送文本消息 {"text": ...}。</summary>
    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        var ws = _activeWs;
        if (ws is null || ws.State != WebSocketState.Open)
            throw new InvalidOperationException("WebSocket 未连接");
        var payload = JsonSerializer.Serialize(new { text }, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private static void HandleWsMessage(
        string json,
        Action<MessageItem>? onNew, Action<MessageItem>? onUpdated, Action<long>? onDeleted,
        Action? onCleared, Action<UploadProgressMsg>? onProgress)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
            {
                var type = typeEl.GetString();
                if (type == "loading_progress")
                {
                    onProgress?.Invoke(JsonSerializer.Deserialize<UploadProgressMsg>(json, JsonOpts) ?? new());
                    return;
                }
            }
            if (root.TryGetProperty("action", out var actionEl) && actionEl.ValueKind == JsonValueKind.String)
            {
                var action = actionEl.GetString();
                if (action == "delete" && root.TryGetProperty("messageId", out var idEl))
                { onDeleted?.Invoke(idEl.GetInt64()); return; }
                if (action == "clear") { onCleared?.Invoke(); return; }
                if (action == "update" && root.TryGetProperty("messageDTO", out var dtoEl))
                {
                    var m = JsonSerializer.Deserialize<MessageItem>(dtoEl.GetRawText(), JsonOpts);
                    if (m is not null) onUpdated?.Invoke(m);
                    return;
                }
            }
            // 其余对象 = 新消息
            var msg = JsonSerializer.Deserialize<MessageItem>(json, JsonOpts);
            if (msg is not null && (msg.Type == 0 || msg.Type == 1) && msg.Id > 0) onNew?.Invoke(msg);
        }
        catch
        {
            // 忽略无法解析的帧
        }
    }

    public void Dispose() => _http.Dispose();
}

public class UploadProgressMsg
{
    [System.Text.Json.Serialization.JsonPropertyName("type")] public string Type { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("fileName")] public string? FileName { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("progress")] public double? Progress { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("msgId")] public long? MsgId { get; set; }
}
