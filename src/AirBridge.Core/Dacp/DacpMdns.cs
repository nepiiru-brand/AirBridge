using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AirBridge.Core.Dacp;

/// <summary>
/// One-shot DNS-SD lookup for the sender's <c>_dacp._tcp</c> service.
/// DACP is a back-channel: the AirPlay sender advertises an HTTP server whose
/// instance name contains the DACP-ID it put on its RTSP requests.
/// </summary>
public static class DacpMdns
{
    internal const string ServiceName = "_dacp._tcp.local";
    private const string InstancePrefix = "iTunes_Ctrl_";

    private static readonly IPEndPoint MulticastEndpoint =
        new(IPAddress.Parse("224.0.0.251"), 5353);

    private static readonly TimeSpan QueryInterval = TimeSpan.FromMilliseconds(700);

    public static DacpEndpoint? Resolve(
        string dacpId,
        TimeSpan timeout,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dacpId))
        {
            return null;
        }

        dacpId = dacpId.Trim();
        var interfaces = GetIPv4Interfaces();
        var state = new ServiceState(dacpId);
        var reportedErrors = new HashSet<string>(StringComparer.Ordinal);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        socket.ReceiveTimeout = 250;

        var buffer = new byte[9000];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        var deadline = DateTime.UtcNow + timeout;
        var nextQuery = DateTime.UtcNow;

        while (!cancellationToken.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            if (now >= deadline)
            {
                break;
            }

            if (now >= nextQuery)
            {
                SendQuery(socket, interfaces, ServiceName, MdnsRecordType.Pointer, reportedErrors, log);
                if (state.InstanceName is { } instance)
                {
                    SendQuery(socket, interfaces, instance, MdnsRecordType.Any, reportedErrors, log);
                }
                if (state.HostName is { } host && state.Address == null)
                {
                    SendQuery(socket, interfaces, host, MdnsRecordType.Address, reportedErrors, log);
                }
                nextQuery = now + QueryInterval;
            }

            try
            {
                var received = socket.ReceiveFrom(buffer, ref remote);
                if (received <= 0)
                {
                    continue;
                }

                state.Apply(MdnsPacket.Parse(buffer.AsSpan(0, received)));
                if (state.TryBuildEndpoint(out var endpoint))
                {
                    return endpoint;
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode is
                       SocketError.TimedOut or
                       SocketError.ConnectionReset or
                       SocketError.NetworkReset or
                       SocketError.MessageSize)
            {
                // No packet within the receive interval; keep querying.
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (reportedErrors.Add($"receive:{ex.SocketErrorCode}"))
                {
                    log?.Invoke($"DACP: mDNS 受信エラー ({ex.SocketErrorCode})");
                }
            }
        }

        // Some senders omit the address records.  The host name is still a
        // useful fallback when the mDNS response only contained PTR/SRV.
        return state.TryBuildEndpoint(out var fallback, allowHostNameOnly: true) ? fallback : null;
    }

    internal static bool IsMatchingInstance(string instanceName, string dacpId)
    {
        var normalized = NormalizeName(instanceName);
        var dot = normalized.IndexOf('.');
        var label = dot >= 0 ? normalized[..dot] : normalized;
        return label.Length > InstancePrefix.Length &&
               label.StartsWith(InstancePrefix, StringComparison.OrdinalIgnoreCase) &&
               label.AsSpan(InstancePrefix.Length).Equals(dacpId, StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeName(string name) =>
        name.EndsWith(".", StringComparison.Ordinal) ? name[..^1] : name;

    private static bool NameEquals(string left, string right) =>
        string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.OrdinalIgnoreCase);

    private static void SendQuery(
        Socket socket,
        IReadOnlyList<IPAddress> interfaces,
        string name,
        MdnsRecordType type,
        HashSet<string> reportedErrors,
        Action<string>? log)
    {
        var packet = MdnsPacket.BuildQuery(name, type, unicastResponse: true);

        if (interfaces.Count == 0)
        {
            SendTo(socket, packet, reportedErrors, log, null);
            return;
        }

        foreach (var address in interfaces)
        {
            try
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.MulticastInterface,
                    address.GetAddressBytes());
                SendTo(socket, packet, reportedErrors, log, address);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (reportedErrors.Add($"set-if:{address}:{ex.SocketErrorCode}"))
                {
                    log?.Invoke($"DACP: mDNS 送信インターフェースを設定できません ({address}): {ex.SocketErrorCode}");
                }
            }
        }
    }

    private static void SendTo(
        Socket socket,
        byte[] packet,
        HashSet<string> reportedErrors,
        Action<string>? log,
        IPAddress? address)
    {
        try
        {
            socket.SendTo(packet, MulticastEndpoint);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException ex)
        {
            var key = address == null ? $"send:{ex.SocketErrorCode}" : $"send:{address}:{ex.SocketErrorCode}";
            if (reportedErrors.Add(key))
            {
                log?.Invoke($"DACP: mDNS クエリを送信できません ({address?.ToString() ?? "default"}): {ex.SocketErrorCode}");
            }
        }
    }

    private static List<IPAddress> GetIPv4Interfaces()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                    !nic.SupportsMulticast)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                    {
                        continue;
                    }
                    if (!result.Contains(address))
                    {
                        result.Add(address);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Fall back to the default multicast interface below.
        }

        return result;
    }

    private sealed class ServiceState
    {
        private readonly string _dacpId;

        public ServiceState(string dacpId) => _dacpId = dacpId;

        public string? InstanceName { get; private set; }
        public string? HostName { get; private set; }
        public int Port { get; private set; }
        public IPAddress? Address { get; private set; }

        public void Apply(IReadOnlyList<MdnsRecord> records)
        {
            // Find the service instance first: SRV and A records in the same
            // packet are matched against the instance name.
            foreach (var record in records)
            {
                if (record.Type == MdnsRecordType.Pointer &&
                    record.Target != null &&
                    NameEquals(record.Name, ServiceName) &&
                    IsMatchingInstance(record.Target, _dacpId))
                {
                    InstanceName = NormalizeName(record.Target);
                }
            }

            if (InstanceName == null)
            {
                return;
            }

            foreach (var record in records)
            {
                if (record.Type == MdnsRecordType.Service &&
                    NameEquals(record.Name, InstanceName) &&
                    !string.IsNullOrEmpty(record.Target))
                {
                    HostName = NormalizeName(record.Target);
                    Port = record.Port;
                }
                else if (record.Type == MdnsRecordType.Address &&
                         record.Address is { AddressFamily: AddressFamily.InterNetwork } ipv4 &&
                         HostName != null &&
                         NameEquals(record.Name, HostName))
                {
                    Address = ipv4;
                }
                else if (record.Type == MdnsRecordType.Address6 &&
                         record.Address is { AddressFamily: AddressFamily.InterNetworkV6 } ipv6 &&
                         !ipv6.IsIPv6LinkLocal &&
                         HostName != null &&
                         NameEquals(record.Name, HostName) &&
                         (Address == null || Address.AddressFamily == AddressFamily.InterNetworkV6))
                {
                    Address = ipv6;
                }
            }
        }

        public bool TryBuildEndpoint(out DacpEndpoint? endpoint, bool allowHostNameOnly = false)
        {
            endpoint = null;
            if (InstanceName == null || Port is <= 0 or > 65535 || string.IsNullOrWhiteSpace(HostName))
            {
                return false;
            }

            if (Address != null)
            {
                endpoint = new DacpEndpoint(HostName, Address, Port);
                return true;
            }

            if (allowHostNameOnly)
            {
                endpoint = new DacpEndpoint(HostName, null, Port);
                return true;
            }

            return false;
        }
    }
}

internal enum MdnsRecordType : ushort
{
    Address = 1,
    Pointer = 12,
    Text = 16,
    Address6 = 28,
    Service = 33,
    Any = 255,
}

internal sealed record MdnsRecord(
    string Name,
    MdnsRecordType Type,
    string? Target = null,
    int Port = 0,
    IPAddress? Address = null);

internal static class MdnsPacket
{
    public static byte[] BuildQuery(string name, MdnsRecordType type, bool unicastResponse)
    {
        using var stream = new MemoryStream();
        WriteUInt16(stream, 0); // transaction id
        WriteUInt16(stream, 0); // flags
        WriteUInt16(stream, 1); // questions
        WriteUInt16(stream, 0); // answers
        WriteUInt16(stream, 0); // authority
        WriteUInt16(stream, 0); // additional

        WriteName(stream, name);
        WriteUInt16(stream, (int)type);
        WriteUInt16(stream, unicastResponse ? 0x8001 : 0x0001);
        return stream.ToArray();
    }

    public static List<MdnsRecord> Parse(ReadOnlySpan<byte> packet)
    {
        var records = new List<MdnsRecord>();
        if (packet.Length < 12)
        {
            return records;
        }

        var questionCount = ReadUInt16(packet, 4);
        var answerCount = ReadUInt16(packet, 6);
        var authorityCount = ReadUInt16(packet, 8);
        var additionalCount = ReadUInt16(packet, 10);
        var offset = 12;

        for (var i = 0; i < questionCount; i++)
        {
            if (!TryReadName(packet, ref offset, out _) || offset + 4 > packet.Length)
            {
                return records;
            }
            offset += 4;
        }

        var recordCount = answerCount + authorityCount + additionalCount;
        for (var i = 0; i < recordCount; i++)
        {
            if (!TryReadName(packet, ref offset, out var name) || offset + 10 > packet.Length)
            {
                break;
            }

            var type = (MdnsRecordType)ReadUInt16(packet, offset);
            offset += 2;
            offset += 2; // class
            offset += 4; // ttl
            var dataLength = ReadUInt16(packet, offset);
            offset += 2;

            if (offset + dataLength > packet.Length)
            {
                break;
            }

            var dataOffset = offset;
            switch (type)
            {
                case MdnsRecordType.Pointer:
                    if (TryReadName(packet, ref dataOffset, out var pointerTarget))
                    {
                        records.Add(new MdnsRecord(name, type, pointerTarget));
                    }
                    break;

                case MdnsRecordType.Service:
                    if (dataLength >= 7)
                    {
                        var port = ReadUInt16(packet, offset + 4);
                        var nameOffset = offset + 6;
                        if (TryReadName(packet, ref nameOffset, out var serviceTarget))
                        {
                            records.Add(new MdnsRecord(name, type, serviceTarget, port));
                        }
                    }
                    break;

                case MdnsRecordType.Address:
                    if (dataLength == 4)
                    {
                        records.Add(new MdnsRecord(name, type, Address: new IPAddress(packet.Slice(offset, 4))));
                    }
                    break;

                case MdnsRecordType.Address6:
                    if (dataLength == 16)
                    {
                        records.Add(new MdnsRecord(name, type, Address: new IPAddress(packet.Slice(offset, 16))));
                    }
                    break;
            }

            offset += dataLength;
        }

        return records;
    }

    internal static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = string.Empty;
        if ((uint)offset >= (uint)packet.Length)
        {
            return false;
        }

        var builder = new StringBuilder();
        var position = offset;
        int? returnOffset = null;
        var jumps = 0;

        while (true)
        {
            if ((uint)position >= (uint)packet.Length)
            {
                return false;
            }

            var length = packet[position];
            if (length == 0)
            {
                offset = returnOffset ?? position + 1;
                name = builder.ToString();
                return true;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length)
                {
                    return false;
                }
                var pointer = ((length & 0x3F) << 8) | packet[position + 1];
                if (pointer >= packet.Length)
                {
                    return false;
                }
                returnOffset ??= position + 2;
                if (++jumps > 20)
                {
                    return false;
                }
                position = pointer;
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                return false;
            }

            var labelEnd = position + 1 + length;
            if (labelEnd > packet.Length)
            {
                return false;
            }

            if (builder.Length > 0)
            {
                builder.Append('.');
            }
            builder.Append(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position = labelEnd;
        }
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > 63)
            {
                throw new ArgumentException("Invalid DNS-SD service name.", nameof(name));
            }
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

    private static ushort ReadUInt16(ReadOnlySpan<byte> packet, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
}
