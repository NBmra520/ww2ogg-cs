using System;
using System.Buffers.Binary;
using System.IO;

namespace ww2ogg
{
    // Host-endian-neutral integer reading, port of the free functions in Bit_stream.h.
    // Implemented on top of the BCL BinaryPrimitives readers (endianness explicit,
    // no dependency on the host architecture).
    internal static class BinIo
    {
        public static ushort Read16Le(Stream s)
        {
            Span<byte> b = stackalloc byte[2];
            s.ReadExactly(b);
            return BinaryPrimitives.ReadUInt16LittleEndian(b);
        }

        public static uint Read32Le(Stream s)
        {
            Span<byte> b = stackalloc byte[4];
            s.ReadExactly(b);
            return BinaryPrimitives.ReadUInt32LittleEndian(b);
        }

        public static ushort Read16Be(Stream s)
        {
            Span<byte> b = stackalloc byte[2];
            s.ReadExactly(b);
            return BinaryPrimitives.ReadUInt16BigEndian(b);
        }

        public static uint Read32Be(Stream s)
        {
            Span<byte> b = stackalloc byte[4];
            s.ReadExactly(b);
            return BinaryPrimitives.ReadUInt32BigEndian(b);
        }

        public static void Write32Le(byte[] b, int offset, uint v)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), v);
        }
    }

    // Read fields (LSB first) without advancing beyond their last byte.
    internal sealed class BitReader
    {
        public class OutOfBits : Exception { }

        private readonly Stream _s;
        private byte _bitBuffer;
        private int _bitsLeft;
        private ulong _totalBitsRead;

        public BitReader(Stream s)
        {
            _s = s;
        }

        public ulong TotalBitsRead => _totalBitsRead;

        public uint Read(int bitSize)
        {
            if (bitSize > 32) throw new ArgumentException("too many bits");
            uint total = 0;
            for (int offset = 0; offset < bitSize;)
            {
                if (_bitsLeft == 0)
                {
                    int next = _s.ReadByte();
                    if (next < 0) throw new OutOfBits();
                    _bitBuffer = (byte)next;
                    _bitsLeft = 8;
                }

                int count = Math.Min(_bitsLeft, bitSize - offset);
                uint mask = (1U << count) - 1;
                total |= (_bitBuffer & mask) << offset;
                _bitBuffer >>= count;
                _bitsLeft -= count;
                _totalBitsRead += (uint)count;
                offset += count;
            }
            return total;
        }
    }

    // Pack bits (LSB first) into Ogg pages. Port of Bit_oggstream.
    internal sealed class BitWriter : IDisposable
    {
        public class WeirdCharSize : Exception { }
        public class TooManyBits : Exception { }
        public class IntTooBig : Exception { }

        private const int HeaderBytes = 27;
        private const int MaxSegments = 255;
        private const int SegmentSize = 255;
        private const int PayloadOffset = HeaderBytes + MaxSegments;
        private const int MaxPayloadBytes = SegmentSize * MaxSegments;

        private readonly Stream _os;
        private byte _bitBuffer;
        private int _bitsStored;

        private int _payloadBytes;
        private bool _first = true;
        private bool _continued;
        private readonly byte[] _pageBuffer = new byte[PayloadOffset + MaxPayloadBytes];
        private uint _granule;
        private uint _seqno;

        public BitWriter(Stream os)
        {
            _os = os;
        }

        public void SetGranule(uint g)
        {
            _granule = g;
        }

        // Corresponds to Bit_uint/Bit_uintv output, including the original
        // range validation (n == 0 writes nothing).
        public void Write(uint v, int n)
        {
            if (n > 32) throw new TooManyBits();
            if (n > 0 && (v >> (n - 1)) > 1U) throw new IntTooBig();

            while (n > 0)
            {
                int count = Math.Min(n, 8 - _bitsStored);
                uint mask = (1U << count) - 1;
                _bitBuffer |= (byte)((v & mask) << _bitsStored);
                _bitsStored += count;
                if (_bitsStored == 8)
                {
                    FlushBits();
                }

                n -= count;
                v >>= count;
            }
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            int count = Math.Min(bytes.Length, MaxPayloadBytes - _payloadBytes);
            Span<byte> destination = _pageBuffer.AsSpan(PayloadOffset + _payloadBytes, count);
            if (_bitsStored == 0)
            {
                bytes.Slice(0, count).CopyTo(destination);
            }
            else
            {
                // A modified packet retains a bit offset through the end of its payload.
                int shift = _bitsStored;
                byte carry = _bitBuffer;
                for (int i = 0; i < count; i++)
                {
                    byte value = bytes[i];
                    destination[i] = (byte)(carry | (value << shift));
                    carry = (byte)(value >> (8 - shift));
                }
                _bitBuffer = carry;
            }
            _payloadBytes += count;
            if (count < bytes.Length)
            {
                // Let the regular writer report overflow after retaining the full page.
                Write(bytes[count], 8);
            }
        }

        private void FlushBits()
        {
            if (_bitsStored != 0)
            {
                if (_payloadBytes == MaxPayloadBytes)
                {
                    throw new ParseErrorStr("ran out of space in an Ogg packet");
                }

                _pageBuffer[PayloadOffset + _payloadBytes] = _bitBuffer;
                _payloadBytes++;

                _bitsStored = 0;
                _bitBuffer = 0;
            }
        }

        public void FlushPage(bool nextContinued = false, bool last = false)
        {
            if (_payloadBytes != MaxPayloadBytes)
            {
                FlushBits();
            }

            if (_payloadBytes != 0)
            {
                int segments = (_payloadBytes + SegmentSize) / SegmentSize;  // intentionally round up
                if (segments == MaxSegments + 1) segments = MaxSegments; // at max eschews the final 0

                _pageBuffer.AsSpan(PayloadOffset, _payloadBytes).CopyTo(_pageBuffer.AsSpan(HeaderBytes + segments));

                _pageBuffer[0] = (byte)'O';
                _pageBuffer[1] = (byte)'g';
                _pageBuffer[2] = (byte)'g';
                _pageBuffer[3] = (byte)'S';
                _pageBuffer[4] = 0; // stream_structure_version
                _pageBuffer[5] = (byte)((_continued ? 1 : 0) | (_first ? 2 : 0) | (last ? 4 : 0)); // header_type_flag
                BinIo.Write32Le(_pageBuffer, 6, _granule);   // granule low bits
                BinIo.Write32Le(_pageBuffer, 10, 0);         // granule high bits
                if (_granule == 0xFFFFFFFFU)
                {
                    BinIo.Write32Le(_pageBuffer, 10, 0xFFFFFFFFU);
                }
                BinIo.Write32Le(_pageBuffer, 14, 1);       // stream serial number
                BinIo.Write32Le(_pageBuffer, 18, _seqno);  // page sequence number
                BinIo.Write32Le(_pageBuffer, 22, 0);       // checksum (0 for now)
                _pageBuffer[26] = (byte)segments;          // segment count

                // lacing values
                int bytesLeft = _payloadBytes;
                for (int i = 0; i < segments; i++)
                {
                    if (bytesLeft >= SegmentSize)
                    {
                        bytesLeft -= SegmentSize;
                        _pageBuffer[27 + i] = SegmentSize;
                    }
                    else
                    {
                        _pageBuffer[27 + i] = (byte)bytesLeft;
                    }
                }

                // checksum
                int pageLength = HeaderBytes + segments + _payloadBytes;
                BinIo.Write32Le(_pageBuffer, 22, Crc32.Checksum(_pageBuffer, pageLength));

                // output to stream
                _os.Write(_pageBuffer, 0, pageLength);

                _seqno++;
                _first = false;
                _continued = nextContinued;
                _payloadBytes = 0;
            }
        }

        public void Dispose()
        {
            FlushPage();
        }
    }
}
