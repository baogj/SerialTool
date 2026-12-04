using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SerialTool.Features;

/// <summary>把用户发送（以及可选的接收等待点）记录成可回放的 DSL 或 Lua 脚本。</summary>
public sealed class ScriptRecorder
{
    public bool Running { get; private set; }
    public bool CaptureWaits { get; set; }
    public string Language { get; set; } = "DSL"; // DSL / Lua
    public int WaitTimeoutMs { get; set; } = 3000;

    private readonly List<Step> _steps = new();
    private readonly StringBuilder _rx = new();
    private DateTime _lastSend;
    private bool _awaiting;

    private sealed class Step
    {
        public string Kind = ""; // send / sendhex / wait / delay
        public string Text = "";
        public int Ms;
    }

    public void Start(string language, bool captureWaits)
    {
        Language = string.Equals(language, "Lua", StringComparison.OrdinalIgnoreCase) ? "Lua" : "DSL";
        CaptureWaits = captureWaits;
        _steps.Clear();
        _rx.Clear();
        _awaiting = false;
        Running = true;
        _lastSend = DateTime.UtcNow;
    }

    public void Stop() => Running = false;

    /// <summary>用户发送了一帧（已经是最终字节）。display 为发送区原文，hex 表示按 HEX 发送。</summary>
    public void OnSend(string display, bool hex, DateTime now)
    {
        if (!Running) return;
        FlushWait();
        int gap = (int)(now - _lastSend).TotalMilliseconds;
        if (_steps.Count > 0 && gap >= 200) _steps.Add(new Step { Kind = "delay", Ms = Math.Min(gap, 60_000) });
        _lastSend = now;
        _steps.Add(new Step { Kind = hex ? "sendhex" : "send", Text = display ?? "" });
        if (CaptureWaits) { _rx.Clear(); _awaiting = true; }
    }

    public void OnRx(string text)
    {
        if (!Running || !CaptureWaits || !_awaiting) return;
        _rx.Append(text);
        if (_rx.Length > 8_000) _rx.Remove(0, _rx.Length - 4_000);
    }

    /// <summary>结束并生成脚本文本。调用后停止录制。</summary>
    public string Finish()
    {
        FlushWait();
        Running = false;
        return Language == "Lua" ? ToLua() : ToDsl();
    }

    private void FlushWait()
    {
        if (!_awaiting) return;
        _awaiting = false;
        string prompt = PickPrompt(_rx.ToString());
        if (!string.IsNullOrEmpty(prompt))
            _steps.Add(new Step { Kind = "wait", Text = prompt, Ms = WaitTimeoutMs });
        _rx.Clear();
    }

    /// <summary>取最近一行里较像提示符或短回显的片段（去掉首尾空白，最长 40 字符）。</summary>
    public static string PickPrompt(string rx)
    {
        if (string.IsNullOrEmpty(rx)) return "";
        var lines = rx.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string t = lines[i].Trim();
            if (t.Length == 0) continue;
            if (t.Length > 40) t = t.Substring(t.Length - 40);
            return t;
        }
        return "";
    }

    public static string EscapeDsl(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    public static string EscapeLua(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");

    private string ToDsl()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 由脚本录制器生成");
        foreach (var st in _steps)
        {
            switch (st.Kind)
            {
                case "delay": sb.Append("SLEEP ").Append(st.Ms).AppendLine(); break;
                case "sendhex": sb.Append("SENDHEX ").Append(st.Text).AppendLine(); break;
                case "send": sb.Append("SEND \"").Append(EscapeDsl(st.Text)).AppendLine("\""); break;
                case "wait": sb.Append("WAITFOR \"").Append(EscapeDsl(st.Text)).Append("\" ").Append(st.Ms).AppendLine(); break;
            }
        }
        return sb.ToString();
    }

    private string ToLua()
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- 由脚本录制器生成");
        foreach (var st in _steps)
        {
            switch (st.Kind)
            {
                case "delay": sb.Append("sleep(").Append(st.Ms).AppendLine(")"); break;
                case "sendhex": sb.Append("sendhex(\"").Append(EscapeLua(st.Text)).AppendLine("\")"); break;
                case "send": sb.Append("send(\"").Append(EscapeLua(st.Text)).AppendLine("\")"); break;
                case "wait": sb.Append("waitfor(\"").Append(EscapeLua(st.Text)).Append("\", ").Append(st.Ms).AppendLine(")"); break;
            }
        }
        return sb.ToString();
    }
}
