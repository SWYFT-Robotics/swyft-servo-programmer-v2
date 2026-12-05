using Swyft.ServoProgrammer.Models;
using Swyft.ServoProgrammer.Protocol;
using Swyft.ServoProgrammer.Services;

// Frame-scanner and baud-pair tests for the Nano fix. No serial hardware required.
// Run: dotnet run --project tests/ProtocolTests.csproj

var failed = 0;

void Check(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"  ok  {name}");
        return;
    }

    failed++;
    Console.WriteLine($"FAIL  {name}");
}

byte[] ReadReply(ServoParameters p)
{
    // BuildWriteFrame sets the write-request bit. A read reply uses the read-valid bit instead,
    // so overwrite the flags and recompute the checksum the same way the servo does.
    var frame = ServoProtocol.BuildWriteFrame(p);
    frame[3] = (byte)(ServoProtocol.FlagReadValid
        | (p.DirectionReverse ? ServoProtocol.FlagDirectionReverse : 0)
        | (p.StallProtection ? ServoProtocol.FlagStallProtection : 0)
        | (p.SoftStart ? ServoProtocol.FlagSoftStart : 0));
    frame[18] = ServoProtocol.ComputeChecksum(frame);
    return frame;
}

Console.WriteLine("read request");
{
    var read = ServoProtocol.BuildReadFrame();
    Check(read.Length == 20, "read frame is 20 bytes");
    Check(read[0] == 0x55 && read[19] == 0xAA, "read frame header and footer");
    Check(read.Skip(1).Take(18).All(b => b == 0), "read payload and checksum are zero, matching a fresh V1 dialog");
    Check(ServoProtocol.IsValidFrame(read), "zero read frame is checksum-valid, so it must be skipped as an echo");
}

Console.WriteLine("write flags match V1");
{
    var bare = ServoProtocol.BuildWriteFrame(new ServoParameters());
    Check(bare[3] == ServoProtocol.FlagWriteRequest, "write with no options sets only the write-request bit");

    var all = ServoProtocol.BuildWriteFrame(new ServoParameters
    {
        DirectionReverse = true,
        StallProtection = true,
        SoftStart = true
    });
    Check(all[3] == (ServoProtocol.FlagWriteRequest | ServoProtocol.FlagDirectionReverse
            | ServoProtocol.FlagStallProtection | ServoProtocol.FlagSoftStart),
        "write ORs direction, stall and ramp onto the write-request bit");
    Check(ServoProtocol.IsValidFrame(all), "write frame checksum covers the flag byte");
}

Console.WriteLine("echo then reply");
{
    var request = ServoProtocol.BuildReadFrame();
    var reply = ReadReply(new ServoParameters
    {
        Torque = 19,
        IntegralProportion = 13,
        Brake = 47,
        MinPulse = 500,
        MaxPulse = 2500,
        Center = 1500,
        Sensitivity = 5,
        MaxDuty = 400,
        BigAngle = 111,
        SmallAngle = 111,
        DirectionReverse = true,
        StallProtection = true,
        SoftStart = true
    });

    var echoed = request.Concat(reply).ToArray();
    var found = ServoProtocol.TryFindResponseFrame(echoed, request, out int offset);
    Check(found && offset == 20,
        "a fast reply sitting right behind the echo is returned, not the echo");
    var parsedOk = found
        && ServoProtocol.TryParseReadReply(echoed.AsSpan(offset, 20).ToArray(), out var parsed)
        && parsed.MinPulse == 500 && parsed.MaxPulse == 2500 && parsed.Center == 1500
        && parsed.Torque == 19 && parsed.DirectionReverse && parsed.StallProtection && parsed.SoftStart;
    Check(parsedOk, "the frame after the echo parses as the servo parameters");

    // What the old reader did: take the first 20 bytes after a blind discard failed to run.
    Check(!ServoProtocol.TryParseReadReply(echoed.AsSpan(0, 20).ToArray(), out _),
        "the echoed request itself is not a read reply");

    Check(!ServoProtocol.TryFindResponseFrame(request, request, out _),
        "echo alone is not a response; the reader keeps waiting");

    var prefixed = new byte[] { 0x00, 0xFF, 0x55 }.Concat(reply).ToArray();
    Check(ServoProtocol.TryFindResponseFrame(prefixed, request, out int at) && at == 3,
        "a reply is found after a short run of garbage");

    var partial = reply.AsSpan(0, 19).ToArray();
    Check(!ServoProtocol.TryFindResponseFrame(partial, request, out _),
        "a partial frame is not accepted");

    var corrupt = (byte[])reply.Clone();
    corrupt[1] ^= 0xFF;
    Check(!ServoProtocol.IsValidFrame(corrupt), "a flipped payload byte breaks the checksum");
    Check(!ServoProtocol.TryFindResponseFrame(corrupt, request, out _),
        "a checksum failure is not treated as the reply");
}

Console.WriteLine("baud pair");
{
    Check(SerialSettings.V1BaudRate == 0x1B1FC, "V1 baud constant is the 0x1B1FC immediate from the DCB write");
    Check(SerialSettings.AlternateProbeBaud(SerialSettings.StandardBaudRate) == SerialSettings.V1BaudRate,
        "a 115200 miss retries at 111100");
    Check(SerialSettings.AlternateProbeBaud(SerialSettings.V1BaudRate) == SerialSettings.StandardBaudRate,
        "a 111100 miss retries at 115200");
    Check(SerialSettings.AlternateProbeBaud(9600) is null, "an explicitly chosen other baud is not overridden");
    Check(new SerialSettings().BaudRate == SerialSettings.StandardBaudRate,
        "the default stays 115200 so an already-working positional servo is probed first");
}

Console.WriteLine(failed == 0 ? "All checks passed." : $"{failed} check(s) failed.");
return failed == 0 ? 0 : 1;
