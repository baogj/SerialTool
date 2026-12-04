using System.Linq;
using System.Windows;
using SerialTool.Features;

namespace SerialTool;

/// <summary>v1.9：在接收区按住左键且几乎不动时，临时暂停显示刷新（与「暂停显示」复选框相互独立）。</summary>
public partial class MainWindow
{
    private readonly HoldStillDetector _holdDet = new();
    private readonly HoldPauseGate _holdGate = new();

    /// <summary>复选框暂停或长按临时暂停时，接收视图停止刷新；日志 / 录制 / 计数仍继续。</summary>
    private bool DisplayPaused
    {
        get
        {
            _holdGate.CheckboxPaused = PauseChk.IsChecked == true;
            return _holdGate.DisplayPaused;
        }
    }

    private void InitControlsV19()
    {
        HoldPauseUi.Attach(RxBox, _holdDet, () => PauseChk.IsChecked == true, EnterHoldPause, LeaveHoldPause);
        HoldPauseUi.Attach(ProtocolList, _holdDet, () => PauseChk.IsChecked == true, EnterHoldPause, LeaveHoldPause);
        PauseChk.ToolTip = "勾选后接收视图停止刷新，数据仍会接收并记录；松开「暂停显示」后补上缓存内容。也可在接收区按住左键（不要拖动选中）临时暂停，松开后继续显示。";
    }

    private void EnterHoldPause()
    {
        _holdGate.CheckboxPaused = PauseChk.IsChecked == true;
        if (!_holdGate.TryEnterHold()) return;
        UpdatePauseChrome();
        SetStatus("按住暂停刷新（数据仍在记录）");
    }

    private void LeaveHoldPause()
    {
        _holdGate.CheckboxPaused = PauseChk.IsChecked == true;
        bool flush = _holdGate.TryLeaveHold();
        UpdatePauseChrome();
        if (!flush) return;
        FlushPauseBuffers();
        SetStatus("已继续显示");
    }

    private void UpdatePauseChrome()
    {
        if (PauseChk.IsChecked == true)
        {
            PausedBadgeText.Text = "已暂停";
            PausedBadge.Visibility = Visibility.Visible;
        }
        else if (_holdGate.HoldFrozen)
        {
            PausedBadgeText.Text = "按住暂停刷新";
            PausedBadge.Visibility = Visibility.Visible;
        }
        else
        {
            PausedBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void FlushPauseBuffers()
    {
        if (_pauseBuffer.Length > 0)
        {
            string text = _pauseBuffer.ToString();
            _pauseBuffer.Clear();
            AppendDisplay(text);
        }
        if (_pausedLines.Count > 0)
        {
            var lines = _pausedLines.ToList();
            _pausedLines.Clear();
            foreach (var l in lines) AddLineItem(l);
            ScrollLinesToEnd();
        }
    }
}
