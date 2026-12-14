using System.Net;
using System.Text;
using AirBridge.Core.Dacp;

namespace AirBridge.Core.Tests;

public class DacpMdnsTests
{
    [Fact]
    public void ParsesPtrSrvAndAddressRecords()
    {
        var ptr = BuildRecord(
            "_dacp._tcp.local",
            12,
            BuildName("iTunes_Ctrl_ABC123._dacp._tcp.local"));

        var srvData = new MemoryStream();
        WriteUInt16(srvData, 0);
        WriteUInt16(srvData, 0);
        WriteUInt16(srvData, 60681);
        WriteName(srvData, "iPhone.local");
        var srv = BuildRecord("iTunes_Ctrl_ABC123._dacp._tcp.local", 33, srvData.ToArray());

        var address = BuildRecord("iPhone.local", 1, new byte[] { 192, 168, 0, 15 });
        var packet = BuildPacket(ptr, srv, address);

        var records = MdnsPacket.Parse(packet);

        Assert.Equal(3, records.Count);
        Assert.Equal("_dacp._tcp.local", records[0].Name);
        Assert.Equal(MdnsRecordType.Pointer, records[0].Type);
        Assert.Equal("iTunes_Ctrl_ABC123._dacp._tcp.local", records[0].Target);
        Assert.Equal(60681, records[1].Port);
        Assert.Equal("iPhone.local", records[1].Target);
        Assert.Equal(IPAddress.Parse("192.168.0.15"), records[2].Address);
    }

    [Fact]
    public void ResolvesCompressedNames()
    {
        using var packet = new MemoryStream();
        WriteUInt16(packet, 0);
        WriteUInt16(packet, 0x8400);
        WriteUInt16(packet, 1);
        WriteUInt16(packet, 1);
        WriteUInt16(packet, 0);
        WriteUInt16(packet, 0);

        const int questionNameOffset = 12;
        WriteName(packet, "_dacp._tcp.local");
        WriteUInt16(packet, 12);
        WriteUInt16(packet, 1);

        WriteUInt16(packet, 0xC000 | questionNameOffset);
        WriteUInt16(packet, 12);
        WriteUInt16(packet, 1);
        WriteUInt32(packet, 120);

        var rdata = new MemoryStream();
        var label = Encoding.ASCII.GetBytes("iTunes_Ctrl_ABC123");
        rdata.WriteByte((byte)label.Length);
        rdata.Write(label);
        rdata.WriteByte(0xC0);
        rdata.WriteByte(questionNameOffset);
        WriteUInt16(packet, (int)rdata.Length);
        rdata.WriteTo(packet);

        var records = MdnsPacket.Parse(packet.ToArray());

        var ptr = Assert.Single(records);
        Assert.Equal("_dacp._tcp.local", ptr.Name);
        Assert.Equal("iTunes_Ctrl_ABC123._dacp._tcp.local", ptr.Target);
    }

    [Fact]
    public void MatchesDacpInstanceCaseInsensitively()
    {
        Assert.True(DacpMdns.IsMatchingInstance(
            "iTunes_Ctrl_ABC123._dacp._tcp.local", "abc123"));
        Assert.True(DacpMdns.IsMatchingInstance(
            "iTunes_Ctrl_abc123._dacp._tcp.local.", "ABC123"));
        Assert.False(DacpMdns.IsMatchingInstance(
            "iTunes_Ctrl_ABC123._dacp._tcp.local", "ABC124"));
        Assert.False(DacpMdns.IsMatchingInstance(
            "SomeOtherService._dacp._tcp.local", "ABC123"));
    }

    [Fact]
    public void BuildsTransportCommandUris()
    {
        var endpoint = new DacpEndpoint("iPhone.local", IPAddress.Parse("192.168.0.15"), 60681);

        Assert.Equal(
            "http://192.168.0.15:60681/ctrl-int/1/previtem",
            endpoint.BuildCommandUri(DacpCommand.Previous).ToString());
        Assert.Equal(
            "http://192.168.0.15:60681/ctrl-int/1/play",
            endpoint.BuildCommandUri(DacpCommand.Play).ToString());
        Assert.Equal(
            "http://192.168.0.15:60681/ctrl-int/1/pause",
            endpoint.BuildCommandUri(DacpCommand.Pause).ToString());
        Assert.Equal(
            "http://192.168.0.15:60681/ctrl-int/1/playpause",
            endpoint.BuildCommandUri(DacpCommand.PlayPause).ToString());
        Assert.Equal(
            "http://192.168.0.15:60681/ctrl-int/1/nextitem",
            endpoint.BuildCommandUri(DacpCommand.Next).ToString());
    }

    private static byte[] BuildPacket(params byte[][] records)
    {
        using var packet = new MemoryStream();
        WriteUInt16(packet, 0);
        WriteUInt16(packet, 0x8400);
        WriteUInt16(packet, 0);
        WriteUInt16(packet, records.Length);
        WriteUInt16(packet, 0);
        WriteUInt16(packet, 0);
        foreach (var record in records)
        {
            packet.Write(record);
        }
        return packet.ToArray();
    }

    private static byte[] BuildRecord(string name, ushort type, byte[] data)
    {
        using var record = new MemoryStream();
        WriteName(record, name);
        WriteUInt16(record, type);
        WriteUInt16(record, 1);
        WriteUInt32(record, 120);
        WriteUInt16(record, data.Length);
        record.Write(data);
        return record.ToArray();
    }

    private static byte[] BuildName(string name)
    {
        using var stream = new MemoryStream();
        WriteName(stream, name);
        return stream.ToArray();
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
    }

    private static void WriteUInt16(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }
}
