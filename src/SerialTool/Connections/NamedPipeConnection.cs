using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using SerialTool.Features;

namespace SerialTool;

/// <summary>
/// Windows 命名管道客户端（例如 \\.\pipe\vmware 或 COM 仿真管道）。在非 Windows 上构造会抛出 PlatformNotSupportedException。
/// </summary>
public sealed class NamedPipeConnection : ConnectionBase
{
    private readonly NamedPipeClientStream _pipe;
    private readonly string _name;
    private Thread? _reader;

    private NamedPipeConnection(NamedPipeClientStream pipe, string name, ConcurrentQueue<DataChunk>? output) : base(output)
    {
        _pipe = pipe;
        _name = name;
    }

    public string PipeName => _name;
    public override ConnectionKind Kind => ConnectionKind.NamedPipe;
    public override string Name => NamedPipeUtil.DisplayName(_name);

    public static async Task<NamedPipeConnection> ConnectAsync(string path, ConcurrentQueue<DataChunk>? output, int timeoutMs = 3000, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("命名管道连接仅在 Windows 上可用（常用于虚拟机控制台）。");
        string name = NamedPipeUtil.NormalizeName(path);
        if (!NamedPipeUtil.IsValidName(name)) throw new ArgumentException("命名管道名称无效：" + path);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(Math.Max(200, timeoutMs), ct).ConfigureAwait(false);
        }
        catch
        {
            try { pipe.Dispose(); } catch { /* ignore */ }
            throw;
        }
        return new NamedPipeConnection(pipe, name, output);
    }

    /// <summary>测试用：挂接到已连接的管道流。</summary>
    public static NamedPipeConnection FromStream(NamedPipeClientStream pipe, string name, ConcurrentQueue<DataChunk>? output) =>
        new(pipe, NamedPipeUtil.NormalizeName(name), output);

    protected override void StartReading()
    {
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "PipeReader" };
        _reader.Start();
    }

    private void ReadLoop()
    {
        var buf = new byte[64 * 1024];
        while (!Stopping)
        {
            int n;
            try
            {
                n = _pipe.Read(buf, 0, buf.Length);
            }
            catch (Exception ex)
            {
                if (Stopping) break;
                Fault("命名管道读取出错，已断开：" + ex.Message);
                break;
            }
            if (n <= 0)
            {
                if (Stopping) break;
                Fault("命名管道已关闭");
                break;
            }
            var data = new byte[n];
            Buffer.BlockCopy(buf, 0, data, 0, n);
            OnReceived(data);
        }
    }

    protected override bool WriteCore(byte[] data, out string? target)
    {
        target = null;
        _pipe.Write(data, 0, data.Length);
        _pipe.Flush();
        return true;
    }

    protected override void CloseCore()
    {
        try { _pipe.Dispose(); } catch { /* ignore */ }
    }

    protected override void JoinReaders()
    {
        try { _reader?.Join(2000); } catch { /* ignore */ }
    }
}
