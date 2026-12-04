using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SerialTool.Features;

/// <summary>会话库中的一条已保存会话（串口 / TCP / UDP / 命名管道及显示选项）。</summary>
public sealed class SavedSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "未命名";
    /// <summary>可选分组文件夹（多层用 / 分隔）。空表示根。</summary>
    public string Folder { get; set; } = "";
    public SessionSettings Settings { get; set; } = new();
    public bool AutoConnect { get; set; }
    /// <summary>打开后的默认视图：Debug / Terminal / Hex。</summary>
    public string ViewMode { get; set; } = "Debug";

    public SavedSession Clone() => new()
    {
        Id = Id,
        Name = Name,
        Folder = Folder,
        Settings = Settings.Clone(),
        AutoConnect = AutoConnect,
        ViewMode = ViewMode,
    };

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString("N");
        Name = string.IsNullOrWhiteSpace(Name) ? "未命名" : Name.Trim();
        Folder = (Folder ?? "").Replace('\\', '/').Trim().Trim('/');
        Settings ??= new SessionSettings();
        Settings.Normalize();
        if (ViewMode is not ("Terminal" or "Hex" or "Debug")) ViewMode = "Debug";
    }
}

/// <summary>快捷按钮：发送文本/HEX 或运行脚本。</summary>
public sealed class QuickButton
{
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
    public bool IsHex { get; set; }
    /// <summary>空 = 发送 Content；非空 = 运行这段脚本（#lua 开头视为 Lua，否则 DSL）。</summary>
    public string Script { get; set; } = "";
    /// <summary>空 = 全局；否则仅该会话 Id。</summary>
    public string SessionId { get; set; } = "";

    public QuickButton Clone() => (QuickButton)MemberwiseClone();

    public void Normalize()
    {
        Name ??= "";
        Content ??= "";
        Script ??= "";
        SessionId ??= "";
    }
}

/// <summary>自定义快捷键：发送字符串或发送 Break。</summary>
public sealed class KeyMapItem
{
    public string Keys { get; set; } = ""; // 例如 Ctrl+Shift+B
    public string Action { get; set; } = "Send"; // Send / Break
    public string Content { get; set; } = "";
    public bool IsHex { get; set; }

    public KeyMapItem Clone() => (KeyMapItem)MemberwiseClone();

    public void Normalize()
    {
        Keys = (Keys ?? "").Trim();
        Action = string.Equals(Action, "Break", StringComparison.OrdinalIgnoreCase) ? "Break" : "Send";
        Content ??= "";
    }
}

public sealed class SessionLibrary
{
    public List<SavedSession> Sessions { get; set; } = new();
    public List<QuickButton> Buttons { get; set; } = new();
    public List<KeyMapItem> KeyMaps { get; set; } = new();
    public bool AutoConnectOnStartup { get; set; }
    public bool RestoreLastSessions { get; set; }
    public List<string> LastOpenSessionIds { get; set; } = new();

    public void Normalize()
    {
        Sessions ??= new();
        Sessions.RemoveAll(s => s == null);
        foreach (var s in Sessions) s.Normalize();
        Buttons ??= new();
        Buttons.RemoveAll(b => b == null);
        foreach (var b in Buttons) b.Normalize();
        KeyMaps ??= new();
        KeyMaps.RemoveAll(k => k == null);
        foreach (var k in KeyMaps) k.Normalize();
        LastOpenSessionIds ??= new();
        LastOpenSessionIds.RemoveAll(string.IsNullOrWhiteSpace);
    }

    public SessionLibrary Clone() => new()
    {
        Sessions = Sessions.Select(s => s.Clone()).ToList(),
        Buttons = Buttons.Select(b => b.Clone()).ToList(),
        KeyMaps = KeyMaps.Select(k => k.Clone()).ToList(),
        AutoConnectOnStartup = AutoConnectOnStartup,
        RestoreLastSessions = RestoreLastSessions,
        LastOpenSessionIds = LastOpenSessionIds.ToList(),
    };
}

public static class SessionLibraryStore
{
    public const string FileName = "session_library.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string PathIn(string dir) => Path.Combine(dir, FileName);

    public static SessionLibrary Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new SessionLibrary();
            var lib = JsonSerializer.Deserialize<SessionLibrary>(File.ReadAllText(path), Options) ?? new();
            lib.Normalize();
            return lib;
        }
        catch
        {
            return new SessionLibrary();
        }
    }

    public static void Save(string path, SessionLibrary lib)
    {
        lib.Normalize();
        string json = JsonSerializer.Serialize(lib, Options);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }

    /// <summary>解析快捷键文本，如 Ctrl+Shift+B、Ctrl+Break、Alt+F1。成功返回规范化大写形式。</summary>
    public static bool TryParseKeys(string text, out bool ctrl, out bool alt, out bool shift, out string key)
    {
        ctrl = alt = shift = false;
        key = "";
        var parts = (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        foreach (var raw in parts)
        {
            string p = raw.Trim();
            if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase)) ctrl = true;
            else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase)) alt = true;
            else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase)) shift = true;
            else if (p.Equals("Win", StringComparison.OrdinalIgnoreCase) || p.Equals("Windows", StringComparison.OrdinalIgnoreCase)) return false;
            else key = p;
        }
        if (string.IsNullOrEmpty(key)) return false;
        // 规范化
        if (key.Equals("Break", StringComparison.OrdinalIgnoreCase) || key.Equals("Cancel", StringComparison.OrdinalIgnoreCase)) key = "Break";
        else if (key.Length == 1) key = key.ToUpperInvariant();
        else key = char.ToUpperInvariant(key[0]) + key.Substring(1);
        string norm = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + key;
        return true;
    }

    public static string FormatKeys(bool ctrl, bool alt, bool shift, string key) =>
        (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + key;
}
