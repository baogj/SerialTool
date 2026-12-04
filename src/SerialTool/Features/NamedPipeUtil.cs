using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace SerialTool.Features;

/// <summary>Windows 命名管道路径规范化：接受短名（myvm）或 \\.\pipe\myvm / \\?\pipe\myvm。</summary>
public static class NamedPipeUtil
{
    public static string NormalizeName(string? path)
    {
        path = (path ?? "").Trim();
        if (path.Length == 0) return "";
        // 统一斜杠
        path = path.Replace('/', '\\');
        foreach (var prefix in new[] { @"\\.\pipe\", @"\\?\pipe\", @"\pipe\", @"pipe\" })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return path.Substring(prefix.Length).TrimStart('\\');
        }
        // 误写成 .\pipe\name 或 //./pipe/name 已在上面处理；再剥一层开头的 \\
        if (path.StartsWith(@"\\"))
        {
            // \\server\pipe\name（远程管道）保留原样，但本工具只做本地：取最后一段
            int i = path.LastIndexOf('\\');
            return i >= 0 ? path.Substring(i + 1) : path;
        }
        return path;
    }

    public static bool IsValidName(string name) =>
        name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOf('\\') < 0 && name.IndexOf('/') < 0;

    public static string DisplayName(string name) => string.IsNullOrEmpty(name) ? "" : @"\\.\pipe\" + name;
}

#if WINDOWS || NET6_0_OR_GREATER
// NamedPipe connection lives in Connections/NamedPipeConnection.cs
#endif
