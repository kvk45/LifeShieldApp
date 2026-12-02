using System.Buffers.Binary;
using System.Text;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// Strict bounds-checked DNS wire codec and IPv4/IPv6 UDP/53 packet framing helper.
/// Prevents out-of-bounds reads, pointer cycles, and malformed packet crashes.
/// </summary>
public static class DnsPacketParser
{
    public const int DnsHeaderLength = 12;
    public const int MaxLabelLength = 63;
    public const int MaxDomainNameLength = 255;
    public const int MaxPointerHops = 16;
    public const ushort DnsPort = 53;

    public const ushort QTypeA = 1;
    public const ushort QTypeAaaa = 28;
    public const ushort QTypeOpt = 41;
    public const ushort QClassIn = 1;

    public static bool TryParseDnsQuery(ReadOnlySpan<byte> dnsMessage, out DnsParsedQuery query)
    {
        query = default;

        if (dnsMessage.Length < DnsHeaderLength)
        {
            return false;
        }

        ushort transactionId = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage[..2]);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(2, 2));
        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(4, 2));
        ushort arCount = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(10, 2));

        // QR must be 0 (query) and Opcode (bits 14..11) must be 0 (standard query).
        bool isResponse = (flags & 0x8000) != 0;
        int opcode = (flags >> 11) & 0x0F;
        if (isResponse || opcode != 0 || qdCount != 1)
        {
            return false;
        }

        Span<char> nameBuffer = stackalloc char[MaxDomainNameLength];
        if (!TryReadNormalizedQuestionName(dnsMessage, DnsHeaderLength, nameBuffer, out int nameLength, out int offsetAfterName))
        {
            return false;
        }

        if (offsetAfterName + 4 > dnsMessage.Length)
        {
            return false;
        }

        ushort qType = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(offsetAfterName, 2));
        ushort qClass = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(offsetAfterName + 2, 2));
        int questionEndOffset = offsetAfterName + 4;

        bool isEdns = false;
        ushort udpPayloadSize = 512;
        if (arCount > 0 && questionEndOffset + 11 <= dnsMessage.Length)
        {
            // Inspect optional EDNS(0) OPT record when present after question section.
            if (dnsMessage[questionEndOffset] == 0)
            {
                ushort rrType = BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(questionEndOffset + 1, 2));
                if (rrType == QTypeOpt)
                {
                    isEdns = true;
                    udpPayloadSize = Math.Max((ushort)512, BinaryPrimitives.ReadUInt16BigEndian(dnsMessage.Slice(questionEndOffset + 3, 2)));
                }
            }
        }

        string normalized = nameLength == 0 ? "." : new string(nameBuffer[..nameLength]);
        query = new DnsParsedQuery(
            transactionId,
            normalized,
            qType,
            qClass,
            questionEndOffset,
            isEdns,
            udpPayloadSize);
        return true;
    }

    public static bool TryBuildNxDomainResponse(
        ReadOnlySpan<byte> request,
        in DnsParsedQuery parsedQuery,
        Span<byte> responseBuffer,
        out int responseLength)
    {
        responseLength = 0;
        int questionLength = parsedQuery.QuestionEndOffset - DnsHeaderLength;
        int required = DnsHeaderLength + questionLength;
        if (required > responseBuffer.Length || parsedQuery.QuestionEndOffset > request.Length || questionLength < 5)
        {
            return false;
        }

        request[..DnsHeaderLength].CopyTo(responseBuffer);
        request.Slice(DnsHeaderLength, questionLength).CopyTo(responseBuffer[DnsHeaderLength..]);

        ushort reqFlags = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(2, 2));
        ushort rdBit = (ushort)(reqFlags & 0x0100);
        // QR=1, AA=0, TC=0, RD=copied, RA=1, RCODE=3 (NXDOMAIN)
        ushort respFlags = (ushort)(0x8083 | rdBit);

        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(2, 2), respFlags);
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(4, 2), 1); // QDCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(6, 2), 0); // ANCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(8, 2), 0); // NSCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(10, 2), 0); // ARCOUNT

        responseLength = required;
        return true;
    }

    public static bool TryBuildSinkholeResponse(
        ReadOnlySpan<byte> request,
        in DnsParsedQuery parsedQuery,
        Span<byte> responseBuffer,
        out int responseLength)
    {
        if (parsedQuery.QueryClass != QClassIn ||
            (parsedQuery.QueryType != QTypeA && parsedQuery.QueryType != QTypeAaaa))
        {
            return TryBuildNxDomainResponse(request, parsedQuery, responseBuffer, out responseLength);
        }

        responseLength = 0;
        int questionLength = parsedQuery.QuestionEndOffset - DnsHeaderLength;
        int rdataLength = parsedQuery.QueryType == QTypeA ? 4 : 16;
        // Answer RR: 2-byte pointer (0xC00C) + TYPE(2) + CLASS(2) + TTL(4) + RDLENGTH(2) + RDATA
        int answerLength = 12 + rdataLength;
        int required = DnsHeaderLength + questionLength + answerLength;

        if (required > responseBuffer.Length || parsedQuery.QuestionEndOffset > request.Length || questionLength < 5)
        {
            return false;
        }

        request[..DnsHeaderLength].CopyTo(responseBuffer);
        request.Slice(DnsHeaderLength, questionLength).CopyTo(responseBuffer[DnsHeaderLength..]);

        ushort reqFlags = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(2, 2));
        ushort rdBit = (ushort)(reqFlags & 0x0100);
        // QR=1, RD=copied, RA=1, RCODE=0 (NOERROR)
        ushort respFlags = (ushort)(0x8080 | rdBit);

        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(2, 2), respFlags);
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(4, 2), 1); // QDCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(6, 2), 1); // ANCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(8, 2), 0); // NSCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(10, 2), 0); // ARCOUNT

        int ansOffset = DnsHeaderLength + questionLength;
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(ansOffset, 2), 0xC00C); // Pointer to QNAME at offset 12
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(ansOffset + 2, 2), parsedQuery.QueryType);
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(ansOffset + 4, 2), QClassIn);
        BinaryPrimitives.WriteUInt32BigEndian(responseBuffer.Slice(ansOffset + 6, 4), 60); // 60s TTL
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer.Slice(ansOffset + 10, 2), (ushort)rdataLength);
        responseBuffer.Slice(ansOffset + 12, rdataLength).Clear(); // 0.0.0.0 or ::

        responseLength = required;
        return true;
    }

    public static bool TryExtractUdpDnsFromIpPacket(
        ReadOnlySpan<byte> ipPacket,
        out int ipVersion,
        out int ipHeaderLength,
        out ushort srcPort,
        out ushort dstPort,
        out int dnsOffset,
        out int dnsLength)
    {
        ipVersion = 0;
        ipHeaderLength = 0;
        srcPort = 0;
        dstPort = 0;
        dnsOffset = 0;
        dnsLength = 0;

        if (ipPacket.Length < 20)
        {
            return false;
        }

        ipVersion = ipPacket[0] >> 4;
        if (ipVersion == 4)
        {
            int ihl = (ipPacket[0] & 0x0F) * 4;
            if (ihl < 20 || ihl + 8 > ipPacket.Length)
            {
                return false;
            }

            ushort totalLength = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(2, 2));
            if (totalLength < ihl + 8 || totalLength > ipPacket.Length)
            {
                return false;
            }

            // Reject fragmented IPv4 packets safely (MF bit or fragment offset != 0).
            ushort frag = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(6, 2));
            if ((frag & 0x3FFF) != 0)
            {
                return false;
            }

            if (ipPacket[9] != 17) // UDP
            {
                return false;
            }

            ipHeaderLength = ihl;
            return ParseUdpHeader(ipPacket, ihl, totalLength, out srcPort, out dstPort, out dnsOffset, out dnsLength);
        }

        if (ipVersion == 6 && ipPacket.Length >= 48)
        {
            ushort payloadLength = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(4, 2));
            int totalLength = 40 + payloadLength;
            if (totalLength > ipPacket.Length)
            {
                return false;
            }

            byte nextHeader = ipPacket[6];
            int offset = 40;
            // Walk up to 3 IPv6 extension headers (Hop-by-Hop=0, Routing=43, Fragment=44, DestOpts=60).
            for (int hop = 0; hop < 3 && nextHeader is 0 or 43 or 44 or 60; hop++)
            {
                if (nextHeader == 44)
                {
                    // Skip/reject fragmented packets cleanly.
                    return false;
                }

                if (offset + 2 > totalLength)
                {
                    return false;
                }

                byte extNext = ipPacket[offset];
                int extLen = (ipPacket[offset + 1] + 1) * 8;
                if (offset + extLen > totalLength)
                {
                    return false;
                }

                nextHeader = extNext;
                offset += extLen;
            }

            if (nextHeader != 17 || offset + 8 > totalLength)
            {
                return false;
            }

            ipHeaderLength = offset;
            return ParseUdpHeader(ipPacket, offset, totalLength, out srcPort, out dstPort, out dnsOffset, out dnsLength);
        }

        return false;
    }

    public static bool TryBuildUdpIpReplyPacket(
        ReadOnlySpan<byte> requestIpPacket,
        int ipVersion,
        int requestIpHeaderLength,
        ushort requestSrcPort,
        ushort requestDstPort,
        ReadOnlySpan<byte> dnsResponse,
        Span<byte> outIpPacket,
        out int outPacketLength)
    {
        outPacketLength = 0;

        if (ipVersion == 4)
        {
            const int ipv4HeaderLen = 20;
            int udpLen = 8 + dnsResponse.Length;
            int totalLen = ipv4HeaderLen + udpLen;
            if (requestIpPacket.Length < 20 || totalLen > outIpPacket.Length || totalLen > ushort.MaxValue)
            {
                return false;
            }

            var packet = outIpPacket[..totalLen];
            packet.Clear();

            packet[0] = 0x45; // Version 4, IHL 5 (20 bytes)
            packet[1] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2, 2), (ushort)totalLen);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(4, 2), BinaryPrimitives.ReadUInt16BigEndian(requestIpPacket.Slice(4, 2)));
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(6, 2), 0x4000); // Don't Fragment
            packet[8] = 64; // TTL
            packet[9] = 17; // UDP

            // Swap source and destination IPv4 addresses.
            requestIpPacket.Slice(16, 4).CopyTo(packet.Slice(12, 4));
            requestIpPacket.Slice(12, 4).CopyTo(packet.Slice(16, 4));

            ushort ipChecksum = ComputeInternetChecksum(packet[..ipv4HeaderLen]);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(10, 2), ipChecksum);

            var udp = packet[ipv4HeaderLen..];
            BinaryPrimitives.WriteUInt16BigEndian(udp[..2], requestDstPort);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(2, 2), requestSrcPort);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(4, 2), (ushort)udpLen);
            dnsResponse.CopyTo(udp[8..]);

            ushort udpChecksum = ComputeIpv4UdpChecksum(packet.Slice(12, 4), packet.Slice(16, 4), udp);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(6, 2), udpChecksum == 0 ? (ushort)0xFFFF : udpChecksum);

            outPacketLength = totalLen;
            return true;
        }

        if (ipVersion == 6)
        {
            const int ipv6HeaderLen = 40;
            int udpLen = 8 + dnsResponse.Length;
            int totalLen = ipv6HeaderLen + udpLen;
            if (requestIpPacket.Length < ipv6HeaderLen || requestIpHeaderLength < ipv6HeaderLen || totalLen > outIpPacket.Length || udpLen > ushort.MaxValue)
            {
                return false;
            }

            var packet = outIpPacket[..totalLen];
            packet.Clear();

            packet[0] = 0x60; // IPv6
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(4, 2), (ushort)udpLen);
            packet[6] = 17; // Next Header: UDP
            packet[7] = 64; // Hop Limit

            // Swap source and destination IPv6 addresses.
            requestIpPacket.Slice(24, 16).CopyTo(packet.Slice(8, 16));
            requestIpPacket.Slice(8, 16).CopyTo(packet.Slice(24, 16));

            var udp = packet[ipv6HeaderLen..];
            BinaryPrimitives.WriteUInt16BigEndian(udp[..2], requestDstPort);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(2, 2), requestSrcPort);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(4, 2), (ushort)udpLen);
            dnsResponse.CopyTo(udp[8..]);

            ushort udpChecksum = ComputeIpv6UdpChecksum(packet.Slice(8, 16), packet.Slice(24, 16), udp);
            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(6, 2), udpChecksum == 0 ? (ushort)0xFFFF : udpChecksum);

            outPacketLength = totalLen;
            return true;
        }

        return false;
    }

    public static bool TryExtractTcpDnsFromIpPacket(
        ReadOnlySpan<byte> ipPacket,
        out int ipVersion,
        out int ipHeaderLength,
        out ushort srcPort,
        out ushort dstPort,
        out uint seqNumber,
        out uint ackNumber,
        out byte tcpFlags,
        out int payloadOffset,
        out int payloadLength)
    {
        ipVersion = 0;
        ipHeaderLength = 0;
        srcPort = 0;
        dstPort = 0;
        seqNumber = 0;
        ackNumber = 0;
        tcpFlags = 0;
        payloadOffset = 0;
        payloadLength = 0;

        if (ipPacket.Length < 40)
        {
            return false;
        }

        ipVersion = ipPacket[0] >> 4;
        int totalLength;
        int tcpOffset;

        if (ipVersion == 4)
        {
            int ihl = (ipPacket[0] & 0x0F) * 4;
            if (ihl < 20 || ihl + 20 > ipPacket.Length || ipPacket[9] != 6)
            {
                return false;
            }

            totalLength = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(2, 2));
            if (totalLength < ihl + 20 || totalLength > ipPacket.Length)
            {
                return false;
            }

            tcpOffset = ihl;
        }
        else if (ipVersion == 6 && ipPacket.Length >= 60)
        {
            ushort ip6Payload = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(4, 2));
            totalLength = 40 + ip6Payload;
            if (totalLength > ipPacket.Length || ipPacket[6] != 6)
            {
                return false;
            }

            tcpOffset = 40;
        }
        else
        {
            return false;
        }

        ipHeaderLength = tcpOffset;
        int dataOffsetWords = ipPacket[tcpOffset + 12] >> 4;
        int tcpHeaderLen = dataOffsetWords * 4;
        if (tcpHeaderLen < 20 || tcpOffset + tcpHeaderLen > totalLength)
        {
            return false;
        }

        srcPort = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(tcpOffset, 2));
        dstPort = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(tcpOffset + 2, 2));
        if (dstPort != DnsPort)
        {
            return false;
        }

        seqNumber = BinaryPrimitives.ReadUInt32BigEndian(ipPacket.Slice(tcpOffset + 4, 4));
        ackNumber = BinaryPrimitives.ReadUInt32BigEndian(ipPacket.Slice(tcpOffset + 8, 4));
        tcpFlags = ipPacket[tcpOffset + 13];
        payloadOffset = tcpOffset + tcpHeaderLen;
        payloadLength = totalLength - payloadOffset;
        return true;
    }

    public static bool TryBuildTcpIpReplyPacket(
        ReadOnlySpan<byte> requestIpPacket,
        int ipVersion,
        int requestIpHeaderLength,
        ushort requestSrcPort,
        ushort requestDstPort,
        uint replySeqNumber,
        uint replyAckNumber,
        byte replyFlags,
        ReadOnlySpan<byte> tcpPayload,
        Span<byte> outIpPacket,
        out int outPacketLength)
    {
        outPacketLength = 0;
        const int tcpHeaderLen = 20;
        int tcpLen = tcpHeaderLen + tcpPayload.Length;

        if (ipVersion == 4)
        {
            const int ipHeaderLen = 20;
            int totalLen = ipHeaderLen + tcpLen;
            if (requestIpPacket.Length < 20 || totalLen > outIpPacket.Length || totalLen > ushort.MaxValue)
            {
                return false;
            }

            var packet = outIpPacket[..totalLen];
            packet.Clear();

            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2, 2), (ushort)totalLen);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(4, 2), BinaryPrimitives.ReadUInt16BigEndian(requestIpPacket.Slice(4, 2)));
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(6, 2), 0x4000);
            packet[8] = 64;
            packet[9] = 6; // TCP

            requestIpPacket.Slice(16, 4).CopyTo(packet.Slice(12, 4));
            requestIpPacket.Slice(12, 4).CopyTo(packet.Slice(16, 4));
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(10, 2), ComputeInternetChecksum(packet[..ipHeaderLen]));

            var tcp = packet[ipHeaderLen..];
            BinaryPrimitives.WriteUInt16BigEndian(tcp[..2], requestDstPort);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(2, 2), requestSrcPort);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(4, 4), replySeqNumber);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(8, 4), replyAckNumber);
            tcp[12] = 0x50; // 20-byte header
            tcp[13] = replyFlags;
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(14, 2), 65535);
            if (!tcpPayload.IsEmpty)
            {
                tcpPayload.CopyTo(tcp[tcpHeaderLen..]);
            }

            ushort tcpChecksum = ComputeTransportChecksum(packet.Slice(12, 4), packet.Slice(16, 4), 6, tcp);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(16, 2), tcpChecksum);
            outPacketLength = totalLen;
            return true;
        }

        if (ipVersion == 6)
        {
            const int ipHeaderLen = 40;
            int totalLen = ipHeaderLen + tcpLen;
            if (requestIpPacket.Length < ipHeaderLen || requestIpHeaderLength < ipHeaderLen || totalLen > outIpPacket.Length || tcpLen > ushort.MaxValue)
            {
                return false;
            }

            var packet = outIpPacket[..totalLen];
            packet.Clear();

            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(4, 2), (ushort)tcpLen);
            packet[6] = 6; // TCP
            packet[7] = 64;
            requestIpPacket.Slice(24, 16).CopyTo(packet.Slice(8, 16));
            requestIpPacket.Slice(8, 16).CopyTo(packet.Slice(24, 16));

            var tcp = packet[ipHeaderLen..];
            BinaryPrimitives.WriteUInt16BigEndian(tcp[..2], requestDstPort);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(2, 2), requestSrcPort);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(4, 4), replySeqNumber);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(8, 4), replyAckNumber);
            tcp[12] = 0x50;
            tcp[13] = replyFlags;
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(14, 2), 65535);
            if (!tcpPayload.IsEmpty)
            {
                tcpPayload.CopyTo(tcp[tcpHeaderLen..]);
            }

            ushort tcpChecksum = ComputeTransportChecksum(packet.Slice(8, 16), packet.Slice(24, 16), 6, tcp);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(16, 2), tcpChecksum);
            outPacketLength = totalLen;
            return true;
        }

        return false;
    }

    private static ushort ComputeTransportChecksum(
        ReadOnlySpan<byte> srcIp,
        ReadOnlySpan<byte> dstIp,
        byte protocol,
        ReadOnlySpan<byte> segment)
    {
        uint sum = 0;
        sum += SumBytes(srcIp);
        sum += SumBytes(dstIp);
        sum += protocol;
        sum += (uint)segment.Length;
        sum += SumBytes(segment);

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static bool ParseUdpHeader(
        ReadOnlySpan<byte> ipPacket,
        int udpOffset,
        int ipTotalLength,
        out ushort srcPort,
        out ushort dstPort,
        out int dnsOffset,
        out int dnsLength)
    {
        srcPort = 0;
        dstPort = 0;
        dnsOffset = 0;
        dnsLength = 0;

        if (udpOffset + 8 > ipTotalLength)
        {
            return false;
        }

        srcPort = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(udpOffset, 2));
        dstPort = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(udpOffset + 2, 2));
        ushort udpLength = BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(udpOffset + 4, 2));

        if (dstPort != DnsPort || udpLength < 8 || udpOffset + udpLength > ipTotalLength)
        {
            return false;
        }

        dnsOffset = udpOffset + 8;
        dnsLength = udpLength - 8;
        return dnsLength >= DnsHeaderLength;
    }

    private static bool TryReadNormalizedQuestionName(
        ReadOnlySpan<byte> msg,
        int startOffset,
        Span<char> dest,
        out int writtenChars,
        out int offsetAfterName)
    {
        writtenChars = 0;
        offsetAfterName = 0;

        int cursor = startOffset;
        int totalExpanded = 0;
        int hops = 0;
        bool jumped = false;

        while (true)
        {
            if (cursor < 0 || cursor >= msg.Length)
            {
                return false;
            }

            byte len = msg[cursor];
            if ((len & 0xC0) == 0xC0)
            {
                // Compression pointer.
                if (cursor + 1 >= msg.Length || ++hops > MaxPointerHops)
                {
                    return false;
                }

                int target = ((len & 0x3F) << 8) | msg[cursor + 1];
                if (target < DnsHeaderLength || target >= cursor)
                {
                    // Reject out-of-bounds or forward/self pointers in question section.
                    return false;
                }

                if (!jumped)
                {
                    offsetAfterName = cursor + 2;
                    jumped = true;
                }

                cursor = target;
                continue;
            }

            if ((len & 0xC0) != 0)
            {
                // Reserved label type.
                return false;
            }

            if (len == 0)
            {
                if (!jumped)
                {
                    offsetAfterName = cursor + 1;
                }

                return true;
            }

            if (len > MaxLabelLength)
            {
                return false;
            }

            cursor++;
            if (cursor + len > msg.Length)
            {
                return false;
            }

            totalExpanded += len + 1;
            if (totalExpanded > MaxDomainNameLength)
            {
                return false;
            }

            if (writtenChars > 0)
            {
                if (writtenChars >= dest.Length)
                {
                    return false;
                }

                dest[writtenChars++] = '.';
            }

            for (int i = 0; i < len; i++)
            {
                byte b = msg[cursor + i];
                if (b is < 0x20 or > 0x7E)
                {
                    return false;
                }

                if (writtenChars >= dest.Length)
                {
                    return false;
                }

                char c = (char)b;
                if (c is >= 'A' and <= 'Z')
                {
                    c = (char)(c + 32);
                }

                dest[writtenChars++] = c;
            }

            cursor += len;
        }
    }

    private static ushort ComputeInternetChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        while (i + 1 < data.Length)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            i += 2;
        }

        if (i < data.Length)
        {
            sum += (uint)(data[i] << 8);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static ushort ComputeIpv4UdpChecksum(ReadOnlySpan<byte> srcIp, ReadOnlySpan<byte> dstIp, ReadOnlySpan<byte> udpSegment)
    {
        uint sum = 0;
        sum += SumBytes(srcIp);
        sum += SumBytes(dstIp);
        sum += 17; // Protocol UDP
        sum += (uint)udpSegment.Length;
        sum += SumBytes(udpSegment);

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static ushort ComputeIpv6UdpChecksum(ReadOnlySpan<byte> srcIp, ReadOnlySpan<byte> dstIp, ReadOnlySpan<byte> udpSegment)
    {
        uint sum = 0;
        sum += SumBytes(srcIp);
        sum += SumBytes(dstIp);
        sum += (uint)udpSegment.Length;
        sum += 17; // Next Header UDP
        sum += SumBytes(udpSegment);

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static uint SumBytes(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        while (i + 1 < data.Length)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            i += 2;
        }

        if (i < data.Length)
        {
            sum += (uint)(data[i] << 8);
        }

        return sum;
    }
}
