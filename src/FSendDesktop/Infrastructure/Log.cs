using System.IO;
using System.Text;
using System.Threading.Channels;

namespace FSendDesktop.Infrastructure;

/// <summary>异步非阻塞文件日志（支持按大小轮转与保留策略）。</summary>
public static class Log
{
    public const long DefaultMaxFileBytes = 5L * 1024 * 1024; // 5 MB
    public const int DefaultMaxFiles = 5;

    private static readonly string DefaultLogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSendDesktop",
        "logs");

    private static readonly LogSink _default = new(DefaultLogDirectory, DefaultMaxFileBytes, DefaultMaxFiles);

    static Log()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _default.Flush(TimeSpan.FromSeconds(2));
    }

    public static string LogDirectory => _default.LogDirectory;
    public static string CurrentLogPath => _default.CurrentLogPath;

    public static void Write(string tag, string message) => _default.Write(tag, message);

    public static void Error(string tag, string message, Exception? ex = null)
    {
        var full = ex is null
            ? $"[ERROR] {message}"
            : string.IsNullOrEmpty(message)
                ? $"[ERROR] {ex}"
                : $"[ERROR] {message} | {ex}";
        _default.Write(tag, full);
    }

    public static string ReadRecentLines(int maxLines = 200) => _default.ReadRecentLines(maxLines);

    public static void ClearLogs() => _default.ClearLogs();

    public static void Flush(TimeSpan? timeout = null) => _default.Flush(timeout ?? TimeSpan.FromSeconds(2));
}

internal sealed class LogSink : IDisposable
{
    private readonly record struct LogCommand(string? Line, TaskCompletionSource? FlushTcs, TaskCompletionSource? ClearTcs);

    private readonly long _maxFileBytes;
    private readonly int _maxFiles;
    private readonly Channel<LogCommand> _channel;
    private readonly Task _consumerTask;
    private bool _disposed;

    public string LogDirectory { get; }
    public string CurrentLogPath { get; }

    public LogSink(string logDirectory, long maxFileBytes = Log.DefaultMaxFileBytes, int maxFiles = Log.DefaultMaxFiles)
    {
        LogDirectory = logDirectory;
        CurrentLogPath = Path.Combine(logDirectory, "app.log");
        _maxFileBytes = Math.Max(1024, maxFileBytes);
        _maxFiles = Math.Max(1, maxFiles);

        _channel = Channel.CreateBounded<LogCommand>(new BoundedChannelOptions(16384)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        });

        _consumerTask = Task.Run(ConsumeLoopAsync);
    }

    public void Write(string tag, string message)
    {
        if (_disposed) return;
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [T{Environment.CurrentManagedThreadId}] {tag}: {message}";
            _channel.Writer.TryWrite(new LogCommand(line, null, null));
        }
        catch
        {
            // 日志写入绝不抛出异常影响业务线程
        }
    }

    public void Flush(TimeSpan timeout)
    {
        if (_disposed) return;
        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_channel.Writer.TryWrite(new LogCommand(null, tcs, null)))
            {
                tcs.Task.Wait(timeout);
            }
        }
        catch { }
    }

    public void ClearLogs()
    {
        if (_disposed) return;
        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_channel.Writer.TryWrite(new LogCommand(null, null, tcs)))
            {
                tcs.Task.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch { }
    }

    public string ReadRecentLines(int maxLines = 200)
    {
        if (maxLines <= 0) return string.Empty;
        Flush(TimeSpan.FromMilliseconds(500));

        try
        {
            if (!Directory.Exists(LogDirectory)) return string.Empty;

            var filesToRead = new List<string>();
            if (File.Exists(CurrentLogPath))
                filesToRead.Add(CurrentLogPath);

            var archives = Directory.EnumerateFiles(LogDirectory, "app-*.log")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase);
            filesToRead.AddRange(archives);

            // 从最新文件往旧文件收集，直到凑够 maxLines 行
            var chunks = new List<List<string>>();
            int remaining = maxLines;
            foreach (var file in filesToRead)
            {
                if (remaining <= 0) break;
                var lines = ReadAllLinesShared(file);
                if (lines.Count == 0) continue;

                if (lines.Count > remaining)
                {
                    chunks.Add(lines.GetRange(lines.Count - remaining, remaining));
                    remaining = 0;
                }
                else
                {
                    chunks.Add(lines);
                    remaining -= lines.Count;
                }
            }

            if (chunks.Count == 0) return string.Empty;

            // chunks[0] 是最新文件，逆序拼接恢复正序时间线
            var result = new List<string>(maxLines);
            for (int i = chunks.Count - 1; i >= 0; i--)
                result.AddRange(chunks[i]);

            return string.Join(Environment.NewLine, result);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static List<string> ReadAllLinesShared(string path)
    {
        var list = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
                list.Add(line);
        }
        catch { }
        return list;
    }

    private async Task ConsumeLoopAsync()
    {
        var batch = new StringBuilder(4096);
        var reader = _channel.Reader;

        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                TaskCompletionSource? flushTcs = null;

                while (reader.TryRead(out var cmd))
                {
                    if (cmd.Line is not null)
                    {
                        batch.AppendLine(cmd.Line);
                    }

                    if (cmd.ClearTcs is not null)
                    {
                        // 先丢弃当前批次，执行清空后再通知等待者
                        batch.Clear();
                        DeleteAllLogFiles();
                        cmd.ClearTcs.TrySetResult();
                        continue;
                    }

                    if (cmd.FlushTcs is not null)
                    {
                        flushTcs = cmd.FlushTcs;
                        break;
                    }

                    if (batch.Length >= 64 * 1024)
                        break;
                }

                if (batch.Length > 0)
                {
                    WriteBatchToDisk(batch.ToString());
                }

                flushTcs?.TrySetResult();
            }
        }
        catch
        {
            // 后台消费线程兜底保护
        }
    }

    private void WriteBatchToDisk(string text)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            RotateIfNeeded();
            File.AppendAllText(CurrentLogPath, text, Encoding.UTF8);
        }
        catch { }
    }

    private void RotateIfNeeded()
    {
        try
        {
            var fi = new FileInfo(CurrentLogPath);
            if (!fi.Exists || fi.Length < _maxFileBytes) return;

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var archivePath = Path.Combine(LogDirectory, $"app-{stamp}.log");
            int suffix = 1;
            while (File.Exists(archivePath))
            {
                archivePath = Path.Combine(LogDirectory, $"app-{stamp}-{suffix++}.log");
            }

            File.Move(CurrentLogPath, archivePath);
            EnforceRetention();
        }
        catch { }
    }

    private void EnforceRetention()
    {
        try
        {
            int maxArchives = Math.Max(0, _maxFiles - 1);
            var archives = Directory.EnumerateFiles(LogDirectory, "app-*.log")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Skip(maxArchives)
                .ToList();

            foreach (var old in archives)
            {
                try { File.Delete(old); } catch { }
            }
        }
        catch { }
    }

    private void DeleteAllLogFiles()
    {
        try
        {
            if (!Directory.Exists(LogDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "*.log"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Flush(TimeSpan.FromSeconds(1));
        _disposed = true;
        _channel.Writer.TryComplete();
        try { _consumerTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }
}
