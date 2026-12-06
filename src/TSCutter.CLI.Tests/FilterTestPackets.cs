using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.CLI.Tests;

internal static class FilterTestPackets
{
    internal static byte[] Pat(params (int Program, int PmtPid)[] programs) =>
        WithCrc(0x00, 1, 0, programs.SelectMany(item => new[]
        {
            (byte)(item.Program >> 8), (byte)item.Program, (byte)(0xE0 | (item.PmtPid >> 8)), (byte)item.PmtPid
        }).ToArray());

    internal static byte[] Pmt(int program, int version, int pcrPid, params (byte Type, int Pid)[] streams) =>
        WithCrc(0x02, program, version, [(byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0x00,
            .. streams.SelectMany(item => new[] { item.Type, (byte)(0xE0 | (item.Pid >> 8)), (byte)item.Pid, (byte)0xF0, (byte)0x00 })]);

    private static byte[] WithCrc(byte tableId, int extension, int version, byte[] body)
    {
        var length = 5 + body.Length + 4;
        byte[] section = [tableId, (byte)(0xB0 | (length >> 8)), (byte)length, (byte)(extension >> 8), (byte)extension,
            (byte)(0xC1 | (version << 1)), 0, 0, .. body, 0, 0, 0, 0];
        TsPsiCrc.Write(section);
        return section;
    }

    internal static byte[] Section(int pid, byte[] section, int counter)
    {
        var packet = Enumerable.Repeat((byte)0xFF, 188).ToArray();
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (counter & 0x0F));
        packet[4] = 0;
        section.CopyTo(packet, 5);
        return packet;
    }
}
