using System;
using System.Collections.Generic;
using System.Text;

namespace SerialTool.Features;

/// <summary>经典 HEX 转储：偏移 | 十六进制字节 | ASCII。选择映射与复制。不依赖 WPF。</summary>
public static class HexDump
{
    public const int Width = 16;

    public static int LineCount(int length) => length <= 0 ? 0 : (length + Width - 1) / Width;

    public static string AsciiChar(byte b) => b >= 0x20 && b < 0x7F ? ((char)b).ToString() : ".";

    /// <summary>格式化一行。offset 为该行首字节的绝对偏移；data[index..] 为内容。</summary>
    public static string FormatLine(long offset, byte[] data, int index, int count)
    {
        var sb = new StringBuilder(80);
        sb.Append(offset.ToString("X8")).Append("  ");
        for (int i = 0; i < Width; i++)
        {
            if (i == 8) sb.Append(' ');
            if (i < count) sb.Append(data[index + i].ToString("X2")).Append(' ');
            else sb.Append("   ");
        }
        sb.Append(" |");
        for (int i = 0; i < Width; i++)
        {
            if (i < count) sb.Append(AsciiChar(data[index + i]));
            else sb.Append(' ');
        }
        sb.Append('|');
        return sb.ToString();
    }

    public static string Format(byte[] data, int start = 0, int length = -1, long baseOffset = 0)
    {
        if (data == null || data.Length == 0 || length == 0) return "";
        if (start < 0) start = 0;
        if (start >= data.Length) return "";
        if (length < 0 || start + length > data.Length) length = data.Length - start;
        var sb = new StringBuilder(LineCount(length) * 80);
        for (int i = 0; i < length; i += Width)
        {
            int n = Math.Min(Width, length - i);
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(FormatLine(baseOffset + start + i, data, start + i, n));
        }
        return sb.ToString();
    }

    /// <summary>一行文本里，从字符列 col（0 起）映射到该行的字节下标（0..Width-1），点在空白上则取最近的字节。返回 -1 表示偏移列。</summary>
    public static int ColumnToByte(int col)
    {
        // 00000000  HH HH HH HH HH HH HH HH  HH HH HH HH HH HH HH HH  |ASCII...........|
        // 0        8 10 ...
        // offset: 0-7, then 2 spaces (8-9), hex starts at 10
        // each byte is 3 cols ("XX "), after 8 bytes an extra space (col 10+8*3=34, extra at 34)
        if (col < 10) return -1;
        const int hexStart = 10;
        const int midGapAt = 10 + 8 * 3; // 34, the extra space
        const int hexEnd = midGapAt + 1 + 8 * 3; // 59
        const int asciiAt = 62;
        if (col >= asciiAt && col < asciiAt + Width) return col - asciiAt;
        if (col >= hexStart && col < hexEnd)
        {
            int c = col - hexStart;
            if (c >= 8 * 3) c--; // skip the mid gap
            int idx = c / 3;
            if (idx >= Width) idx = Width - 1;
            return idx;
        }
        if (col >= hexEnd && col < asciiAt) return Width - 1;
        return -1;
    }

    /// <summary>字节下标（相对一行）→ HEX 区起始列、ASCII 列。</summary>
    public static (int hexCol, int asciiCol) ByteToColumns(int index)
    {
        index = Math.Clamp(index, 0, Width - 1);
        int hex = 10 + index * 3 + (index >= 8 ? 1 : 0);
        return (hex, 62 + index);
    }

    /// <summary>将视图中的 [line, col] 选区映射为数据字节区间 [start, start+len)。</summary>
    public static (int start, int length) SelectionToBytes(int line1, int col1, int line2, int col2, int dataLength)
    {
        if (dataLength <= 0) return (0, 0);
        Normalize(ref line1, ref col1, ref line2, ref col2);
        int b1 = LineColToOffset(line1, col1, dataLength, start: true);
        int b2 = LineColToOffset(line2, col2, dataLength, start: false);
        if (b2 < b1) (b1, b2) = (b2, b1);
        int end = Math.Min(dataLength, b2 + 1);
        b1 = Math.Clamp(b1, 0, dataLength);
        end = Math.Max(b1, end);
        return (b1, end - b1);
    }

    private static void Normalize(ref int l1, ref int c1, ref int l2, ref int c2)
    {
        if (l1 > l2 || (l1 == l2 && c1 > c2)) { (l1, l2) = (l2, l1); (c1, c2) = (c2, c1); }
    }

    private static int LineColToOffset(int line, int col, int dataLength, bool start)
    {
        int lines = LineCount(dataLength);
        line = Math.Clamp(line, 0, Math.Max(0, lines - 1));
        int b = ColumnToByte(col);
        int rowStart = line * Width;
        int rowBytes = Math.Min(Width, dataLength - rowStart);
        if (rowBytes < 0) return dataLength;
        if (b < 0) return start ? rowStart : rowStart; // offset column: start of line
        if (b >= rowBytes) b = rowBytes - 1;
        if (b < 0) b = 0;
        return rowStart + b;
    }

    public static string CopyHex(byte[] data, int start, int length)
    {
        if (data == null || start < 0 || length <= 0 || start >= data.Length) return "";
        length = Math.Min(length, data.Length - start);
        var sb = new StringBuilder(length * 3);
        for (int i = 0; i < length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[start + i].ToString("X2"));
        }
        return sb.ToString();
    }

    public static string CopyAscii(byte[] data, int start, int length, Encoding? enc = null)
    {
        if (data == null || start < 0 || length <= 0 || start >= data.Length) return "";
        length = Math.Min(length, data.Length - start);
        enc ??= Encoding.Latin1;
        return enc.GetString(data, start, length);
    }

    /// <summary>把环形/上限缓冲追加字节：超过 cap 时丢掉最旧的完整行（16 字节对齐）。返回被丢掉的字节数。</summary>
    public static int AppendCapped(List<byte> buf, byte[] data, int cap)
    {
        if (data.Length == 0) return 0;
        buf.AddRange(data);
        if (buf.Count <= cap) return 0;
        int over = buf.Count - cap;
        int drop = ((over + Width - 1) / Width) * Width;
        if (drop > buf.Count) drop = buf.Count;
        buf.RemoveRange(0, drop);
        return drop;
    }
}
