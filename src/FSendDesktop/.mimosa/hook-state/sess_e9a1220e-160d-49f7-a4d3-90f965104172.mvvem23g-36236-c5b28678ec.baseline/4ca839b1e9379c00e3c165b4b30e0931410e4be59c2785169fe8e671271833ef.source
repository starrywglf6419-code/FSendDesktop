using System.IO;

namespace FSendDesktop.Infrastructure;

/// <summary>极简文件日志（诊断用）。</summary>
public static class Log
{
    private static readonly object _gate = new();
    private static readonly string _path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSendDesktop", "app.log");

    public static void Write(string tag, string message)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, $"[{DateTime.Now:HH:mm:ss.fff}] {tag}: {message}\n");
            }
        }
        catch { }
    }
}
