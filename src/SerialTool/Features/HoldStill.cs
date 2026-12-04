using System;

namespace SerialTool.Features;

/// <summary>
/// 按住静止判定：按下后在阈值时间内位移不超过容差才视为「长按」，用于临时暂停接收区刷新。
/// 判定与 WPF 无关，便于单元测试。一旦已经判定为长按，之后的移动不再取消。
/// </summary>
public sealed class HoldStillDetector
{
    public const int DefaultThresholdMs = 450;
    public const double DefaultMoveTolerance = 5;

    public int ThresholdMs { get; set; } = DefaultThresholdMs;
    public double MoveTolerance { get; set; } = DefaultMoveTolerance;

    public bool IsPressed { get; private set; }
    /// <summary>按下后、冻结前移动超过容差，视为拖拽（例如选中文本），不会进入长按。</summary>
    public bool IsCancelled { get; private set; }
    /// <summary>本次按下已经达到长按阈值（直到松开才复位）。</summary>
    public bool HasFrozen { get; private set; }

    private double _x, _y;
    private DateTime _start;

    public void Press(double x, double y, DateTime now)
    {
        IsPressed = true;
        IsCancelled = false;
        HasFrozen = false;
        _x = x;
        _y = y;
        _start = now;
    }

    public void Move(double x, double y)
    {
        if (!IsPressed || IsCancelled || HasFrozen) return;
        double dx = x - _x, dy = y - _y;
        if (dx * dx + dy * dy > MoveTolerance * MoveTolerance)
            IsCancelled = true;
    }

    /// <summary>已按下、未取消、且持续时间达到阈值（含刚好到达）。</summary>
    public bool ShouldFreeze(DateTime now) =>
        IsPressed && !IsCancelled && !HasFrozen && (now - _start).TotalMilliseconds + 0.5 >= ThresholdMs;

    /// <summary>达到阈值则标记为已冻结并返回 true（只成功一次，直到松开）。</summary>
    public bool TryFreeze(DateTime now)
    {
        if (!ShouldFreeze(now)) return false;
        HasFrozen = true;
        return true;
    }

    /// <summary>松开。返回本次按下是否曾经进入长按冻结。</summary>
    public bool Release()
    {
        bool frozen = HasFrozen;
        IsPressed = false;
        IsCancelled = false;
        HasFrozen = false;
        return frozen;
    }
}

/// <summary>
/// 临时按住暂停 与 「暂停显示」复选框相互独立：
/// 复选框已勾选时进入/离开按住暂停都是空操作，松开不会解除复选框暂停。
/// </summary>
public sealed class HoldPauseGate
{
    /// <summary>「暂停显示」复选框当前是否勾选（由界面写入）。</summary>
    public bool CheckboxPaused { get; set; }

    /// <summary>是否因长按而临时冻结刷新。</summary>
    public bool HoldFrozen { get; private set; }

    /// <summary>接收视图是否应停止刷新（复选框或长按任一成立）。</summary>
    public bool DisplayPaused => CheckboxPaused || HoldFrozen;

    /// <summary>尝试进入长按冻结。复选框已勾选或已经冻结时返回 false，不改变状态。</summary>
    public bool TryEnterHold()
    {
        if (CheckboxPaused || HoldFrozen) return false;
        HoldFrozen = true;
        return true;
    }

    /// <summary>
    /// 结束长按冻结。返回 true 表示应当把缓存刷回视图（本次确实退出了长按，且复选框仍未勾选）。
    /// 若长按期间用户勾选了「暂停显示」，返回 false，保持暂停、不刷新。
    /// </summary>
    public bool TryLeaveHold()
    {
        if (!HoldFrozen) return false;
        HoldFrozen = false;
        return !CheckboxPaused;
    }
}
