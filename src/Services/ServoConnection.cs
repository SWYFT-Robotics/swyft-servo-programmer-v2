using System.Diagnostics;
using System.IO.Ports;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Swyft.ServoProgrammer.Models;
using Swyft.ServoProgrammer.Protocol;

namespace Swyft.ServoProgrammer.Services;

/// <summary>A COM port together with its Windows friendly name (e.g. "Silicon Labs CP210x ... (COM3)").</summary>
public sealed record SerialPortInfo(string Name, string Description);

/// <summary>
/// Thin wrapper around <see cref="SerialPort"/> implementing the request/response
/// transaction used by the servo over a single-wire half-duplex UART link.
/// </summary>
public sealed class ServoConnection : IDisposable
{
    private readonly object _gate = new();
    private SerialPort? _port;
    private int _appliedBaud;

    public bool IsOpen
    {
        get { lock (_gate) { return _port is { IsOpen: true }; } }
    }

    public string? PortName
    {
        get { lock (_gate) { return _port?.PortName; } }
    }

    public static string[] GetPortNames() => SerialPort.GetPortNames();

    /// <summary>
    /// Returns the available COM ports with their Windows friendly names, queried via WMI. Unlike
    /// <see cref="GetPortNames"/>, this lets us recognise USB-to-UART adapters by name without having
    /// to open each port (opening/closing arbitrary ports is unreliable with System.IO.Ports).
    /// </summary>
    public static IReadOnlyList<SerialPortInfo> DescribePorts()
    {
        var available = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
        var result = new List<SerialPortInfo>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%(COM%)'");
            foreach (var device in searcher.Get())
            {
                var name = device["Name"]?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;

                var match = Regex.Match(name, @"\((COM\d+)\)");
                if (!match.Success) continue;

                var port = match.Groups[1].Value;
                available.Remove(port);
                result.Add(new SerialPortInfo(port, name));
            }
        }
        catch
        {
            // WMI can be unavailable or slow on some systems; fall back to bare port names below.
        }

        // Include any ports WMI didn't describe so nothing is hidden from the user.
        foreach (var port in available)
            result.Add(new SerialPortInfo(port, port));

        return result;
    }

    public void Open(string portName, SerialSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(settings);

        lock (_gate)
        {
            Close_NoLock();

            var port = new SerialPort(portName, settings.BaudRate, settings.Parity, settings.DataBits, settings.StopBits)
            {
                Handshake = Handshake.None,
                ReadTimeout = settings.ResponseTimeoutMs,
                WriteTimeout = 1000
            };
            port.Open();
            port.DiscardInBuffer();
            port.DiscardOutBuffer();
            _port = port;
            _appliedBaud = settings.BaudRate;
        }
    }

    /// <summary>
    /// Switches the open port to <paramref name="baudRate"/> when it is not already there.
    /// Used to retry a Nano that only answers at <see cref="SerialSettings.V1BaudRate"/>
    /// without closing the handle (closing a <see cref="SerialPort"/> can stall).
    /// </summary>
    public void EnsureBaudRate(int baudRate)
    {
        lock (_gate)
        {
            if (_port is not { IsOpen: true } port)
                throw new InvalidOperationException("The serial port is not open.");
            if (_appliedBaud == baudRate) return;

            port.BaudRate = baudRate;
            _appliedBaud = baudRate;
            port.DiscardInBuffer();
            port.DiscardOutBuffer();
        }
    }

    public void Close()
    {
        lock (_gate) { Close_NoLock(); }
    }

    private void Close_NoLock()
    {
        if (_port is null) return;
        try
        {
            if (_port.IsOpen) _port.Close();
        }
        catch
        {
            // Ignore errors while closing a possibly-unplugged adapter.
        }
        finally
        {
            _port.Dispose();
            _port = null;
        }
    }

    /// <summary>
    /// Sends a frame and reads back exactly <see cref="ServoProtocol.FrameLength"/> reply bytes.
    /// Runs on a background thread so the UI stays responsive.
    /// </summary>
    public Task<byte[]> TransactAsync(byte[] frame, SerialSettings settings, CancellationToken cancellationToken = default)
        => Task.Run(() => Transact(frame, settings, cancellationToken), cancellationToken);

    /// <summary>Synchronous request/response transaction. Call from a background thread.</summary>
    public byte[] Transact(byte[] frame, SerialSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(settings);

        lock (_gate)
        {
            if (_port is not { IsOpen: true })
                throw new InvalidOperationException("The serial port is not open.");

            _port.DiscardInBuffer();
            _port.DiscardOutBuffer();
            _port.Write(frame, 0, frame.Length);

            // The shared wire echoes our request. A fixed sleep followed by DiscardInBuffer
            // also deletes a reply that arrived during the sleep — the Nano answers in well
            // under the old 80 ms window, so the read then timed out. V1 never does that: it
            // polls the receive queue (20 ms timer at VA 0x403CCF) and scans for a checksummed
            // frame. Do the same: keep every byte and skip the echoed request.
            if (settings.SingleWireEcho)
                return ReadResponseFrame(_port, frame, settings.ResponseTimeoutMs, cancellationToken);

            return ReadExact(_port, ServoProtocol.FrameLength, settings.ResponseTimeoutMs, cancellationToken);
        }
    }

    private static byte[] ReadResponseFrame(SerialPort port, byte[] request, int timeoutMs, CancellationToken cancellationToken)
    {
        var rx = new byte[512];
        int count = 0;
        var scratch = new byte[256];
        var sw = Stopwatch.StartNew();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0)
                break;

            // V1's servo timer polls every 20 ms (SetTimer elapse 0x14).
            port.ReadTimeout = Math.Min(remaining, 20);
            try
            {
                int n = port.Read(scratch, 0, scratch.Length);
                if (n > 0)
                {
                    if (count + n > rx.Length)
                    {
                        // Keep the tail. A frame is 20 bytes, so 64 bytes is enough to finish
                        // a frame that was split across the discard point.
                        int keep = Math.Min(count, 64);
                        Buffer.BlockCopy(rx, count - keep, rx, 0, keep);
                        count = keep;
                    }

                    Buffer.BlockCopy(scratch, 0, rx, count, n);
                    count += n;
                }
            }
            catch (TimeoutException)
            {
                // No bytes this poll. Keep waiting until the overall timeout.
            }

            if (ServoProtocol.TryFindResponseFrame(rx.AsSpan(0, count), request, out int offset))
            {
                var reply = new byte[ServoProtocol.FrameLength];
                Buffer.BlockCopy(rx, offset, reply, 0, reply.Length);
                return reply;
            }
        }

        throw new TimeoutException(
            $"Timed out waiting for a {ServoProtocol.FrameLength}-byte servo frame ({DescribeReceived(rx, count)}).");
    }

    private static string DescribeReceived(byte[] data, int count)
    {
        if (count <= 0) return "received 0 bytes";

        int n = Math.Min(count, 48);
        var sb = new StringBuilder(n * 3 + 16);
        sb.Append("received ").Append(count).Append(count == 1 ? " byte: " : " bytes: ");
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }

        if (count > n) sb.Append(" ...");
        return sb.ToString();
    }

    private static byte[] ReadExact(SerialPort port, int count, int timeoutMs, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        int read = 0;
        var sw = Stopwatch.StartNew();

        while (read < count)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new TimeoutException($"Timed out waiting for a {count}-byte reply (received {read}).");

            port.ReadTimeout = remaining;
            try
            {
                int n = port.Read(buffer, read, count - read);
                if (n > 0) read += n;
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"Timed out waiting for a {count}-byte reply (received {read}).");
            }
        }

        return buffer;
    }

    public void Dispose() => Close();
}
