using System;
using System.IO;
using System.Text;

namespace SerialTool.Features;

/// <summary>日志路径模板：%Y %M %D %h %m %s 以及 %n（会话名）、%p（端口/连接名）。%% 表示百分号。</summary>
public static class LogTemplate
{
    public const string DefaultTemplate = "logs/%n_%Y%M%D.log";

    public static string Expand(string template, DateTime time, string? sessionName = null, string? portName = null)
    {
        template ??= DefaultTemplate;
        var sb = new StringBuilder();
        for (int i = 0; i < template.Length; i++)
        {
            if (template[i] == '%' && i + 1 < template.Length)
            {
                char c = template[++i];
                sb.Append(c switch
                {
                    'Y' => time.ToString("yyyy"),
                    'M' => time.ToString("MM"),
                    'D' => time.ToString("dd"),
                    'h' => time.ToString("HH"),
                    'm' => time.ToString("mm"),
                    's' => time.ToString("ss"),
                    'n' => Sanitize(sessionName ?? "session"),
                    'p' => Sanitize(portName ?? "port"),
                    '%' => "%",
                    _ => "%" + c,
                });
            }
            else sb.Append(template[i]);
        }
        string path = sb.ToString().Trim();
        if (path.Length == 0) path = Expand(DefaultTemplate, time, sessionName, portName);
        return path;
    }

    public static string Sanitize(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return "session";
        var chars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) sb.Append(Array.IndexOf(chars, c) >= 0 ? '_' : c);
        return sb.ToString();
    }

    /// <summary>相对路径基于 baseDir 展开；已是绝对路径则原样（已 Expand）。</summary>
    public static string Resolve(string expanded, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(expanded)) expanded = "serial.log";
        return Path.IsPathRooted(expanded) ? expanded : Path.Combine(baseDir, expanded);
    }
}

/// <summary>日志轮转策略：按大小和/或午夜切到新文件（模板按新时间展开）。</summary>
public sealed class LogRotation
{
    /// <summary>超过该字节数则轮转；0 = 不按大小轮转。单位字节。</summary>
    public long MaxBytes { get; set; }
    public bool RotateAtMidnight { get; set; }
    public DateTime OpenedAt { get; set; }
    public string CurrentPath { get; set; } = "";

    public static long ClampMaxMb(int mb) => mb <= 0 ? 0 : Math.Clamp(mb, 1, 100) * 1024L * 1024L;

    public bool ShouldRotate(DateTime now, long currentSize)
    {
        if (MaxBytes > 0 && currentSize >= MaxBytes) return true;
        if (RotateAtMidnight && OpenedAt.Date != now.Date) return true;
        return false;
    }
}
