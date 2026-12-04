using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SerialTool.Features;

namespace SerialTool;

public partial class SessionManagerWindow : Window
{
    public sealed class SessionRow
    {
        public SavedSession Session { get; init; } = new();
        public string Name { get => Session.Name; set => Session.Name = value; }
        public string Folder { get => Session.Folder; set => Session.Folder = value; }
        public string Kind => DescribeKind(Session.Settings);
        public string Detail => DescribeDetail(Session.Settings);
        public string ViewMode => Session.ViewMode switch { "Terminal" => "终端", "Hex" => "HEX", _ => "调试" };
        public bool AutoConnect { get => Session.AutoConnect; set => Session.AutoConnect = value; }
    }

    public sealed class ButtonRow
    {
        public QuickButton Button { get; init; } = new();
        public string Title => string.IsNullOrWhiteSpace(Button.SessionId)
            ? $"{Button.Name}（全局）"
            : $"{Button.Name}（会话）";
    }

    public sealed class KeyRow
    {
        public KeyMapItem Item { get; init; } = new();
        public string Title => $"{Item.Keys}  →  {(Item.Action == "Break" ? "发送 Break" : (Item.IsHex ? "HEX " : "") + Trim(Item.Content, 24))}";
    }

    private readonly SessionLibrary _lib;
    private readonly Func<SessionSettings> _snapshot;
    private readonly Action<SavedSession> _connect;
    private readonly ObservableCollection<SessionRow> _sessions = new();
    private readonly ObservableCollection<ButtonRow> _buttons = new();
    private readonly ObservableCollection<KeyRow> _keys = new();

    public SessionLibrary Library => _lib;

    public SessionManagerWindow(SessionLibrary lib, Func<SessionSettings> snapshot, Action<SavedSession> connect)
    {
        InitializeComponent();
        _lib = lib;
        _snapshot = snapshot;
        _connect = connect;
        AutoConnectChk.IsChecked = lib.AutoConnectOnStartup;
        RestoreChk.IsChecked = lib.RestoreLastSessions;
        SessionList.ItemsSource = _sessions;
        ButtonList.ItemsSource = _buttons;
        KeyList.ItemsSource = _keys;
        SessionList.MouseDoubleClick += (_, _) => Connect_Click(this, new RoutedEventArgs());
        Reload();
    }

    public void Reload()
    {
        _lib.Normalize();
        _sessions.Clear();
        foreach (var s in _lib.Sessions.OrderBy(x => x.Folder).ThenBy(x => x.Name))
            _sessions.Add(new SessionRow { Session = s });
        _buttons.Clear();
        foreach (var b in _lib.Buttons) _buttons.Add(new ButtonRow { Button = b });
        _keys.Clear();
        foreach (var k in _lib.KeyMaps) _keys.Add(new KeyRow { Item = k });
    }

    public void CollectFlags()
    {
        _lib.AutoConnectOnStartup = AutoConnectChk.IsChecked == true;
        _lib.RestoreLastSessions = RestoreChk.IsChecked == true;
    }

    private SavedSession? Selected() => (SessionList.SelectedItem as SessionRow)?.Session;

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        var s = Selected();
        if (s == null) { MessageBox.Show(this, "请先选择一个会话。", "会话库"); return; }
        CollectFlags();
        _connect(s);
    }

    private void SaveCurrent_Click(object sender, RoutedEventArgs e)
    {
        var snap = _snapshot();
        string name = Prompt("保存当前连接为会话", "名称：", string.IsNullOrWhiteSpace(snap.Name) ? "未命名" : snap.Name);
        if (name == null) return;
        string folder = Prompt("文件夹（可留空）", "文件夹：", "") ?? "";
        var cur = Selected();
        if (cur != null && MessageBox.Show(this, "是否覆盖当前选中的会话？选“否”将新增一条。", "保存会话",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            cur.Name = name; cur.Folder = folder; cur.Settings = snap.Clone(); cur.Settings.Name = name;
        }
        else
        {
            var ss = new SavedSession { Name = name, Folder = folder, Settings = snap.Clone(), ViewMode = "Debug" };
            ss.Settings.Name = name;
            _lib.Sessions.Add(ss);
        }
        Reload();
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        var s = Selected();
        if (s == null) return;
        string? name = Prompt("重命名会话", "名称：", s.Name);
        if (name == null) return;
        string? folder = Prompt("文件夹（可留空）", "文件夹：", s.Folder);
        if (folder == null) return;
        s.Name = name; s.Folder = folder; s.Settings.Name = name;
        Reload();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var s = Selected();
        if (s == null) return;
        if (MessageBox.Show(this, $"确定删除「{s.Name}」？", "删除会话", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        _lib.Sessions.Remove(s);
        Reload();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "会话库 JSON|*.json", FileName = "session_library.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            CollectFlags();
            SessionLibraryStore.Save(dlg.FileName, _lib);
            HintText.Text = "已导出：" + dlg.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "导出失败"); }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "会话库 JSON|*.json|所有文件|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var incoming = SessionLibraryStore.Load(dlg.FileName);
            if (incoming.Sessions.Count == 0 && incoming.Buttons.Count == 0 && incoming.KeyMaps.Count == 0)
            {
                MessageBox.Show(this, "文件中没有会话或按钮。", "导入");
                return;
            }
            var r = MessageBox.Show(this, "“是”=合并到当前库，“否”=用文件替换当前库。", "导入会话库",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.No)
            {
                _lib.Sessions.Clear(); _lib.Buttons.Clear(); _lib.KeyMaps.Clear();
                _lib.AutoConnectOnStartup = incoming.AutoConnectOnStartup;
                _lib.RestoreLastSessions = incoming.RestoreLastSessions;
            }
            foreach (var s in incoming.Sessions) _lib.Sessions.Add(s);
            foreach (var b in incoming.Buttons) _lib.Buttons.Add(b);
            foreach (var k in incoming.KeyMaps) _lib.KeyMaps.Add(k);
            _lib.Normalize();
            AutoConnectChk.IsChecked = _lib.AutoConnectOnStartup;
            RestoreChk.IsChecked = _lib.RestoreLastSessions;
            Reload();
            HintText.Text = "已导入：" + dlg.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "导入失败"); }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var b = EditQuickButton(new QuickButton { Name = "按钮", Content = "" });
        if (b == null) return;
        _lib.Buttons.Add(b);
        Reload();
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (ButtonList.SelectedItem is not ButtonRow row) return;
        var b = EditQuickButton(row.Button.Clone());
        if (b == null) return;
        int i = _lib.Buttons.IndexOf(row.Button);
        if (i >= 0) _lib.Buttons[i] = b;
        Reload();
    }

    private void DelButton_Click(object sender, RoutedEventArgs e)
    {
        if (ButtonList.SelectedItem is not ButtonRow row) return;
        _lib.Buttons.Remove(row.Button);
        Reload();
    }

    private void AddKey_Click(object sender, RoutedEventArgs e)
    {
        var k = EditKey(new KeyMapItem { Keys = "Ctrl+Shift+B", Action = "Break" });
        if (k == null) return;
        _lib.KeyMaps.Add(k);
        Reload();
    }

    private void EditKey_Click(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is not KeyRow row) return;
        var k = EditKey(row.Item.Clone());
        if (k == null) return;
        int i = _lib.KeyMaps.IndexOf(row.Item);
        if (i >= 0) _lib.KeyMaps[i] = k;
        Reload();
    }

    private void DelKey_Click(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is not KeyRow row) return;
        _lib.KeyMaps.Remove(row.Item);
        Reload();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CollectFlags();
        DialogResult = true;
        Close();
    }

    private QuickButton? EditQuickButton(QuickButton b)
    {
        string? name = Prompt("快捷按钮", "名称：", b.Name);
        if (name == null) return null;
        string? content = Prompt("发送内容（文本或 HEX）", "内容：", b.Content);
        if (content == null) return null;
        bool hex = MessageBox.Show(this, "是否按 HEX 发送？（否 = 文本）", "快捷按钮", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        string? script = Prompt("若填写脚本则点击时运行脚本（可留空）", "脚本：", b.Script ?? "");
        if (script == null) return null;
        string sid = "";
        var sel = Selected();
        if (sel != null && MessageBox.Show(this, "绑定到当前选中的会话？（否 = 全局按钮）", "快捷按钮",
                MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            sid = sel.Id;
        b.Name = name; b.Content = content; b.IsHex = hex; b.Script = script; b.SessionId = sid;
        b.Normalize();
        return b;
    }

    private KeyMapItem? EditKey(KeyMapItem k)
    {
        string? keys = Prompt("快捷键（如 Ctrl+Shift+B、Ctrl+Break）", "组合：", k.Keys);
        if (keys == null) return null;
        if (!SessionLibraryStore.TryParseKeys(keys, out _, out _, out _, out _))
        {
            MessageBox.Show(this, "无法解析该快捷键。请使用 Ctrl/Alt/Shift + 键名。", "快捷键");
            return null;
        }
        bool brk = MessageBox.Show(this, "动作为发送 Break？（否 = 发送字符串）", "快捷键", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        string content = "";
        bool hex = false;
        if (!brk)
        {
            var c = Prompt("要发送的内容", "内容：", k.Content);
            if (c == null) return null;
            content = c;
            hex = MessageBox.Show(this, "是否按 HEX 发送？", "快捷键", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        }
        k.Keys = keys; k.Action = brk ? "Break" : "Send"; k.Content = content; k.IsHex = hex;
        k.Normalize();
        return k;
    }

    private string? Prompt(string title, string label, string value)
    {
        var w = new Window
        {
            Title = title, Width = 420, Height = 160, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, ResizeMode = ResizeMode.NoResize,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily, FontSize = FontSize,
        };
        var pan = new StackPanel { Margin = new Thickness(16) };
        pan.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        var box = new TextBox { Text = value, Margin = new Thickness(0, 0, 0, 12) };
        pan.Children.Add(box);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确定", Width = 80, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", Width = 80, IsCancel = true };
        string? result = null;
        ok.Click += (_, _) => { result = box.Text; w.DialogResult = true; w.Close(); };
        cancel.Click += (_, _) => { w.DialogResult = false; w.Close(); };
        row.Children.Add(ok); row.Children.Add(cancel);
        pan.Children.Add(row);
        w.Content = pan;
        box.SelectAll();
        box.Focus();
        return w.ShowDialog() == true ? result : null;
    }

    public static string DescribeKind(SessionSettings s) => s.ConnType switch
    {
        "TcpClient" => "TCP 客户端",
        "TcpServer" => "TCP 服务器",
        "Udp" => "UDP",
        "NamedPipe" => "命名管道",
        _ => "串口",
    };

    public static string DescribeDetail(SessionSettings s) => s.ConnType switch
    {
        "TcpClient" => $"{s.RemoteHost}:{s.RemotePort}",
        "TcpServer" => $"监听 {s.LocalPort}",
        "Udp" => $"本地 {s.LocalPort}" + (string.IsNullOrWhiteSpace(s.RemoteHost) ? "" : $" → {s.RemoteHost}:{s.RemotePort}"),
        "NamedPipe" => string.IsNullOrWhiteSpace(s.PipeName) ? s.PortName : s.PipeName,
        _ => $"{s.PortName} {s.BaudRate}",
    };

    private static string Trim(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");
}
