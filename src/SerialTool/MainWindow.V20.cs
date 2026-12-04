using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SerialTool.Features;

namespace SerialTool;

/// <summary>v2.0：终端视图、Break、ZMODEM、HEX 转储、会话库、日志模板轮转、反空闲、脚本录制、命名管道、调制解调器线状态。</summary>
public partial class MainWindow
{
    private SessionLibrary _sessionLib = new();
    private string SessionLibPath => SessionLibraryStore.PathIn(DataDir);
    private readonly AntiIdleEngine _antiIdle = new();
    private readonly ScriptRecorder _recorder = new();
    private readonly LogRotation _logRot = new();
    private readonly List<byte> _zmDetect = new();
    private bool _breakBusy;
    private bool _v20Starting;
    private DispatcherTimer? _antiIdleTimer;

    private void InitV20()
    {
        var s = _settings;
        if (ViewModeCombo != null)
        {
            ViewModeCombo.ItemsSource = new[] { "调试", "终端", "HEX 转储" };
            ViewModeCombo.SelectedItem = s.ViewMode switch { "Terminal" => "终端", "Hex" => "HEX 转储", _ => "调试" };
        }
        if (TermLocalEchoChk != null) TermLocalEchoChk.IsChecked = s.TerminalLocalEcho;
        if (BreakMsBox != null) BreakMsBox.Text = SerialBreak.ClampDuration(s.BreakDurationMs <= 0 ? SerialBreak.DefaultDurationMs : s.BreakDurationMs).ToString(CultureInfo.InvariantCulture);
        if (PipeNameBox != null) PipeNameBox.Text = s.PipeName ?? "";
        if (LogTemplateBox != null) LogTemplateBox.Text = string.IsNullOrWhiteSpace(s.LogTemplate) ? LogTemplate.DefaultTemplate : s.LogTemplate;
        if (LogRotateMbBox != null) LogRotateMbBox.Text = s.LogRotateMb <= 0 ? "0" : s.LogRotateMb.ToString(CultureInfo.InvariantCulture);
        if (LogMidnightChk != null) LogMidnightChk.IsChecked = s.LogRotateMidnight;
        if (LogOnConnectChk != null) LogOnConnectChk.IsChecked = s.LogOnConnect;
        if (LogUseTemplateChk != null) LogUseTemplateChk.IsChecked = s.LogUseTemplate;
        if (AntiIdleSecBox != null) AntiIdleSecBox.Text = s.AntiIdleSeconds <= 0 ? "0" : s.AntiIdleSeconds.ToString(CultureInfo.InvariantCulture);
        if (AntiIdleBox != null) AntiIdleBox.Text = s.AntiIdlePayload ?? "";
        if (AntiIdleHexChk != null) AntiIdleHexChk.IsChecked = s.AntiIdleHex;
        if (XferAutoZmChk != null) XferAutoZmChk.IsChecked = s.ZModemAutoStart;

        if (TermView != null)
        {
            TermView.LocalEcho = s.TerminalLocalEcho;
            TermView.SetEncoding(CurrentEncoding());
            TermView.SendBytes = data => SendRawV20(data, record: false);
        }
        ApplyViewMode();
        ApplyAntiIdleFromUi();

        try { _sessionLib = SessionLibraryStore.Load(SessionLibPath); }
        catch { _sessionLib = new SessionLibrary(); }
        RenderQuickBar();

        _antiIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _antiIdleTimer.Tick += (_, _) => TickV20();
        _antiIdleTimer.Start();

        _v20Starting = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _v20Starting = false;
            TryAutoConnectOnStartup();
        });
    }

    private void CollectSettingsV20()
    {
        var s = _settings;
        s.ViewMode = ViewModeName();
        s.TerminalLocalEcho = TermLocalEchoChk?.IsChecked == true;
        if (int.TryParse(BreakMsBox?.Text.Trim(), out int ms)) s.BreakDurationMs = SerialBreak.ClampDuration(ms);
        s.PipeName = PipeNameBox?.Text.Trim() ?? "";
        s.LogTemplate = LogTemplateBox?.Text.Trim();
        if (string.IsNullOrWhiteSpace(s.LogTemplate)) s.LogTemplate = LogTemplate.DefaultTemplate;
        if (int.TryParse(LogRotateMbBox?.Text.Trim(), out int mb)) s.LogRotateMb = mb <= 0 ? 0 : (int)(LogRotation.ClampMaxMb(mb) / (1024 * 1024));
        s.LogRotateMidnight = LogMidnightChk?.IsChecked == true;
        s.LogOnConnect = LogOnConnectChk?.IsChecked == true;
        s.LogUseTemplate = LogUseTemplateChk?.IsChecked == true;
        if (int.TryParse(AntiIdleSecBox?.Text.Trim(), out int sec)) s.AntiIdleSeconds = Math.Max(0, sec);
        s.AntiIdlePayload = AntiIdleBox?.Text ?? "";
        s.AntiIdleHex = AntiIdleHexChk?.IsChecked == true;
        s.ZModemAutoStart = XferAutoZmChk?.IsChecked == true;
        ApplyAntiIdleFromUi();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SessionLibPath)!);
            SessionLibraryStore.Save(SessionLibPath, _sessionLib);
        }
        catch (Exception ex) { App.LogCrash(ex); }
    }

    private void ShutdownV20()
    {
        _antiIdleTimer?.Stop();
        CollectSettingsV20();
    }

    private string ViewModeName() => (ViewModeCombo?.SelectedItem as string) switch
    {
        "终端" => "Terminal",
        "HEX 转储" => "Hex",
        _ => "Debug",
    };

    private void ViewModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyViewMode();
    }

    private void TermLocalEchoChk_Click(object sender, RoutedEventArgs e)
    {
        if (TermView != null) TermView.LocalEcho = TermLocalEchoChk.IsChecked == true;
    }

    private void ApplyViewMode()
    {
        string mode = ViewModeName();
        bool term = mode == "Terminal";
        bool hex = mode == "Hex";
        if (TermView != null)
        {
            TermView.Visibility = term ? Visibility.Visible : Visibility.Collapsed;
            if (term) TermView.Focus();
        }
        if (HexView != null) HexView.Visibility = hex ? Visibility.Visible : Visibility.Collapsed;
        if (TermLocalEchoChk != null) TermLocalEchoChk.Visibility = term ? Visibility.Visible : Visibility.Collapsed;
        if (term || hex)
        {
            if (RxBox != null) RxBox.Visibility = Visibility.Collapsed;
            if (ProtocolList != null) ProtocolList.Visibility = Visibility.Collapsed;
        }
        else
        {
            ApplyProtocolModeUi();
        }
    }

    internal void OnConnectedV20()
    {
        _antiIdle.Reset(DateTime.Now);
        _zmDetect.Clear();
        if (TermView != null) TermView.SetEncoding(CurrentEncoding());
        if (LogOnConnectChk?.IsChecked == true && _logWriter == null)
            TryStartLogFromTemplate(announce: true);
        UpdateModemLines();
        UpdateBreakUi();
    }

    internal void OnDisconnectedV20()
    {
        UpdateModemLines();
        UpdateBreakUi();
    }

    private void TickV20()
    {
        UpdateModemLines();
        MaybeRotateLog();
        TickAntiIdle();
        if (TermView != null && TermView.Visibility == Visibility.Visible && TermView.Screen.Dirty)
        {
            TermView.Screen.Dirty = false;
            TermView.InvalidateVisual();
        }
    }

    // ------------------------------------------------------------------
    // 发送路径挂钩
    // ------------------------------------------------------------------

    private void AfterSendV20(string content, bool hex, byte[]? raw = null)
    {
        _antiIdle.NoteTx(DateTime.Now);
        if (_recorder.Running) _recorder.OnSend(content, hex, DateTime.Now);
    }

    private void OnRxDisplayV20(DataChunk c)
    {
        if (c.Replayed) return;
        if (!c.IsTx)
        {
            if (TermView != null) TermView.Feed(c.Data);
            if (_recorder.Running)
            {
                try { _recorder.OnRx(CurrentEncoding().GetString(c.Data)); } catch { /* ignore */ }
            }
        }
        if (!c.IsTx || ShowTxChk.IsChecked == true)
            HexView?.Append(c.Data);
    }

    private bool SendRawV20(byte[] data, bool record)
    {
        var conn = _conn;
        if (conn == null || data == null || data.Length == 0) return false;
        if (!conn.Send(data)) return false;
        _antiIdle.NoteTx(DateTime.Now);
        if (record && _recorder.Running)
            _recorder.OnSend(BitConverter.ToString(data).Replace("-", " "), true, DateTime.Now);
        return true;
    }

    // ------------------------------------------------------------------
    // Break
    // ------------------------------------------------------------------

    private int CurrentBreakMs()
    {
        if (int.TryParse(BreakMsBox?.Text.Trim(), out int ms)) return SerialBreak.ClampDuration(ms);
        return SerialBreak.DefaultDurationMs;
    }

    private void UpdateBreakUi()
    {
        bool serial = (_conn != null ? _conn.Kind : CurrentConnKind()) == ConnectionKind.Serial;
        bool open = _conn is SerialSession;
        if (BreakBtn != null) BreakBtn.IsEnabled = open && !_breakBusy;
        if (BreakMsBox != null) BreakMsBox.IsEnabled = serial;
    }

    private async void BreakBtn_Click(object sender, RoutedEventArgs e) => await SendBreakAsync();

    internal async Task SendBreakAsync()
    {
        if (_conn is not SerialSession ss)
        {
            SetStatus("只有串口连接可以发送 Break（TCP/UDP/命名管道不可用）", true);
            return;
        }
        if (_breakBusy) return;
        _breakBusy = true;
        UpdateBreakUi();
        int ms = CurrentBreakMs();
        try
        {
            await SerialBreak.PulseAsync(on =>
            {
                try { ss.Port.BreakState = on; } catch (Exception ex) { throw new InvalidOperationException("设置 Break 失败：" + ex.Message, ex); }
            }, ms);
            SetStatus($"已发送 Break（{ms} ms）");
        }
        catch (Exception ex)
        {
            SetStatus("发送 Break 失败：" + ex.Message, true);
        }
        finally
        {
            _breakBusy = false;
            UpdateBreakUi();
        }
    }

    // ------------------------------------------------------------------
    // 调制解调器线状态
    // ------------------------------------------------------------------

    private void UpdateModemLines()
    {
        if (ModemLinesText == null) return;
        if (_conn is SerialSession ss)
        {
            try
            {
                var lines = new ModemLines(ss.Port.CtsHolding, ss.Port.DsrHolding, ss.Port.CDHolding, null);
                ModemLinesText.Text = lines.Format();
                ModemLinesText.Visibility = Visibility.Visible;
            }
            catch
            {
                ModemLinesText.Text = "CTS —  DSR —  CD —  RI —";
                ModemLinesText.Visibility = Visibility.Visible;
            }
        }
        else
        {
            ModemLinesText.Text = "CTS —  DSR —  CD —  RI —";
            ModemLinesText.Visibility = (_conn != null) ? Visibility.Collapsed : Visibility.Collapsed;
            // 非串口：隐藏
            if (_conn != null && _conn.Kind != ConnectionKind.Serial)
                ModemLinesText.Visibility = Visibility.Collapsed;
            else if (_conn == null)
                ModemLinesText.Visibility = Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------------
    // 日志模板与轮转
    // ------------------------------------------------------------------

    private void LogUseTemplateChk_Click(object sender, RoutedEventArgs e) { /* 仅保存 */ }

    internal bool TryStartLogFromTemplate(bool announce)
    {
        try
        {
            string tpl = LogTemplateBox?.Text.Trim() ?? LogTemplate.DefaultTemplate;
            if (string.IsNullOrWhiteSpace(tpl)) tpl = LogTemplate.DefaultTemplate;
            string expanded = LogTemplate.Expand(tpl, DateTime.Now, sessionName: "会话1", portName: _conn?.Name);
            string path = LogTemplate.Resolve(expanded, DataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            _logWriter = new StreamWriter(fs, new UTF8Encoding(false));
            _logPath = path;
            _logRot.CurrentPath = path;
            _logRot.OpenedAt = DateTime.Now;
            ApplyLogRotationSettings();
            LogChk.IsChecked = true;
            LogBadge.Visibility = Visibility.Visible;
            if (announce) SetStatus("开始记录到 " + path);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus("无法按模板打开日志（接收不受影响）：" + ex.Message, true);
            return false;
        }
    }

    private void ApplyLogRotationSettings()
    {
        int mb = 0;
        int.TryParse(LogRotateMbBox?.Text.Trim(), out mb);
        _logRot.MaxBytes = LogRotation.ClampMaxMb(mb);
        _logRot.RotateAtMidnight = LogMidnightChk?.IsChecked == true;
    }

    private void MaybeRotateLog()
    {
        if (_logWriter == null || string.IsNullOrEmpty(_logPath)) return;
        ApplyLogRotationSettings();
        long size = 0;
        try { size = new FileInfo(_logPath).Length; } catch { return; }
        if (!_logRot.ShouldRotate(DateTime.Now, size)) return;
        string old = _logPath;
        try
        {
            try { _logWriter.Flush(); } catch { /* ignore */ }
            try { _logWriter.Dispose(); } catch { /* ignore */ }
            _logWriter = null;
            string dir = Path.GetDirectoryName(old) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(old);
            string ext = Path.GetExtension(old);
            string bak = Path.Combine(dir, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
            try { File.Move(old, bak); } catch { /* 目标已存在等：直接开新文件 */ }
            if (!TryStartLogFromTemplate(announce: false))
            {
                // 轮转失败：尝试重新打开原路径，不中断接收
                try
                {
                    var fs = new FileStream(old, FileMode.Append, FileAccess.Write, FileShare.Read);
                    _logWriter = new StreamWriter(fs, new UTF8Encoding(false));
                    _logPath = old;
                    LogChk.IsChecked = true;
                    LogBadge.Visibility = Visibility.Visible;
                }
                catch { /* 保持关闭，状态栏已提示 */ }
                SetStatus("日志轮转失败，接收不受影响", true);
                return;
            }
            SetStatus("日志已轮转：" + _logPath);
        }
        catch (Exception ex)
        {
            SetStatus("日志轮转失败，接收不受影响：" + ex.Message, true);
        }
    }

    // ------------------------------------------------------------------
    // 反空闲
    // ------------------------------------------------------------------

    private void AntiIdleChanged(object sender, RoutedEventArgs e) => ApplyAntiIdleFromUi();

    private void ApplyAntiIdleFromUi()
    {
        int sec = 0;
        int.TryParse(AntiIdleSecBox?.Text.Trim(), out sec);
        _antiIdle.IdleSeconds = Math.Max(0, sec);
        string payload = AntiIdleBox?.Text ?? "";
        if (string.IsNullOrEmpty(payload)) { _antiIdle.Payload = Array.Empty<byte>(); return; }
        if (AntiIdleHexChk?.IsChecked == true)
        {
            if (DataConvert.TryParseHex(payload, out var b, out _)) _antiIdle.Payload = b;
            else _antiIdle.Payload = Array.Empty<byte>();
        }
        else
        {
            _antiIdle.Payload = CurrentEncoding().GetBytes(payload);
        }
    }

    private void TickAntiIdle()
    {
        if (_conn == null) return;
        bool busy = _xferLink != null || (_script?.IsRunning ?? false);
        if (_antiIdle.ShouldSend(DateTime.Now, busy))
        {
            SendRawV20(_antiIdle.Payload, record: false);
            _antiIdle.NoteFired(DateTime.Now);
            _antiIdle.NoteTx(DateTime.Now);
        }
    }

    // ------------------------------------------------------------------
    // 脚本录制
    // ------------------------------------------------------------------

    private void RecStart_Click(object sender, RoutedEventArgs e)
    {
        string lang = ScriptLangCombo?.SelectedItem as string ?? "DSL";
        _recorder.Start(lang, RecWaitChk?.IsChecked == true);
        if (RecStatusBadge != null)
        {
            RecStatusBadge.Visibility = Visibility.Visible;
            RecStatusBadge.ToolTip = "正在录制发送（以及可选的等待点）";
        }
        SetStatus("已开始录制脚本（" + lang + "）");
    }

    private void RecStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_recorder.Running)
        {
            SetStatus("当前没有在录制");
            return;
        }
        string text = _recorder.Finish();
        if (ScriptBox != null)
        {
            if (ScriptBox.Text.Length > 0 && !ScriptBox.Text.EndsWith("\n") && !ScriptBox.Text.EndsWith("\r"))
                ScriptBox.AppendText(Environment.NewLine);
            if (ScriptBox.Text.Length > 0) ScriptBox.AppendText(Environment.NewLine + "# --- 录制片段 ---" + Environment.NewLine);
            ScriptBox.AppendText(text);
            ScriptBox.ScrollToEnd();
        }
        if (RecStatusBadge != null) RecStatusBadge.Visibility = Visibility.Collapsed;
        SetStatus("已停止录制，脚本已插入脚本页");
    }

    // ------------------------------------------------------------------
    // 会话库 / 快捷按钮 / 快捷键
    // ------------------------------------------------------------------

    private void SessionLibBtn_Click(object sender, RoutedEventArgs e)
    {
        var w = new SessionManagerWindow(_sessionLib, SnapshotCurrentSession, ConnectSavedSession) { Owner = this };
        w.ShowDialog();
        try { SessionLibraryStore.Save(SessionLibPath, _sessionLib); } catch (Exception ex) { App.LogCrash(ex); }
        RenderQuickBar();
    }

    private SessionSettings SnapshotCurrentSession()
    {
        CollectSettings();
        var s = SessionSettings.FromLegacy(_settings, string.IsNullOrWhiteSpace(_settings.PortName) ? "主会话" : _settings.PortName);
        s.PipeName = _settings.PipeName;
        s.ViewMode = _settings.ViewMode;
        s.TerminalLocalEcho = _settings.TerminalLocalEcho;
        return s;
    }

    private async void ConnectSavedSession(SavedSession saved)
    {
        saved.Normalize();
        var st = saved.Settings.Clone();
        // 主会话：应用到当前控件并打开
        ApplySavedToMain(st, saved.ViewMode);
        if (_conn != null)
        {
            _reconnectPort = null;
            await CloseAsync(_conn.Kind == ConnectionKind.Serial ? "串口已关闭" : $"{_conn.Name} 已断开");
        }
        try
        {
            if (st.ConnType == "NamedPipe") await OpenNamedPipeAsync();
            else if (st.ConnType == "Serial")
            {
                if (PortCombo.SelectedItem is PortItem item) await OpenAsync(item.Name, true);
                else SetStatus("请先选择串口", true);
            }
            else await OpenNetworkAsync(CurrentConnKind());
        }
        catch (Exception ex) { SetStatus("连接失败：" + ex.Message, true); }
    }

    private void ApplySavedToMain(SessionSettings st, string viewMode)
    {
        _loading = true;
        try
        {
            ConnTypeCombo.SelectedItem = ConnTypeOptions.FirstOrDefault(o => o.Value.ToString() == st.ConnType) ?? ConnTypeOptions[0];
            UpdateConnTypeUi();
            if (!string.IsNullOrWhiteSpace(st.PortName))
            {
                var item = (PortCombo.Items.OfType<PortItem>().FirstOrDefault(p => p.Name == st.PortName));
                if (item != null) PortCombo.SelectedItem = item;
                else PortCombo.Items.Insert(0, new PortItem(st.PortName, ""));
                PortCombo.SelectedItem = PortCombo.Items.OfType<PortItem>().FirstOrDefault(p => p.Name == st.PortName);
            }
            BaudCombo.Text = st.BaudRate.ToString(CultureInfo.InvariantCulture);
            RemoteHostBox.Text = st.RemoteHost;
            RemotePortBox.Text = st.RemotePort.ToString(CultureInfo.InvariantCulture);
            LocalPortBox.Text = st.LocalPort.ToString(CultureInfo.InvariantCulture);
            if (PipeNameBox != null) PipeNameBox.Text = st.PipeName ?? "";
            EncodingCombo.SelectedItem = EncodingUtil.Names.Contains(st.Encoding) ? st.Encoding : EncodingUtil.Names[0];
            HexDisplayChk.IsChecked = st.HexDisplay;
            TimestampChk.IsChecked = st.ShowTimestamp;
            ShowTxChk.IsChecked = st.ShowTx;
            HexSendChk.IsChecked = st.HexSend;
            DtrChk.IsChecked = st.Dtr;
            RtsChk.IsChecked = st.Rts;
            if (ViewModeCombo != null)
                ViewModeCombo.SelectedItem = viewMode switch { "Terminal" => "终端", "Hex" => "HEX 转储", _ => "调试" };
            if (TermLocalEchoChk != null) TermLocalEchoChk.IsChecked = st.TerminalLocalEcho;
            ApplyViewMode();
            UpdateConnTypeUi();
        }
        finally { _loading = false; }
    }

    internal SessionView OpenExtraFromSaved(SessionSettings st)
    {
        return AddSessionTab(st.Clone(), true);
    }

    private void TryAutoConnectOnStartup()
    {
        if (_sessionLib.RestoreLastSessions)
        {
            foreach (var id in _sessionLib.LastOpenSessionIds)
            {
                var s = _sessionLib.Sessions.FirstOrDefault(x => x.Id == id);
                if (s != null) OpenExtraFromSaved(s.Settings);
            }
        }
        if (!_sessionLib.AutoConnectOnStartup) return;
        var first = _sessionLib.Sessions.FirstOrDefault(x => x.AutoConnect);
        if (first != null) ConnectSavedSession(first);
    }

    private void RenderQuickBar()
    {
        if (QuickBarPanel == null) return;
        QuickBarPanel.Children.Clear();
        foreach (var b in _sessionLib.Buttons.Where(x => string.IsNullOrEmpty(x.SessionId)))
        {
            var btn = new Button { Content = b.Name, Style = TryFindResource("PanelButton") as Style, Margin = new Thickness(0, 0, 6, 4), Tag = b, ToolTip = b.IsHex ? "HEX: " + b.Content : b.Content };
            btn.Click += QuickBarBtn_Click;
            QuickBarPanel.Children.Add(btn);
        }
        QuickBarPanel.Visibility = QuickBarPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QuickBarBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not QuickButton b) return;
        if (!string.IsNullOrWhiteSpace(b.Script))
        {
            if (ScriptBox != null) ScriptBox.Text = b.Script;
            ScriptRun_Click(this, e);
            return;
        }
        if (SendNow(b.Content, b.IsHex, false)) SetStatus("快捷按钮已发送：" + b.Name);
    }

    internal bool HandleKeyMapV20(KeyEventArgs e)
    {
        if (e.Key == Key.Cancel || e.Key == Key.Pause)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                _ = SendBreakAsync();
                e.Handled = true;
                return true;
            }
        }
        // 在文本输入框中不触发自定义快捷键（Ctrl+Break 除外）
        if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox) return false;
        foreach (var km in _sessionLib.KeyMaps)
        {
            if (!SessionLibraryStore.TryParseKeys(km.Keys, out bool ctrl, out bool alt, out bool shift, out string key))
                continue;
            bool c = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool a = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool s = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (c != ctrl || a != alt || s != shift) continue;
            if (!KeyMatches(e, key)) continue;
            if (string.Equals(km.Action, "Break", StringComparison.OrdinalIgnoreCase))
                _ = SendBreakAsync();
            else
                SendNow(km.Content, km.IsHex, false);
            e.Handled = true;
            return true;
        }
        return false;
    }

    private static bool KeyMatches(KeyEventArgs e, string name)
    {
        name = (name ?? "").Trim();
        if (name.Equals("Break", StringComparison.OrdinalIgnoreCase) || name.Equals("Pause", StringComparison.OrdinalIgnoreCase))
            return e.Key == Key.Cancel || e.Key == Key.Pause;
        if (Enum.TryParse<Key>(name, true, out var k)) return e.Key == k || e.SystemKey == k;
        if (name.Length == 1)
        {
            char ch = char.ToUpperInvariant(name[0]);
            if (ch >= 'A' && ch <= 'Z') return e.Key == Key.A + (ch - 'A');
            if (ch >= '0' && ch <= '9') return e.Key == Key.D0 + (ch - '0');
        }
        return false;
    }

    // ------------------------------------------------------------------
    // 命名管道
    // ------------------------------------------------------------------

    internal async Task OpenNamedPipeAsync()
    {
        if (_busy || _conn != null) return;
        string name = PipeNameBox?.Text.Trim() ?? "";
        if (!NamedPipeUtil.IsValidName(name))
        {
            SetStatus("请填写命名管道名称，例如 \\\\.\\pipe\\name 或短名", true);
            MessageBox.Show(this, "请填写有效的命名管道名称（Windows 专用，例如 \\\\.\\pipe\\com_1 或 com_1）。", "命名管道",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _busy = true;
        UpdateOpenState();
        SetStatus("正在连接命名管道 " + NamedPipeUtil.DisplayName(name) + " …");
        try
        {
            var conn = await NamedPipeConnection.ConnectAsync(name, _queue);
            if (_closingWindow) { try { conn.Stop(); } catch { /* ignore */ } return; }
            AttachConnection(conn);
            _busy = false;
            UpdateOpenState();
            SetStatus("已连接命名管道 " + conn.Name + "（仅 Windows）");
            OnConnectedV20();
        }
        catch (Exception ex)
        {
            _busy = false;
            UpdateOpenState();
            SetStatus("连接命名管道失败：" + ex.Message, true);
            MessageBox.Show(this, ex.Message, "命名管道", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------
    // ZMODEM 自动启动检测（在独占钩子之前）
    // ------------------------------------------------------------------

    internal bool TryAutoStartZModem(byte[] data)
    {
        if (XferAutoZmChk?.IsChecked != true) return false;
        if (_xferLink != null || _xferCts != null) return false;
        _zmDetect.AddRange(data);
        if (_zmDetect.Count > 256) _zmDetect.RemoveRange(0, _zmDetect.Count - 256);
        var span = _zmDetect.ToArray();
        if (!ZModem.LooksLikeHandshake(span) && !ZModem.LooksLikeRzCommand(span)) return false;
        var first = _zmDetect.ToArray();
        _zmDetect.Clear();
        _ = AutoReceiveZModemAsync(first);
        return true;
    }

    private async Task AutoReceiveZModemAsync(byte[] first)
    {
        string dir = (XferDirBox?.Text.Trim()).Length > 0
            ? XferDirBox!.Text.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SerialTool", "received");
        try { Directory.CreateDirectory(dir); } catch { /* ignore */ }
        var got = await RunZModemAsync("自动接收 ZMODEM，保存到 " + dir, async (link, ct) =>
        {
            link.Feed(first);
            var zm = CreateZModem(link);
            return await zm.ReceiveAsync(ct);
        });
        SaveReceivedFiles(got, dir);
    }

    internal ZModem CreateZModem(IByteLink link)
    {
        var zm = new ZModem(link);
        zm.Progress += p => Dispatcher.BeginInvoke(() =>
        {
            if (p.Message != null) XferLog((string.IsNullOrEmpty(p.FileName) ? "" : p.FileName + "：") + p.Message);
            if (p.Done >= 0)
            {
                if (p.Total > 0) XferProgress.Value = Math.Min(100, p.Done * 100.0 / p.Total);
                XferStatusText.Text = p.Total >= 0
                    ? $"{p.FileName}  {p.Done:N0} / {p.Total:N0} 字节  重试 {p.Retries}"
                    : $"{p.FileName}  {p.Done:N0} 字节  重试 {p.Retries}";
            }
        });
        return zm;
    }

    internal async Task<List<TransferFile>?> RunZModemAsync(string title, Func<FeedLink, CancellationToken, Task<List<TransferFile>?>> work)
    {
        var conn = _conn;
        if (conn == null) { SetStatus(NotOpenMessage, true); return null; }
        if (_xferCts != null) return null;
        StopTimedSend(null);
        try { _script?.Stop(); } catch { /* ignore */ }
        var link = new FeedLink(d => conn.Send(d));
        var cts = new CancellationTokenSource();
        _xferCts = cts;
        _transferActive = true;
        _xferLink = link;
        SetXferUi(true);
        XferProgress.Value = 0;
        XferLog(title);
        SetStatus("文件传输中：" + title + "（接收区显示已暂停）");
        List<TransferFile>? result = null;
        try
        {
            result = await Task.Run(() => work(link, cts.Token).GetAwaiter().GetResult());
            XferProgress.Value = 100;
            XferLog("传输完成");
            XferStatusText.Text = "完成";
            SetStatus("文件传输完成");
        }
        catch (OperationCanceledException)
        {
            XferLog("已取消"); XferStatusText.Text = "已取消"; SetStatus("文件传输已取消", true); result = null;
        }
        catch (Exception ex)
        {
            XferLog("失败：" + ex.Message); XferStatusText.Text = "失败"; SetStatus("文件传输失败：" + ex.Message, true); result = null;
        }
        finally
        {
            _xferLink = null;
            await Task.Delay(150);
            _transferActive = false;
            _xferCts = null;
            cts.Dispose();
            SetXferUi(false);
        }
        return result;
    }

    internal void SaveReceivedFiles(List<TransferFile>? got, string dir)
    {
        if (got == null) return;
        foreach (var f in got)
        {
            string name = string.IsNullOrEmpty(f.Name) ? $"zmodem_{DateTime.Now:yyyyMMdd_HHmmss}.bin" : SanitizeFileName(f.Name);
            string path = UniquePath(Path.Combine(dir, name));
            try
            {
                File.WriteAllBytes(path, f.Data);
                XferLog($"已保存：{path}（{f.Data.Length:N0} 字节）");
            }
            catch (Exception ex) { XferLog($"保存 {name} 失败：{ex.Message}"); }
        }
        SetStatus($"接收完成：{got.Count} 个文件，保存到 {dir}");
    }
}
