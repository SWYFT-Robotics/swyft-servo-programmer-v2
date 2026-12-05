using System.IO.Ports;

namespace Swyft.ServoProgrammer.Services;

/// <summary>
/// Serial port configuration. 8 data bits, no parity, two stop bits (8-N-2), half-duplex on a
/// single signal wire. The larger positional servo answers at <see cref="StandardBaudRate"/>.
/// V1 opens the port at <see cref="V1BaudRate"/>; that is the rate the Nano answers at.
/// </summary>
public sealed class SerialSettings
{
    /// <summary>
    /// Baud V1 writes into the DCB (<c>mov dword ptr [ebp-0x9C], 0x1B1FC</c> at VA 0x401359).
    /// 111100 is within 0.01% of the 111111 baud an 8 MHz UART produces in double-speed mode
    /// (8e6 / 72). 115200 is about 3.5% faster, which the Nano does not tolerate.
    /// </summary>
    public const int V1BaudRate = 111100;

    /// <summary>Baud the larger positional servo uses, and V2's historical default.</summary>
    public const int StandardBaudRate = 115200;

    public int BaudRate { get; set; } = StandardBaudRate;
    public int DataBits { get; set; } = 8;
    public Parity Parity { get; set; } = Parity.None;
    public StopBits StopBits { get; set; } = StopBits.Two;

    /// <summary>
    /// When true, bytes we transmit are echoed back on the shared single wire. The reader skips
    /// that echoed request and waits for the servo's own frame. It must not discard the receive
    /// buffer on a timer: the Nano replies inside the old 80 ms window, and that discard threw
    /// the reply away.
    /// </summary>
    public bool SingleWireEcho { get; set; } = true;

    /// <summary>Maximum time (ms) to wait for a complete reply frame.</summary>
    public int ResponseTimeoutMs { get; set; } = 600;

    /// <summary>
    /// The other baud to try when <paramref name="baudRate"/> produces no servo frame.
    /// Only the V1 rate and the standard rate are paired; any other selection is left alone.
    /// </summary>
    public static int? AlternateProbeBaud(int baudRate) => baudRate switch
    {
        StandardBaudRate => V1BaudRate,
        V1BaudRate => StandardBaudRate,
        _ => null
    };
}
