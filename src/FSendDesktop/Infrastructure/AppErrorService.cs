using System.IO;
using System.Text;

#if WINDOWS
using Windows.ApplicationModel.DataTransfer;
#endif

namespace FSendDesktop.Infrastructure;

/// <summary>
/// 全局错误诊断与错误代码规范服务。
/// 统一错误代码格式：[ERR-{MODULE}-{HEX8}]，例如：[ERR-UI-802B000A]、[ERR-MEDIA-C00D36B4]。
/// </summary>
public static class AppErrorService
{
    public const string ModUI = "UI";
    public const string ModMedia = "MEDIA";
    public const string ModNet = "NET";
    public const string ModWs = "WS";
    public const string ModFile = "FILE";
    public const string ModSys = "SYS";

    public record ErrorReport(
        string ErrorCode,
        string Module,
        string Context,
        string Title,
        string RefinedMessage,
        string FullReport,
        DateTime Timestamp);

    /// <summary>
    /// 生成符合规范的全局错误代码 [ERR-{MODULE}-{HEX8}]
    /// </summary>
    public static string GenerateErrorCode(string module, Exception? ex, uint? fallbackCode = null)
    {
        string hex;
        if (fallbackCode.HasValue && fallbackCode.Value != 0)
        {
            hex = fallbackCode.Value.ToString("X8");
        }
        else if (ex is not null && ex.HResult != 0 && ex.HResult != -2147467259) // -2147467259 is generic E_FAIL (0x80004005)
        {
            hex = ((uint)ex.HResult).ToString("X8");
        }
        else if (ex is not null)
        {
            // 基于异常类型和关键信息的确定性哈希
            int hash = HashCode.Combine(module, ex.GetType().FullName, ex.Message);
            uint code = (uint)Math.Abs(hash);
            hex = $"80{(code & 0x00FFFFFF):X6}";
        }
        else
        {
            hex = "80000001";
        }

        return $"[ERR-{module.ToUpperInvariant()}-{hex}]";
    }

    /// <summary>
    /// 提炼给用户看的实质原因（去除底层冗长调用栈与无意义的英文错误提示，保留核心要素）
    /// </summary>
    public static string RefineErrorMessage(string module, Exception? ex, string? customMessage = null)
    {
        if (!string.IsNullOrWhiteSpace(customMessage))
        {
            return $"{customMessage.TrimEnd('。', '.', '!')}（详情已记入 app.log）";
        }

        if (ex is null)
        {
            return "发生未知错误。（详情已记入 app.log）";
        }

        var msg = ex.Message;
        string refined = module switch
        {
            ModMedia => msg.Contains("0x80040154", StringComparison.OrdinalIgnoreCase) || msg.Contains("codec", StringComparison.OrdinalIgnoreCase)
                ? "系统缺少该视频格式的原生解码器，请尝试使用外部播放器打开。"
                : "视频或音频流解析失败，请检查网络连接或格式兼容性。",
            ModNet => ex is HttpRequestException || ex is IOException || msg.Contains("refused", StringComparison.OrdinalIgnoreCase)
                ? "无法与设备建立网络通信，请确认手机已启动文件闪传且连接在同一局域网。"
                : $"网络请求异常：{msg}",
            ModWs => "WebSocket 实时连接中断，正在尝试后台重连。",
            ModFile => ex is UnauthorizedAccessException
                ? "访问被拒绝，请检查文件读写权限或是否被其他程序独占。"
                : ex is FileNotFoundException or DirectoryNotFoundException
                    ? "未找到指定的文件或目录。"
                    : $"文件操作遇到异常：{msg}",
            ModSys => $"系统交互遇到异常：{msg}",
            _ => string.IsNullOrWhiteSpace(msg) ? "操作执行失败。" : msg
        };

        refined = refined.TrimEnd('。', '.', '!') + "。（详情已记入 app.log）";
        return refined;
    }

    /// <summary>
    /// 构建完整的错误诊断报告（供「复制详情」以及 app.log 记录）
    /// </summary>
    public static ErrorReport CreateReport(
        string module,
        string context,
        Exception? ex,
        string? customMessage = null,
        uint? fallbackCode = null)
    {
        var now = DateTime.Now;
        var errCode = GenerateErrorCode(module, ex, fallbackCode);
        var title = $"出了点问题 {errCode}";
        var refinedMsg = RefineErrorMessage(module, ex, customMessage);

        var sb = new StringBuilder();
        sb.AppendLine("【文件闪传 错误诊断报告】");
        sb.AppendLine($"时间: {now:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"错误代码: {errCode}");
        sb.AppendLine($"模块/上下文: {module} / {context}");
        if (ex is not null)
        {
            sb.AppendLine($"异常类型: {ex.GetType().FullName}");
            sb.AppendLine($"HResult: 0x{ex.HResult:X8}");
            sb.AppendLine($"原始消息: {ex.Message}");
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine("调用栈:");
                sb.AppendLine(ex.StackTrace.Trim());
            }
            if (ex.InnerException is { } inner)
            {
                sb.AppendLine($"内部异常: {inner.GetType().FullName}: {inner.Message}");
                if (!string.IsNullOrWhiteSpace(inner.StackTrace))
                {
                    sb.AppendLine(inner.StackTrace.Trim());
                }
            }
        }
        else
        {
            sb.AppendLine($"描述: {customMessage ?? "未知错误"}");
        }

        var fullReport = sb.ToString();

        // 写入 app.log
        Log.Write($"{module}:{errCode}", fullReport);

        return new ErrorReport(errCode, module, context, title, refinedMsg, fullReport, now);
    }

    /// <summary>
    /// 将错误报告复制到系统剪贴板
    /// </summary>
    public static bool CopyReportToClipboard(ErrorReport report)
    {
#if WINDOWS
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(report.FullReport);
            Clipboard.SetContent(pkg);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("AppErrorService", "复制报告到剪贴板失败: " + ex.Message);
            return false;
        }
#else
        return true;
#endif
    }
}
