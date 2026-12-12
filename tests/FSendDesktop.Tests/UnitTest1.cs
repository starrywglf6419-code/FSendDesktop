using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Xunit;

namespace FSendDesktop.Tests;

public class CoreRobustnessTests
{
    [Fact]
    public async Task ProgressStreamContent_ReportsProgress_AndSerializesCorrectly()
    {
        var data = Encoding.UTF8.GetBytes(new string('A', 256 * 1024)); // 256KB
        using var srcStream = new MemoryStream(data);
        var progress = new DirectProgress();

        using var content = new ProgressStreamContent(srcStream, progress, bufferSize: 64 * 1024);
        using var destStream = new MemoryStream();

        await content.CopyToAsync(destStream);

        // Verify content transferred fully
        Assert.Equal(data.Length, destStream.Length);
        Assert.Equal(data, destStream.ToArray());

        Assert.NotEmpty(progress.Reports);
        var last = progress.Reports.Last();
        Assert.Equal(data.Length, last.done);
        Assert.Equal(data.Length, last.total);
    }

    [Fact]
    public async Task ProgressStreamContent_HandlesEmptyStream()
    {
        using var srcStream = new MemoryStream(Array.Empty<byte>());
        var progress = new DirectProgress();

        using var content = new ProgressStreamContent(srcStream, progress);
        using var destStream = new MemoryStream();

        await content.CopyToAsync(destStream);

        Assert.Equal(0, destStream.Length);
        Assert.Single(progress.Reports);
        Assert.Equal((0L, 0L), progress.Reports[0]);
    }

    [Fact]
    public void ProgressStreamContent_DisposesUnderlyingStream()
    {
        var testStream = new TrackedDisposableStream();
        var content = new ProgressStreamContent(testStream, null);
        Assert.False(testStream.IsDisposed);

        content.Dispose();
        Assert.True(testStream.IsDisposed);
    }

    [Fact]
    public async Task ProgressStreamContent_HandlesCancellationGracefully()
    {
        var data = new byte[1024 * 1024]; // 1MB
        using var srcStream = new MemoryStream(data);
        using var content = new ProgressStreamContent(srcStream, null, bufferSize: 1024);
        using var destStream = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // pre-cancelled

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await content.CopyToAsync(destStream, cts.Token);
        });
    }

    private class DirectProgress : IProgress<(long done, long total)>
    {
        public List<(long done, long total)> Reports { get; } = new();
        private readonly object _lock = new();
        public void Report((long done, long total) value)
        {
            lock (_lock) Reports.Add(value);
        }
    }

    private class TrackedDisposableStream : MemoryStream
    {
        public bool IsDisposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void TransferTask_InheritsObservableObject_AndNotifiesPropertyChanges()
    {
        var task = new TransferTask
        {
            Kind = "下载",
            Title = "test.zip",
            TotalBytes = 1000
        };

        Assert.IsAssignableFrom<ObservableObject>(task);
        Assert.IsAssignableFrom<INotifyPropertyChanged>(task);

        var changedProps = new HashSet<string>();
        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null) changedProps.Add(e.PropertyName);
        };

        task.UpdateProgress(doneBytes: 500, speedMBps: 2.5, state: TransferState.Running, detail: "chunk 1");

        Assert.Contains(nameof(TransferTask.DoneBytes), changedProps);
        Assert.Contains(nameof(TransferTask.SpeedMBps), changedProps);
        Assert.Contains(nameof(TransferTask.PercentText), changedProps);
        Assert.Contains(nameof(TransferTask.StateText), changedProps);
        Assert.Contains(nameof(TransferTask.StateShort), changedProps);
        Assert.Equal(50.0, task.PercentText);
        Assert.Equal("进行中", task.StateShort);
    }

    [Fact]
    public void TransferTask_IndeterminateState_And_LargeValues()
    {
        var task = new TransferTask
        {
            Kind = "上传",
            Title = "unknown_size.dat",
            TotalBytes = -1
        };

        Assert.True(task.IsIndeterminate);

        // Multi-gigabyte test (50 GB)
        long fiftyGb = 50L * 1024 * 1024 * 1024;
        var bigTask = new TransferTask
        {
            Kind = "下载",
            Title = "large_backup.tar",
            TotalBytes = fiftyGb
        };

        bigTask.UpdateProgress(fiftyGb / 2, 120.5, TransferState.Running);
        Assert.Equal(50.0, bigTask.PercentText);
        Assert.False(bigTask.IsIndeterminate);
    }

    [Fact]
    public void TransferTask_Completion_UpdatesStateAndMissingStatus()
    {
        var task = new TransferTask
        {
            Kind = "下载",
            Title = "nonexistent.mp4",
            TotalBytes = 2000
        };

        var changedProps = new HashSet<string>();
        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null) changedProps.Add(e.PropertyName);
        };

        task.TargetPath = Path.Combine(Path.GetTempPath(), "definitely_not_existing_" + Guid.NewGuid());
        task.State = TransferState.Done;

        Assert.True(task.FileMissing);
        Assert.Equal(0.45, task.TitleOpacity);
        Assert.Equal("文件已删除", task.StateShort);
        Assert.Contains(nameof(TransferTask.FileMissing), changedProps);
        Assert.Contains(nameof(TransferTask.TitleOpacity), changedProps);
    }

    [Fact]
    public void AlbumEntry_InheritsObservableObject_AndKindTextCalculations()
    {
        var album = new AlbumEntry
        {
            DisplayName = "Camera",
            IsFolder = false,
            IsSmartAlbum = false
        };

        Assert.IsAssignableFrom<ObservableObject>(album);
        Assert.IsAssignableFrom<INotifyPropertyChanged>(album);
        Assert.Equal("", album.KindText);

        album.IsSmartAlbum = true;
        Assert.Equal(" · 智能", album.KindText);

        album.IsSmartAlbum = false;
        album.IsFolder = true;
        Assert.Equal(" · 文件夹", album.KindText);
    }

    [Fact]
    public void FileIcons_IsImageAndIsMedia_HandlesBoundaryCases()
    {
        Assert.False(FileIcons.IsImage(null));
        Assert.False(FileIcons.IsImage(""));
        Assert.False(FileIcons.IsImage("   "));
        Assert.False(FileIcons.IsImage("foo.exe"));
        Assert.True(FileIcons.IsImage("photo.PNG"));
        Assert.True(FileIcons.IsImage("image.webp"));
        Assert.True(FileIcons.IsImage("scan.heic"));
        Assert.True(FileIcons.IsImage("complex.name.with.dots.jpg"));

        Assert.False(FileIcons.IsMedia(null));
        Assert.False(FileIcons.IsMedia(""));
        Assert.True(FileIcons.IsMedia("video.MP4"));
        Assert.True(FileIcons.IsMedia("movie.mkv"));
        Assert.True(FileIcons.IsMedia("audio.flac"));
        Assert.True(FileIcons.IsMedia("song.mp3"));
        Assert.True(FileIcons.IsMedia("pic.jpg"));
        Assert.False(FileIcons.IsMedia("doc.pdf"));
        Assert.False(FileIcons.IsMedia("archive.tar.gz"));
    }

    [Fact]
    public void DelegateCommand_ExecutesAndHandlesCanExecute()
    {
        bool executed = false;
        var cmd = new DelegateCommand(_ => executed = true, _ => true);

        Assert.True(cmd.CanExecute(null));
        cmd.Execute(null);
        Assert.True(executed);

        // CanExecuteChanged add/remove must not throw
        EventHandler handler = (_, _) => { };
        cmd.CanExecuteChanged += handler;
        cmd.CanExecuteChanged -= handler;
    }

    [Fact]
    public void UrlGuard_ValidatesDeviceAndInternetUrls()
    {
        // Allowed LAN
        Assert.True(UrlGuard.IsAllowedDeviceUrl("http://192.168.1.100:2333", out _));
        Assert.True(UrlGuard.IsAllowedDeviceUrl("http://10.0.0.5:2333", out _));
        Assert.True(UrlGuard.IsAllowedDeviceUrl("http://172.20.10.2:2333", out _));

        // Blocked loopback / metadata
        Assert.False(UrlGuard.IsAllowedDeviceUrl("http://localhost:2333", out _));
        Assert.False(UrlGuard.IsAllowedDeviceUrl("http://127.0.0.1:2333", out _));
        Assert.False(UrlGuard.IsAllowedDeviceUrl("http://169.254.169.254:2333", out _));

        // Invalid scheme / null
        Assert.False(UrlGuard.IsAllowedDeviceUrl("ftp://192.168.1.100", out _));
        Assert.False(UrlGuard.IsAllowedDeviceUrl(null, out _));
    }

    [Fact]
    public async Task FSendClient_Disposal_ThrowsObjectDisposedException_AndIsIdempotent()
    {
        var client = new FSendClient("http://192.168.1.100:2333");
        client.Dispose();
        // Multiple calls to Dispose must not throw
        client.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await client.SendTextAsync("hello");
        });
    }

    [Fact]
    public void Format_FormatSize_HandlesAllUnitsAndBoundaries()
    {
        Assert.Equal("0 B", Format.FormatSize(0));
        Assert.Equal("0 B", Format.FormatSize(-100));
        Assert.Equal("500 B", Format.FormatSize(500));
        Assert.Equal("1023 B", Format.FormatSize(1023));
        Assert.Equal("1 KB", Format.FormatSize(1024));
        Assert.Equal("1.5 KB", Format.FormatSize(1536));
        Assert.Equal("1 MB", Format.FormatSize(1024 * 1024));
        Assert.Equal("2.5 GB", Format.FormatSize((long)(2.5 * 1024 * 1024 * 1024)));
        Assert.Equal("1 TB", Format.FormatSize(1024L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void TransferTask_HandlesCancelledAndFailedStates()
    {
        var task = new TransferTask
        {
            Kind = "上传",
            Title = "error_test.log",
            TotalBytes = 1000
        };

        task.State = TransferState.Cancelled;
        Assert.Equal("已取消", task.StateText);
        Assert.Equal("已取消", task.StateShort);

        task.Error = "网络断开";
        task.State = TransferState.Failed;
        Assert.Equal("失败：网络断开", task.StateText);
        Assert.Equal("失败", task.StateShort);
    }

    [Fact]
    public void AppErrorService_GenerateErrorCode_FollowsStandardFormat()
    {
        var exWithHr = new System.Runtime.InteropServices.COMException("Test COM error", unchecked((int)0x802B000A));
        var code = AppErrorService.GenerateErrorCode(AppErrorService.ModUI, exWithHr);
        Assert.Equal("[ERR-UI-802B000A]", code);

        var exGeneric = new InvalidOperationException("Simple error");
        var genCode = AppErrorService.GenerateErrorCode(AppErrorService.ModNet, exGeneric);
        Assert.Matches(@"^\[ERR-NET-[0-9A-F]{8}\]$", genCode);

        var fallbackCode = AppErrorService.GenerateErrorCode(AppErrorService.ModMedia, null, 0xC00D36B4);
        Assert.Equal("[ERR-MEDIA-C00D36B4]", fallbackCode);
    }

    [Fact]
    public void AppErrorService_RefineErrorMessage_ProducesRefinedTextWithAppLogPrompt()
    {
        var ex = new HttpRequestException("Connection refused");
        var refined = AppErrorService.RefineErrorMessage(AppErrorService.ModNet, ex);
        Assert.Contains("（详情已记入 app.log）", refined);
        Assert.DoesNotContain("at ", refined); // no raw stack trace in banner body

        var customRefined = AppErrorService.RefineErrorMessage(AppErrorService.ModMedia, null, "视频解码失败");
        Assert.Equal("视频解码失败（详情已记入 app.log）", customRefined);
    }

    [Fact]
    public void AppErrorService_CreateReport_GeneratesCompleteDiagnosticReport()
    {
        var ex = new Exception("Root error message");
        var report = AppErrorService.CreateReport(AppErrorService.ModFile, "测试上下文", ex, fallbackCode: 0x80070005);

        Assert.Equal("[ERR-FILE-80070005]", report.ErrorCode);
        Assert.Equal("出了点问题 [ERR-FILE-80070005]", report.Title);
        Assert.Contains("（详情已记入 app.log）", report.RefinedMessage);

        Assert.Contains("【文件闪传 错误诊断报告】", report.FullReport);
        Assert.Contains("[ERR-FILE-80070005]", report.FullReport);
        Assert.Contains("FILE / 测试上下文", report.FullReport);
        Assert.Contains("Root error message", report.FullReport);
    }

    [Fact]
    public void AppSettings_IsSameDevice_HandlesDeviceIdUrlAndNameAcrossIpChanges()
    {
        // Same DeviceId across different IPs -> same device
        Assert.True(AppSettings.IsSameDevice(
            "android-123", "Xiaomi 14", "http://10.149.5.10:2333",
            "android-123", "Xiaomi 14", "http://10.149.6.250:2333"));

        // Different DeviceId even with same name -> different devices
        Assert.False(AppSettings.IsSameDevice(
            "android-123", "Xiaomi 14", "http://10.149.5.10:2333",
            "android-999", "Xiaomi 14", "http://10.149.6.250:2333"));

        // LAN scan (no DeviceId) vs Cloud/Favorite (has DeviceId) with same Name -> same device
        Assert.True(AppSettings.IsSameDevice(
            "android-123", "Xiaomi 14", "http://10.149.5.10:2333",
            null, "Xiaomi 14", "http://10.149.6.250:2333"));

        // URL-like names should not match across different IPs
        Assert.False(AppSettings.IsSameDevice(
            null, "http://10.149.5.10:2333", "http://10.149.5.10:2333",
            null, "http://10.149.6.250:2333", "http://10.149.6.250:2333"));
    }

    [Fact]
    public void LogSink_WriteAndReadRecentLines_FormatsTimestampThreadAndRespectsLimit()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FSendLogTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sink = new LogSink(dir, maxFileBytes: 1024 * 1024, maxFiles: 5);
            for (int i = 1; i <= 10; i++)
                sink.Write("TestTag", $"line-{i}");

            var recent = sink.ReadRecentLines(4);
            var lines = recent.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal(4, lines.Length);
            Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\] \[T\d+\] TestTag: line-7$", lines[0]);
            Assert.EndsWith("TestTag: line-10", lines[3]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LogSink_RotatesWhenExceedingMaxBytes_AndEnforcesMaxFileCount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FSendLogRotate_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sink = new LogSink(dir, maxFileBytes: 1024, maxFiles: 5);
            var payload = new string('X', 300);

            for (int round = 0; round < 10; round++)
            {
                for (int i = 0; i < 5; i++)
                    sink.Write("Rotate", $"r{round}-i{i}-{payload}");
                sink.Flush(TimeSpan.FromSeconds(2));
            }

            var logFiles = Directory.GetFiles(dir, "*.log");
            Assert.InRange(logFiles.Length, 2, 5);
            Assert.True(File.Exists(sink.CurrentLogPath));
            Assert.Contains(logFiles, f => Path.GetFileName(f).StartsWith("app-", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LogSink_ClearLogs_DeletesAllLogFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FSendLogClear_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sink = new LogSink(dir, maxFileBytes: 1024, maxFiles: 5);
            sink.Write("Clear", "hello");
            sink.Flush(TimeSpan.FromSeconds(2));
            Assert.NotEmpty(Directory.GetFiles(dir, "*.log"));

            sink.ClearLogs();
            Assert.Empty(Directory.GetFiles(dir, "*.log"));
            Assert.Equal(string.Empty, sink.ReadRecentLines(50));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Log_DefaultProperties_PointToLocalAppDataLogs()
    {
        Assert.EndsWith(Path.Combine("FSendDesktop", "logs"), Log.LogDirectory);
        Assert.Equal(Path.Combine(Log.LogDirectory, "app.log"), Log.CurrentLogPath);
    }
}
