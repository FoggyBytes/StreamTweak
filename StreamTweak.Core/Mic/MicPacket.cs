using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StreamTweak.Mic
{
    /// <summary>
    /// One datagram of the shared microphone (10.8.0), StreamLight to this host only.
    ///
    /// <para>Header, 16 bytes, readable but authenticated: "SM", version, flags, session id (4),
    /// counter (8, big endian, from 1). Then the sealed audio and the 16-byte AES-GCM tag. An audio
    /// packet holds two 10 ms frames of 24 kHz mono 16-bit PCM (little endian): the one just recorded
    /// and the one before it, so one lost packet costs nothing. A muted packet holds none.</para>
    ///
    /// <para>The nonce is session id + counter. The key is made for one MICSTART and the counter never
    /// goes back, so a nonce is never used twice. ⚠️ StreamLight builds the same bytes: a change here
    /// needs a new version number.</para>
    /// </summary>
    public static class MicPacket
    {
        public const byte Version = 1;
        public const byte FlagMuted = 0x01;

        public const int SampleRate   = 24_000;
        public const int FrameMs      = 10;
        public const int FrameSamples = SampleRate * FrameMs / 1000;
        public const int FrameBytes   = FrameSamples * 2;

        public const int SidBytes    = 4;
        public const int KeyBytes    = 32;
        public const int HeaderBytes = 16;
        public const int TagBytes    = 16;
        public const int AudioBytes  = FrameBytes * 2;
        public const int AudioPacketBytes = HeaderBytes + AudioBytes + TagBytes;
        public const int MutedPacketBytes = HeaderBytes + TagBytes;

        /// <summary>
        /// What can be told without the key: the size, the marks and the session. Cheap, and first —
        /// the port takes datagrams from anyone.
        /// </summary>
        public static bool TryReadHeader(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> sid, out ulong counter, out bool muted)
        {
            counter = 0;
            muted = false;
            if (packet.Length != AudioPacketBytes && packet.Length != MutedPacketBytes) return false;
            if (packet[0] != (byte)'S' || packet[1] != (byte)'M' || packet[2] != Version) return false;
            if ((packet[3] & ~FlagMuted) != 0) return false;
            muted = (packet[3] & FlagMuted) != 0;
            if (muted != (packet.Length == MutedPacketBytes)) return false;
            if (!packet.Slice(4, SidBytes).SequenceEqual(sid)) return false;
            counter = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(8, 8));
            return counter != 0;
        }

        /// <summary>Opens a packet whose header was accepted. False = not sealed with this key.</summary>
        public static bool TryOpen(AesGcm gcm, ReadOnlySpan<byte> packet, Span<byte> audio)
        {
            int length = packet.Length - HeaderBytes - TagBytes;
            try
            {
                gcm.Decrypt(packet.Slice(4, 12), packet.Slice(HeaderBytes, length),
                            packet[^TagBytes..], audio[..length], packet[..HeaderBytes]);
                return true;
            }
            catch (CryptographicException) { return false; }
        }

        /// <summary>The client's half. Here for the tests, which check it against packets made by
        /// another library; StreamTweak itself never sends one.</summary>
        internal static byte[] Seal(AesGcm gcm, ReadOnlySpan<byte> sid, ulong counter, bool muted, ReadOnlySpan<byte> audio)
        {
            byte[] packet = new byte[HeaderBytes + audio.Length + TagBytes];
            packet[0] = (byte)'S';
            packet[1] = (byte)'M';
            packet[2] = Version;
            packet[3] = muted ? FlagMuted : (byte)0;
            sid.CopyTo(packet.AsSpan(4));
            BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(8), counter);
            gcm.Encrypt(packet.AsSpan(4, 12), audio, packet.AsSpan(HeaderBytes, audio.Length),
                        packet.AsSpan(HeaderBytes + audio.Length, TagBytes), packet.AsSpan(0, HeaderBytes));
            return packet;
        }
    }

    /// <summary>
    /// The counters already taken, for the last 64 packets: a copy of a packet, or one older than the
    /// window, is refused. <see cref="Accept"/> only after the packet has authenticated — a forged
    /// one must not be able to move the window and shut the real ones out.
    /// </summary>
    public sealed class MicReplayWindow
    {
        private const int Size = 64;
        private ulong _highest;
        private ulong _seen;     // bit n = highest - n was taken

        public bool IsNew(ulong counter)
        {
            if (counter > _highest) return true;
            ulong age = _highest - counter;
            return age < Size && (_seen & (1UL << (int)age)) == 0;
        }

        public void Accept(ulong counter)
        {
            if (counter > _highest)
            {
                ulong by = counter - _highest;
                _seen = by >= Size ? 1 : (_seen << (int)by) | 1;
                _highest = counter;
            }
            else
            {
                _seen |= 1UL << (int)(_highest - counter);
            }
        }
    }
}
