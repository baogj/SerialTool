using System;

namespace SerialTool.Features;

/// <summary>空闲发送：连接后若连续 idleSeconds 没有 TX，则应发送用户定义的序列。默认关闭。</summary>
public sealed class AntiIdleEngine
{
    public int IdleSeconds { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
    public DateTime LastTx { get; private set; } = DateTime.MinValue;
    public DateTime LastFired { get; private set; } = DateTime.MinValue;
    public bool Enabled => IdleSeconds > 0 && Payload.Length > 0;

    public void NoteTx(DateTime now) => LastTx = now;

    public void Reset(DateTime now)
    {
        LastTx = now;
        LastFired = DateTime.MinValue;
    }

    /// <summary>
    /// 是否应当发送空闲包。linkBusy 为 true（文件传输 / 测试 / 脚本占用链路）时跳过。
    /// 发送后请再调用 NoteTx，以免立刻再触发。
    /// </summary>
    public bool ShouldSend(DateTime now, bool linkBusy)
    {
        if (!Enabled || linkBusy) return false;
        var last = LastTx > LastFired ? LastTx : LastFired;
        if (last == DateTime.MinValue) last = now; // 刚连接、尚未有 TX：从 Reset 起算
        return (now - last).TotalSeconds >= IdleSeconds;
    }

    public void NoteFired(DateTime now) => LastFired = now;
}
