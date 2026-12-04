using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SerialTool.Features;

/// <summary>ZMODEM 文件传输（CRC32、批量、文件名、ZRPOS 续传、超时重试、取消）。不包含 Kermit。</summary>
public sealed class ZModem
{
    public const byte ZPAD = (byte)'*', ZDLE = 0x18, ZDLEE = 0x58;
    public const byte ZBIN = (byte)'A', ZHEX = (byte)'B', ZBIN32 = (byte)'C';
    public const byte ZCRCE = (byte)'h', ZCRCG = (byte)'i', ZCRCQ = (byte)'j', ZCRCW = (byte)'k';
    public const byte CAN = 0x18, XON = 0x11, XOFF = 0x13, CR = 0x0D, LF = 0x0A;

    public const int ZRQINIT = 0, ZRINIT = 1, ZSINIT = 2, ZACK = 3, ZFILE = 4, ZSKIP = 5,
        ZNAK = 6, ZABORT = 7, ZFIN = 8, ZRPOS = 9, ZDATA = 10, ZEOF = 11, ZFERR = 12,
        ZCRC = 13, ZCHALLENGE = 14, ZCOMPL = 15, ZCAN = 16, ZFREECNT = 17, ZCOMMAND = 18, ZSTDERR = 19;

    public const int CANFDX = 0x01, CANOVIO = 0x02, CANFC32 = 0x20, ESCCTL = 0x40;
    public const int ZCBIN = 1, ZCRESUM = 0x80;

    public int MaxRetries { get; set; } = 10;
    public int HeaderTimeoutMs { get; set; } = 10_000;
    public int DataTimeoutMs { get; set; } = 10_000;
    public int PacketSize { get; set; } = 1024;
    public int TotalRetries { get; private set; }
    public event Action<TransferProgress>? Progress;

    private readonly IByteLink _link;
    private readonly List<int> _pushback = new();
    private bool _escCtl;
    private bool _useCrc32 = true;
    private int _cans;

    public ZModem(IByteLink link) => _link = link;

    public Task SendAsync(IReadOnlyList<TransferFile> files, CancellationToken ct) =>
        Task.Run(() => Send(files, ct), ct);

    public Task<List<TransferFile>> ReceiveAsync(CancellationToken ct) =>
        Task.Run(() => Receive(ct), ct);

    // ------------------------------------------------------------------
    // 发送
    // ------------------------------------------------------------------

    public void Send(IReadOnlyList<TransferFile> files, CancellationToken ct)
    {
        if (files == null || files.Count == 0) throw new TransferException("没有要发送的文件");
        TotalRetries = 0;
        _cans = 0;
        // 询问对方能力
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SendHexHeader(ZRQINIT, 0);
            if (!TryReadHeader(HeaderTimeoutMs, ct, out int typ, out int flags))
            {
                if (attempt >= MaxRetries) throw new TransferException("等待 ZRINIT 超时");
                TotalRetries++; Report("", 0, -1, "等待对方 ZRINIT…");
                continue;
            }
            if (typ == ZCAN || typ == ZABORT) throw new TransferException("对方取消");
            if (typ == ZRINIT) { ApplyZrinit(flags); break; }
            if (typ == ZFIN) { FinishSend(ct); return; }
        }

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            SendOneFile(file, ct);
        }
        FinishSend(ct);
    }

    private void ApplyZrinit(int flags)
    {
        // flags: ZF0 is in high byte packing — we store raw 4-byte header as int little-endian
        int zf0 = (flags >> 24) & 0xFF;
        _useCrc32 = (zf0 & CANFC32) != 0;
        _escCtl = (zf0 & ESCCTL) != 0;
    }

    private void SendOneFile(TransferFile file, CancellationToken ct)
    {
        string name = string.IsNullOrEmpty(file.Name) ? "file.bin" : file.Name.Replace('\\', '/');
        if (name.Contains('/')) name = name[(name.LastIndexOf('/') + 1)..];
        var info = Encoding.UTF8.GetBytes($"{name}\0{file.Data.Length} 0 100644 0 0 0\0");
        int pos = 0;
        bool accepted = false;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SendBinHeader(ZFILE, PackFlags(ZCBIN, ZCRESUM, 0, 0));
            SendDataPacket(info, 0, info.Length, ZCRCW, ct);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            bool resend = false;
            while (wait.ElapsedMilliseconds < HeaderTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                int left = HeaderTimeoutMs - (int)wait.ElapsedMilliseconds;
                if (left <= 0) break;
                if (!TryReadHeader(left, ct, out int typ, out int val))
                    break;
                if (typ == ZSKIP || typ == ZFERR) { Report(name, file.Data.Length, file.Data.Length, "已跳过"); return; }
                if (typ == ZCAN || typ == ZABORT) throw new TransferException("对方取消");
                if (typ == ZRINIT) continue; // 握手阶段多余的 ZRINIT，继续等 ZRPOS
                if (typ == ZRPOS || typ == ZACK)
                {
                    pos = (int)Math.Clamp((uint)val, 0, (uint)file.Data.Length);
                    accepted = true;
                    break;
                }
                if (typ == ZNAK) { resend = true; break; }
            }
            if (accepted) break;
            if (attempt >= MaxRetries) throw new TransferException("对方未确认文件：" + name);
            TotalRetries++;
            if (!resend && wait.ElapsedMilliseconds < 10) { /* 无响应 */ }
        }
        // 排空握手阶段多出来的 ZRPOS/ZRINIT，避免被数据阶段的短超时探测当成续传请求
        while (TryReadHeader(30, ct, out int typD, out int valD))
        {
            if (typD == ZRPOS || typD == ZACK)
                pos = (int)Math.Clamp((uint)valD, 0, (uint)file.Data.Length);
            else if (typD == ZCAN || typD == ZABORT) throw new TransferException("对方取消");
        }

        Report(name, pos, file.Data.Length, pos > 0 ? $"从 {pos} 续传" : "开始发送");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (pos >= file.Data.Length) break;
            SendBinHeader(ZDATA, pos);
            bool restart = false;
            while (pos < file.Data.Length)
            {
                ct.ThrowIfCancellationRequested();
                int chunk = Math.Min(PacketSize, file.Data.Length - pos);
                bool last = pos + chunk >= file.Data.Length;
                SendDataPacket(file.Data, pos, chunk, last ? ZCRCE : ZCRCG, ct);
                pos += chunk;
                Report(name, pos, file.Data.Length, null);
                // 全双工：对端可能随时发 ZRPOS 要求重定位
                if (TryReadHeader(40, ct, out int typ2, out int val2))
                {
                    if (typ2 == ZRPOS) { pos = (int)Math.Clamp((uint)val2, 0, (uint)file.Data.Length); TotalRetries++; restart = true; break; }
                    if (typ2 == ZCAN || typ2 == ZABORT) throw new TransferException("对方取消");
                }
                if (last) break;
            }
            if (!restart) break;
        }
        // ZEOF，等待 ZRINIT
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SendBinHeader(ZEOF, pos);
            if (!TryReadHeader(HeaderTimeoutMs, ct, out int typ, out int val))
            {
                if (attempt >= MaxRetries) throw new TransferException("等待 ZEOF 确认超时：" + name);
                TotalRetries++; continue;
            }
            if (typ == ZRPOS)
            {
                pos = (int)Math.Clamp((uint)val, 0, (uint)file.Data.Length);
                TotalRetries++;
                // 从新位置重发剩余
                while (pos < file.Data.Length)
                {
                    SendBinHeader(ZDATA, pos);
                    int chunk = Math.Min(PacketSize, file.Data.Length - pos);
                    bool last = chunk == file.Data.Length - pos;
                    SendDataPacket(file.Data, pos, chunk, last ? ZCRCE : ZCRCG, ct);
                    pos += chunk;
                    Report(name, pos, file.Data.Length, "重发");
                }
                continue;
            }
            if (typ == ZRINIT || typ == ZACK) { Report(name, file.Data.Length, file.Data.Length, "发送完成"); return; }
            if (typ == ZCAN || typ == ZABORT) throw new TransferException("对方取消");
            if (attempt >= MaxRetries) throw new TransferException("ZEOF 未被确认：" + name);
        }
    }

    private void FinishSend(CancellationToken ct)
    {
        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SendHexHeader(ZFIN, 0);
            if (TryReadHeader(HeaderTimeoutMs, ct, out int typ, out _) && typ == ZFIN)
            {
                _link.Write(new byte[] { (byte)'O', (byte)'O' });
                Report("", 0, 0, "会话结束");
                return;
            }
            TotalRetries++;
        }
        // 即使没收到 ZFIN 也结束
        _link.Write(new byte[] { (byte)'O', (byte)'O' });
    }

    // ------------------------------------------------------------------
    // 接收
    // ------------------------------------------------------------------

    public List<TransferFile> Receive(CancellationToken ct)
    {
        TotalRetries = 0;
        _cans = 0;
        var result = new List<TransferFile>();
        SendZrinit();

        string? curName = null;
        var cur = new List<byte>();
        int expected = 0;
        long announced = -1;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadHeader(HeaderTimeoutMs, ct, out int typ, out int val))
            {
                if (result.Count > 0 && curName == null) break;
                TotalRetries++;
                if (TotalRetries > MaxRetries * 3) throw new TransferException("等待 ZMODEM 帧超时");
                SendZrinit();
                continue;
            }
            switch (typ)
            {
                case ZRQINIT:
                case ZSINIT:
                    if (typ == ZSINIT) { TryReadDataPacket(DataTimeoutMs, ct, out _); SendBinHeader(ZACK, 0); }
                    SendZrinit();
                    break;
                case ZFILE:
                {
                    if (!TryReadDataPacket(DataTimeoutMs, ct, out var meta) || meta.Length == 0)
                    {
                        SendHexHeader(ZNAK, 0); TotalRetries++; break;
                    }
                    ParseFileInfo(meta, out curName, out announced);
                    cur = new List<byte>();
                    expected = 0;
                    // 若同名已收一部分（本实现仅内存，不续本地文件；测试通过 ZRPOS(0)）
                    SendHexHeader(ZRPOS, 0);
                    Report(curName ?? "", 0, announced, "开始接收");
                    break;
                }
                case ZDATA:
                {
                    if ((uint)val != (uint)expected)
                    {
                        SendHexHeader(ZRPOS, expected);
                        TotalRetries++;
                        TryReadDataPacket(DataTimeoutMs, ct, out _, allowMultiple: true);
                        break;
                    }
                    if (!TryReadDataPacket(DataTimeoutMs, ct, out _, allowMultiple: true, sink: cur))
                    {
                        TotalRetries++;
                        expected = cur.Count;
                        SendHexHeader(ZRPOS, expected);
                        break;
                    }
                    expected = cur.Count;
                    Report(curName ?? "", expected, announced, null);
                    break;
                }
                case ZEOF:
                    if ((uint)val != (uint)cur.Count)
                    {
                        SendHexHeader(ZRPOS, cur.Count);
                        TotalRetries++;
                        break;
                    }
                    result.Add(new TransferFile { Name = curName ?? $"zmodem_{result.Count + 1}.bin", Data = cur.ToArray() });
                    Report(curName ?? "", cur.Count, cur.Count, "接收完成");
                    curName = null; cur = new(); expected = 0; announced = -1;
                    SendZrinit();
                    break;
                case ZFIN:
                    SendHexHeader(ZFIN, 0);
                    // 可选读 OO
                    TryEatOo(ct);
                    Report("", 0, 0, "会话结束");
                    return result;
                case ZCAN:
                case ZABORT:
                    throw new TransferException("对方取消");
                case ZNAK:
                    SendZrinit();
                    break;
                case ZCOMMAND:
                    TryReadDataPacket(DataTimeoutMs, ct, out _);
                    SendHexHeader(ZCOMPL, 0);
                    break;
                default:
                    SendHexHeader(ZNAK, 0);
                    break;
            }
        }
        return result;
    }

    // Receive data with optional multi-subpacket until ZCRCE/ZCRCW; append to sink and keep expected in sync.
    // I'll implement TryReadDataPacket simpler: one subpacket, and a loop in ZDATA case.

    private void SendZrinit()
    {
        // ZF0 = CANFDX|CANOVIO|CANFC32 in byte 3, buffer size 0
        int flags = (CANFDX | CANOVIO | CANFC32) << 24;
        SendHexHeader(ZRINIT, flags);
    }

    private static void ParseFileInfo(byte[] meta, out string name, out long size)
    {
        int z = Array.IndexOf(meta, (byte)0);
        if (z < 0) { name = Encoding.UTF8.GetString(meta).Trim(); size = -1; return; }
        name = Encoding.UTF8.GetString(meta, 0, z);
        string rest = Encoding.ASCII.GetString(meta, z + 1, Math.Max(0, meta.Length - z - 1)).Trim();
        size = -1;
        if (rest.Length > 0)
        {
            var tok = rest.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length > 0 && long.TryParse(tok[0], out var n)) size = n;
        }
    }

    private void TryEatOo(CancellationToken ct)
    {
        for (int i = 0; i < 2; i++)
        {
            int b = InByte(500, ct);
            if (b != 'O' && b != 'o') return;
        }
    }

    // ------------------------------------------------------------------
    // 帧编解码
    // ------------------------------------------------------------------

    private static int PackFlags(int zf0, int zf1, int zf2, int zf3) => zf3 | (zf2 << 8) | (zf1 << 16) | (zf0 << 24);
    // little-endian position already is the int value

    private void SendHexHeader(int type, int value)
    {
        var body = HeaderBytes(type, value);
        var crc = Crc16(body);
        var payload = new byte[7];
        Array.Copy(body, payload, 5);
        payload[5] = (byte)(crc >> 8);
        payload[6] = (byte)crc;
        var buf = new List<byte> { ZPAD, ZPAD, ZDLE, ZHEX };
        foreach (var b in payload)
        {
            buf.Add(HexDigit(b >> 4));
            buf.Add(HexDigit(b & 0xF));
        }
        buf.Add(CR); buf.Add(LF);
        _link.Write(buf.ToArray());
    }

    private void SendBinHeader(int type, int value)
    {
        var body = HeaderBytes(type, value);
        var buf = new List<byte> { ZPAD, ZDLE, _useCrc32 ? ZBIN32 : ZBIN };
        foreach (var b in body) PutZdle(buf, b);
        if (_useCrc32)
        {
            uint c = Crc32(body);
            PutZdle(buf, (byte)c);
            PutZdle(buf, (byte)(c >> 8));
            PutZdle(buf, (byte)(c >> 16));
            PutZdle(buf, (byte)(c >> 24));
        }
        else
        {
            ushort c = Crc16(body);
            PutZdle(buf, (byte)(c >> 8));
            PutZdle(buf, (byte)c);
        }
        _link.Write(buf.ToArray());
    }

    private static byte[] HeaderBytes(int type, int value) =>
        new[] { (byte)type, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24) };

    private static byte HexDigit(int n) => (byte)(n < 10 ? '0' + n : 'a' + n - 10);

    private void PutZdle(List<byte> buf, byte c)
    {
        if (c == ZDLE || c == XON || c == XOFF || c == (byte)(XON | 0x80) || c == (byte)(XOFF | 0x80)
            || c == (byte)(ZDLE | 0x80) || (_escCtl && (c & 0x60) == 0))
        {
            buf.Add(ZDLE);
            buf.Add((byte)(c ^ 0x40));
        }
        else buf.Add(c);
    }

    private void SendDataPacket(byte[] data, int offset, int length, byte frameEnd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var buf = new List<byte>(length + 16);
        uint crc32 = 0xFFFFFFFF;
        ushort crc16 = 0;
        for (int i = 0; i < length; i++)
        {
            byte b = data[offset + i];
            PutZdle(buf, b);
            if (_useCrc32) crc32 = Crc32Update(crc32, b); else crc16 = Crc16Update(crc16, b);
        }
        buf.Add(ZDLE);
        buf.Add(frameEnd);
        if (_useCrc32)
        {
            crc32 = Crc32Update(crc32, frameEnd);
            crc32 = ~crc32;
            PutZdle(buf, (byte)crc32);
            PutZdle(buf, (byte)(crc32 >> 8));
            PutZdle(buf, (byte)(crc32 >> 16));
            PutZdle(buf, (byte)(crc32 >> 24));
        }
        else
        {
            crc16 = Crc16Update(crc16, frameEnd);
            PutZdle(buf, (byte)(crc16 >> 8));
            PutZdle(buf, (byte)crc16);
        }
        _link.Write(buf.ToArray());
    }

    private bool TryReadHeader(int timeoutMs, CancellationToken ct, out int type, out int value)
    {
        type = 0; value = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int pads = 0;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            int left = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (left <= 0) break;
            int b = InByte(Math.Min(left, 1000), ct);
            if (b < 0) continue;
            // ZDLE 与 CAN 同为 0x18：前面已有 ZPAD 时必须视为帧头，不能算作取消。
            if (b == ZPAD) { pads++; _cans = 0; continue; }
            if (b == ZDLE && pads > 0)
            {
                int fmt = InByte(Math.Min(1000, timeoutMs), ct);
                if (fmt < 0) { pads = 0; continue; }
                if (fmt == ZHEX) return ReadHexHeader(timeoutMs, ct, out type, out value);
                if (fmt == ZBIN || fmt == ZBIN32) return ReadBinHeader(fmt == ZBIN32, timeoutMs, ct, out type, out value);
                pads = 0;
                continue;
            }
            if (b == CAN)
            {
                if (++_cans >= 5) { type = ZCAN; return true; }
                continue;
            }
            _cans = 0;
            if (b != XON && b != XOFF && b != CR && b != LF) pads = 0;
        }
        return false;
    }

    private bool ReadHexHeader(int timeoutMs, CancellationToken ct, out int type, out int value)
    {
        type = 0; value = 0;
        var raw = new byte[7];
        for (int i = 0; i < 7; i++)
        {
            int hi = ReadHexNibble(timeoutMs, ct);
            int lo = ReadHexNibble(timeoutMs, ct);
            if (hi < 0 || lo < 0) return false;
            raw[i] = (byte)((hi << 4) | lo);
        }
        // eat CR LF (and optional XON)
        for (int i = 0; i < 3; i++)
        {
            int c = InByte(200, ct);
            if (c < 0 || (c != CR && c != LF && c != XON)) break;
        }
        ushort crc = (ushort)((raw[5] << 8) | raw[6]);
        if (Crc16(raw.AsSpan(0, 5)) != crc) return false;
        type = raw[0];
        value = raw[1] | (raw[2] << 8) | (raw[3] << 16) | (raw[4] << 24);
        return true;
    }

    private int ReadHexNibble(int timeoutMs, CancellationToken ct)
    {
        while (true)
        {
            int b = InByte(timeoutMs, ct);
            if (b < 0) return -1;
            if (b == XON || b == XOFF || b == CR || b == LF) continue;
            if (b >= '0' && b <= '9') return b - '0';
            if (b >= 'a' && b <= 'f') return b - 'a' + 10;
            if (b >= 'A' && b <= 'F') return b - 'A' + 10;
            return -1;
        }
    }

    private bool ReadBinHeader(bool crc32, int timeoutMs, CancellationToken ct, out int type, out int value)
    {
        type = 0; value = 0;
        var raw = new byte[5];
        for (int i = 0; i < 5; i++)
        {
            int b = ReadZdleByte(timeoutMs, ct, out _);
            if (b < 0) return false;
            raw[i] = (byte)b;
        }
        if (crc32)
        {
            var cbuf = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                int b = ReadZdleByte(timeoutMs, ct, out _);
                if (b < 0) return false;
                cbuf[i] = (byte)b;
            }
            uint got = (uint)(cbuf[0] | (cbuf[1] << 8) | (cbuf[2] << 16) | (cbuf[3] << 24));
            if (Crc32(raw) != got) return false;
        }
        else
        {
            int hi = ReadZdleByte(timeoutMs, ct, out _);
            int lo = ReadZdleByte(timeoutMs, ct, out _);
            if (hi < 0 || lo < 0) return false;
            if (Crc16(raw) != (ushort)((hi << 8) | lo)) return false;
        }
        type = raw[0];
        value = raw[1] | (raw[2] << 8) | (raw[3] << 16) | (raw[4] << 24);
        return true;
    }

    private int InByte(int timeoutMs, CancellationToken ct)
    {
        if (_pushback.Count > 0)
        {
            int b = _pushback[0];
            _pushback.RemoveAt(0);
            return b;
        }
        return _link.ReadByte(timeoutMs, ct);
    }

    private void Unread(IList<int> bytes)
    {
        _pushback.InsertRange(0, bytes);
    }

    /// <summary>在子包边界探测下一帧头（ZPAD…ZDLE+格式字节）。若找到则把字节退回并返回 header=true。</summary>
    private bool TryScanDataOrHeader(int timeoutMs, CancellationToken ct, out bool header)
    {
        header = false;
        var buf = new List<int>();
        int b = InByte(timeoutMs, ct);
        if (b < 0) return false;
        buf.Add(b);
        if (b != ZPAD) { Unread(buf); return true; }
        while (true)
        {
            int p = InByte(Math.Min(Math.Max(timeoutMs, 1), 200), ct);
            if (p < 0) { Unread(buf); return true; }
            buf.Add(p);
            if (p == ZPAD) continue;
            if (p == ZDLE)
            {
                int fmt = InByte(Math.Min(Math.Max(timeoutMs, 1), 200), ct);
                if (fmt < 0) { Unread(buf); return true; }
                buf.Add(fmt);
                if (fmt == ZHEX || fmt == ZBIN || fmt == ZBIN32)
                {
                    Unread(buf);
                    header = true;
                    return true;
                }
            }
            Unread(buf);
            return true;
        }
    }

    /// <summary>读一个数据子包。allowMultiple 时持续读到 ZCRCE/ZCRCW（ZCRCG/ZCRCQ 则继续）。遇到新帧头则退回并成功返回已收数据。</summary>
    private bool TryReadDataPacket(int timeoutMs, CancellationToken ct, out byte[] data, bool allowMultiple = false, int expectedStart = 0, List<byte>? sink = null, Action? onErr = null)
    {
        var acc = sink ?? new List<byte>();
        int startCount = acc.Count;
        data = Array.Empty<byte>();
        bool one = !allowMultiple;
        while (true)
        {
            if (!TryScanDataOrHeader(timeoutMs, ct, out bool header))
            {
                onErr?.Invoke();
                data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray();
                return false;
            }
            if (header)
            {
                data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray();
                return true;
            }
            var pkt = new List<byte>();
            uint crc32 = 0xFFFFFFFF;
            ushort crc16 = 0;
            int frame = -1;
            while (true)
            {
                int b = ReadZdleByte(timeoutMs, ct, out int special);
                if (b < 0) { onErr?.Invoke(); data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray(); return false; }
                if (special != 0)
                {
                    frame = special;
                    if (_useCrc32) crc32 = Crc32Update(crc32, (byte)special);
                    else crc16 = Crc16Update(crc16, (byte)special);
                    break;
                }
                pkt.Add((byte)b);
                if (_useCrc32) crc32 = Crc32Update(crc32, (byte)b);
                else crc16 = Crc16Update(crc16, (byte)b);
            }
            if (_useCrc32)
            {
                var cbuf = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    int b = ReadZdleByte(timeoutMs, ct, out _);
                    if (b < 0) { onErr?.Invoke(); data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray(); return false; }
                    cbuf[i] = (byte)b;
                }
                uint got = (uint)(cbuf[0] | (cbuf[1] << 8) | (cbuf[2] << 16) | (cbuf[3] << 24));
                if ((~crc32) != got) { onErr?.Invoke(); data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray(); return false; }
            }
            else
            {
                int hi = ReadZdleByte(timeoutMs, ct, out _);
                int lo = ReadZdleByte(timeoutMs, ct, out _);
                if (hi < 0 || lo < 0 || crc16 != (ushort)((hi << 8) | lo)) { onErr?.Invoke(); data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray(); return false; }
            }
            acc.AddRange(pkt);
            if (frame == ZCRCE || frame == ZCRCW || one) break;
        }
        data = sink == null ? acc.ToArray() : acc.Skip(startCount).ToArray();
        return true;
    }

    /// <summary>读一个 ZDLE 解码后的字节。若遇到帧结束符（ZCRCE 等），special 为其值且返回值无意义。</summary>
    private int ReadZdleByte(int timeoutMs, CancellationToken ct, out int special)
    {
        special = 0;
        while (true)
        {
            int b = InByte(timeoutMs, ct);
            if (b < 0) return -1;
            if (b == XON || b == XOFF) continue;
            if (b != ZDLE) { _cans = 0; return b; }
            int d = InByte(timeoutMs, ct);
            if (d < 0) return -1;
            if (d == ZCRCE || d == ZCRCG || d == ZCRCQ || d == ZCRCW) { special = d; return d; }
            if (d == CAN)
            {
                if (++_cans >= 5) throw new TransferException("对方取消（CAN）");
                continue;
            }
            _cans = 0;
            if (d == ZDLEE) return ZDLE;
            return d ^ 0x40;
        }
    }

    // ------------------------------------------------------------------
    // CRC / 探测
    // ------------------------------------------------------------------

    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data) crc = Crc16Update(crc, b);
        return crc;
    }

    public static ushort Crc16Update(ushort crc, byte b)
    {
        crc ^= (ushort)(b << 8);
        for (int i = 0; i < 8; i++)
            crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        return crc;
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data) crc = Crc32Update(crc, b);
        return ~crc;
    }

    public static uint Crc32Update(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private void Report(string name, long done, long total, string? msg) =>
        Progress?.Invoke(new TransferProgress { FileName = name, Done = done, Total = total, Retries = TotalRetries, Message = msg });

    /// <summary>检测缓冲里是否出现 ZMODEM 帧头（ZPAD ZPAD ZDLE 或 ZPAD ZDLE ZBIN）。</summary>
    public static bool LooksLikeHandshake(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length - 2; i++)
        {
            if (data[i] == ZPAD && data[i + 1] == ZPAD && data[i + 2] == ZDLE) return true;
            if (data[i] == ZPAD && data[i + 1] == ZDLE && (data[i + 2] == ZBIN || data[i + 2] == ZHEX || data[i + 2] == ZBIN32)) return true;
        }
        return false;
    }

    /// <summary>检测常见的 rz/sz 启动命令（对端在 shell 里敲了 rz）。</summary>
    public static bool LooksLikeRzCommand(ReadOnlySpan<byte> data)
    {
        // "rz\r" "rz\n" "rz -b\r"
        var s = Encoding.ASCII.GetString(data);
        if (s.Contains("rz\r") || s.Contains("rz\n") || s.Contains("rz -")) return true;
        return false;
    }
}
