using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Concentus.Structs;

namespace ww2ogg
{
    // Second stage for Opus WEM conversion to WAV/MP3: demuxes the embedded
    // standards-compliant Ogg Opus stream and decodes it to interleaved 16-bit
    // PCM with Concentus (a pure-managed libopus port, no native dependencies).
    //
    // Ogg Opus always runs on a 48 kHz timebase; pre-skip from OpusHead and the
    // end-trim from the final page's granule position are applied per RFC 7845.
    public static class OpusConverter
    {
        public const int OpusSampleRate = 48000;
        private const int MaxFrameSamples = 5760;

        public sealed class PcmResult
        {
            public byte[] Pcm16;
            public int Channels;
            public int SampleRate = OpusSampleRate;
        }

        public static PcmResult DecodeOggOpus(byte[] ogg)
        {
            ArgumentNullException.ThrowIfNull(ogg);
            return DecodeOggOpus(ogg, ogg.Length);
        }

        public static PcmResult DecodeOggOpus(Stream oggStream)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                oggStream.Position = 0;
                oggStream.CopyTo(ms);
                return DecodeOggOpus(ms.GetBuffer(), (int)ms.Length);
            }
        }

        private static PcmResult DecodeOggOpus(byte[] ogg, int length)
        {
            int channels = 0;
            int preSkip = 0;
            short outputGain = 0;
            int headerPackets = 0;
            long decodedSamples = 0;
            long finalGranule = 0;
            bool eosSeen = false;

            OpusDecoder decoder = null;
            short[] pcm = null;
            using (MemoryStream rawPcm = new MemoryStream())
            using (MemoryStream partial = new MemoryStream())
            {
                int pos = 0;

                while (length - pos >= 27)
                {
                    if (ogg[pos] != (byte)'O' || ogg[pos + 1] != (byte)'g'
                        || ogg[pos + 2] != (byte)'g' || ogg[pos + 3] != (byte)'S')
                    {
                        throw new ParseErrorStr("bad Ogg capture pattern");
                    }

                    byte version = ogg[pos + 4];
                    if (version != 0) throw new ParseErrorStr("unsupported Ogg version " + version);

                    byte headerType = ogg[pos + 5];
                    long granule = BinaryPrimitives.ReadInt64LittleEndian(ogg.AsSpan(pos + 6));
                    int segmentCount = ogg[pos + 26];
                    int tableStart = pos + 27;
                    if (segmentCount > length - tableStart)
                    {
                        throw new ParseErrorStr("Ogg page truncated");
                    }
                    int bodyStart = tableStart + segmentCount;

                    int bodyLength = 0;
                    for (int i = 0; i < segmentCount; i++)
                    {
                        bodyLength += ogg[tableStart + i];
                    }

                    if (bodyLength > length - bodyStart)
                    {
                        throw new ParseErrorStr("Ogg page truncated");
                    }

                    if (segmentCount != 0)
                    {
                        if ((headerType & 1) == 0) partial.SetLength(0);
                        else if (partial.Length == 0)
                        {
                            throw new ParseErrorStr("continued Ogg packet with no start");
                        }
                    }

                    int packetStart = bodyStart;
                    int bodyPos = bodyStart;
                    for (int i = 0; i < segmentCount; i++)
                    {
                        int lacing = ogg[tableStart + i];
                        bodyPos += lacing;
                        if (lacing == 255) continue;

                        int packetOffset = packetStart;
                        int packetLength = bodyPos - packetStart;
                        byte[] packet = ogg;
                        // Only packets that cross a page boundary need to be copied.
                        bool continued = partial.Length != 0;
                        if (continued)
                        {
                            partial.Write(ogg, packetOffset, packetLength);
                            packet = partial.GetBuffer();
                            packetOffset = 0;
                            packetLength = (int)partial.Length;
                        }
                        packetStart = bodyPos;

                        if (headerPackets == 0)
                        {
                            ParseOpusHead(packet.AsSpan(packetOffset, packetLength),
                                ref channels, ref preSkip, ref outputGain);
                            decoder = new OpusDecoder(OpusSampleRate, channels);
                            pcm = new short[MaxFrameSamples * channels];
                            headerPackets++;
                        }
                        else if (headerPackets == 1)
                        {
                            CheckOpusTags(packet.AsSpan(packetOffset, packetLength));
                            headerPackets++;
                        }
                        else
                        {
                            int samplesPerChannel;
                            try
                            {
                                samplesPerChannel = decoder.Decode(
                                    packet, packetOffset, packetLength, pcm, 0, MaxFrameSamples, false);
                            }
                            catch (Exception ex)
                            {
                                throw new ParseErrorStr("Opus decode failed: " + ex.Message);
                            }

                            if (samplesPerChannel > 0)
                            {
                                rawPcm.Write(MemoryMarshal.AsBytes(pcm.AsSpan(0, samplesPerChannel * channels)));
                                decodedSamples += samplesPerChannel;
                            }
                        }

                        if (continued) partial.SetLength(0);
                    }

                    if (packetStart < bodyPos) partial.Write(ogg, packetStart, bodyPos - packetStart);

                    if (granule > 0) finalGranule = granule;
                    if ((headerType & 4) != 0) eosSeen = true;

                    pos = bodyStart + bodyLength;
                }

                if (decoder == null)
                {
                    throw new ParseErrorStr("no OpusHead found in Ogg stream");
                }
                if (!eosSeen && finalGranule == 0)
                {
                    finalGranule = decodedSamples + preSkip;
                }

                long keepSamples = finalGranule - preSkip;
                if (keepSamples < 0) keepSamples = 0;
                if (preSkip + keepSamples > decodedSamples)
                {
                    keepSamples = decodedSamples - preSkip;
                }
                if (keepSamples < 0) keepSamples = 0;

                long startByte = (long)preSkip * channels * 2;
                int keepBytes = (int)(keepSamples * channels * 2);

                byte[] trimmed = rawPcm.GetBuffer().AsSpan(0, (int)rawPcm.Length)
                    .Slice((int)startByte, keepBytes).ToArray();

                if (outputGain != 0)
                {
                    ApplyGain(trimmed, outputGain);
                }

                return new PcmResult
                {
                    Pcm16 = trimmed,
                    Channels = channels,
                    SampleRate = OpusSampleRate
                };
            }
        }

        private static void ParseOpusHead(ReadOnlySpan<byte> packet, ref int channels,
            ref int preSkip, ref short outputGain)
        {
            if (packet.Length < 19 || !packet.StartsWith("OpusHead"u8))
            {
                throw new ParseErrorStr("bad OpusHead packet");
            }

            // byte 8: version, must currently be 1
            channels = packet[9];
            preSkip = packet[10] | (packet[11] << 8);
            // bytes 12..15: input sample rate (informational only)
            outputGain = (short)(packet[16] | (packet[17] << 8));
            // byte 18: channel mapping family (0 = mono/stereo, supported directly)

            if (channels < 1 || channels > 2)
            {
                throw new ParseErrorStr("unsupported Opus channel count " + channels);
            }
        }

        private static void CheckOpusTags(ReadOnlySpan<byte> packet)
        {
            if (!packet.StartsWith("OpusTags"u8))
            {
                throw new ParseErrorStr("bad OpusTags packet");
            }
        }

        // OpusHead output gain: s16 Q8 dB unit (256 = 1 dB)
        private static void ApplyGain(byte[] pcm16, short gainQ8)
        {
            double factor = Math.Pow(10.0, gainQ8 / 256.0 / 20.0);
            for (int i = 0; i + 1 < pcm16.Length; i += 2)
            {
                short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                double v = s * factor;
                if (v > short.MaxValue) v = short.MaxValue;
                else if (v < short.MinValue) v = short.MinValue;
                short o = (short)v;
                pcm16[i] = (byte)(o & 0xFF);
                pcm16[i + 1] = (byte)(o >> 8);
            }
        }
    }
}
