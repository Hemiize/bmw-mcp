namespace BmwMcp.Relay;

/// <summary>FT232R register encodings shared by the Android USB driver (testable on any platform).</summary>
public static class FtdiProtocol
{
    /// <summary>Baud divisor: 3 MHz / baud in 1/8 steps, sub-integer part encoded as in ftdi_sio / libftdi.</summary>
    public static (int Value, int Index) BaudDivisor(int baud)
    {
        int[] fracCode = [0, 3, 2, 4, 1, 5, 6, 7];
        int div8 = (int)Math.Round(3_000_000.0 * 8 / baud);
        int integer = div8 >> 3, frac = div8 & 7;
        int enc = integer | (fracCode[frac] << 14);
        return (enc & 0xFFFF, (enc >> 16) & 0xFFFF);
    }

    /// <summary>Actual baud rate the chip produces for a requested rate.</summary>
    public static double ActualBaud(int baud)
    {
        int div8 = (int)Math.Round(3_000_000.0 * 8 / baud);
        return 3_000_000.0 * 8 / div8;
    }

    /// <summary>SIO_SET_DATA value: 8 data bits, parity in bits 8-10, 1 stop bit, break in bit 14.</summary>
    /// FTDI numbers parity 0 none, 1 odd, 2 even, 3 mark, 4 space; the Deep OBD protocol (and <see cref="UartParity"/>) has odd/even the other way round.
    public static int DataValue(UartParity parity, bool brk = false)
    {
        int ftdiParity = parity switch
        {
            UartParity.Odd => 1,
            UartParity.Even => 2,
            UartParity.Mark => 3,
            UartParity.Space => 4,
            _ => 0,
        };
        return 8 | (ftdiParity << 8) | (brk ? 0x4000 : 0);
    }
}
