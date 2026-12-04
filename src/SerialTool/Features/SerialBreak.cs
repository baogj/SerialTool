using System;
using System.Threading;
using System.Threading.Tasks;

namespace SerialTool.Features;

/// <summary>串口 Break 脉冲：拉高 BreakState，持续 durationMs 后再拉低。不依赖 WPF / SerialPort 类型。</summary>
public static class SerialBreak
{
    public const int DefaultDurationMs = 350;
    public const int MinDurationMs = 50;
    public const int MaxDurationMs = 5000;

    public static int ClampDuration(int ms) => Math.Clamp(ms, MinDurationMs, MaxDurationMs);

    /// <summary>
    /// 执行一次 Break 脉冲。setBreak(true) 开始，延迟后 setBreak(false)。
    /// 取消或出错时仍尽量拉低。返回实际持续时间。
    /// </summary>
    public static async Task<int> PulseAsync(Action<bool> setBreak, int durationMs, CancellationToken ct = default, Func<int, CancellationToken, Task>? delay = null)
    {
        if (setBreak == null) throw new ArgumentNullException(nameof(setBreak));
        int ms = ClampDuration(durationMs);
        delay ??= (d, c) => Task.Delay(d, c);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            setBreak(true);
            await delay(ms, ct).ConfigureAwait(false);
        }
        finally
        {
            try { setBreak(false); } catch { /* 仍然要结束脉冲 */ }
        }
        return (int)sw.ElapsedMilliseconds;
    }
}

/// <summary>调制解调器线路状态快照。</summary>
public readonly record struct ModemLines(bool? Cts, bool? Dsr, bool? Cd, bool? Ri)
{
    public static ModemLines Hidden { get; } = new(null, null, null, null);
    public bool AnyKnown => Cts != null || Dsr != null || Cd != null || Ri != null;
    public static string Flag(bool? v) => v is null ? "—" : v.Value ? "●" : "○";
    public string Format() => AnyKnown ? $"CTS {Flag(Cts)}  DSR {Flag(Dsr)}  CD {Flag(Cd)}  RI {Flag(Ri)}" : "";
}
