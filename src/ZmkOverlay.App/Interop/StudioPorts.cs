using System.IO;
using System.IO.Ports;
using Microsoft.Win32;
using ZmkOverlay.Core.Studio;

namespace ZmkOverlay.App.Interop;

/// <summary>ZMK Studio の通信に答えたキーボード。</summary>
internal sealed record StudioKeyboard(string Port, string Name, string SerialNumber);

/// <summary>
/// ZMK Studio の USB の口（CDC ACM のシリアルポート）を探す。
///
/// ZMK のキーボードは既定で VID 0x1D50 / PID 0x615E を名乗る。1 台が複数のポートを出すことがある
/// （Pyuron の右手は Zephyr のログ用と ZMK Studio 用の 2 つ）ので、番号では決めず、
/// それぞれに名前を尋ねて答えたものを使う。名前を尋ねる依頼はアンロック不要で、何も変えない。
/// ZMK 以外の機器には何も送らない。
/// </summary>
internal static class StudioPorts
{
    private const string ZmkUsbId = "VID_1D50&PID_615E";

    /// <summary>名前を尋ねたときに待つ長さ。ログ用のポートは答えないので、ここで切り上げる。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1200);

    public static (List<StudioKeyboard> Found, List<string> Busy) Find(CancellationToken cancel)
    {
        var found = new List<StudioKeyboard>();
        var busy = new List<string>();

        foreach (var port in CandidatePorts())
        {
            cancel.ThrowIfCancellationRequested();

            try
            {
                using var connection = SerialStudioConnection.Open(port);
                var (name, serial) = new StudioClient(connection, ProbeTimeout).GetDeviceInfo(cancel);
                found.Add(new StudioKeyboard(port, name, Convert.ToHexString(serial)));
            }
            catch (UnauthorizedAccessException)
            {
                busy.Add(port);   // ほかのアプリ（ブラウザの ZMK Studio など）が開いている
            }
            catch (Exception ex) when (ex is StudioException or IOException or TimeoutException or InvalidOperationException)
            {
                // ログ用のポートなど。ZMK Studio ではない。
            }
        }

        return (found, busy);
    }

    /// <summary>
    /// いまある ZMK の USB 機器のシリアルポート。レジストリの機器の記録（管理者権限なしで読める）から
    /// VID / PID が ZMK のものを拾い、いま存在するポートに絞る。
    /// </summary>
    private static List<string> CandidatePorts()
    {
        var present = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ports = new List<string>();

        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb is null) return ports;

            foreach (var device in usb.GetSubKeyNames())
            {
                if (!device.StartsWith(ZmkUsbId, StringComparison.OrdinalIgnoreCase)) continue;

                using var deviceKey = usb.OpenSubKey(device);
                if (deviceKey is null) continue;

                foreach (var instance in deviceKey.GetSubKeyNames())
                {
                    using var parameters = deviceKey.OpenSubKey(instance + @"\Device Parameters");
                    if (parameters?.GetValue("PortName") is string port && present.Contains(port) && !ports.Contains(port))
                        ports.Add(port);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // 読めなければ候補なし。
        }

        return ports;
    }
}

/// <summary>シリアルポート越しの ZMK Studio の接続。</summary>
internal sealed class SerialStudioConnection : IStudioConnection
{
    private readonly SerialPort _port;

    private SerialStudioConnection(SerialPort port) => _port = port;

    public static SerialStudioConnection Open(string portName)
    {
        // USB の CDC ACM なので速度は意味を持たない。DTR を立てないと送ってこない機器がある。
        var port = new SerialPort(portName, 115200) { DtrEnable = true, RtsEnable = true, WriteTimeout = 2000 };
        port.Open();
        return new SerialStudioConnection(port);
    }

    public void Write(byte[] data) => _port.Write(data, 0, data.Length);

    public int Read(byte[] buffer, int timeoutMs)
    {
        _port.ReadTimeout = Math.Max(1, timeoutMs);

        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public void Dispose() => _port.Dispose();
}
