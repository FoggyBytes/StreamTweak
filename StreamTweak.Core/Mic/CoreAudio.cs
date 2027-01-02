using System;
using System.Runtime.InteropServices;

namespace StreamTweak.Mic
{
    /// <summary>
    /// The pieces of Windows' Core Audio the shared microphone needs (10.8.0), declared here instead of
    /// taken from a library: every third-party DLL is one Smart App Control can stop (§92.16).
    ///
    /// <para>⚠️ <see cref="IPolicyConfig"/> is not documented. It is what Windows' own Sound settings
    /// use, unchanged since Windows 7, and there is no documented way to set a default device or an
    /// endpoint's format; Sunshine and its forks use it for the same two things.</para>
    /// </summary>
    internal static class CoreAudio
    {
        public const int Render = 0, Capture = 1, StateActive = 1;

        private const int ClsCtxAll = 23;
        private const int ShareModeShared = 0;
        private const uint StreamEventCallback = 0x00040000, StreamAutoConvert = 0x80000000, StreamSrcQuality = 0x08000000;

        public static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

        public static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

        public static IPolicyConfig Policy() => (IPolicyConfig)new PolicyConfigClient();

        public static IAudioClient Client(string id) => Activate<IAudioClient>(id);

        public static IAudioEndpointVolume Volume(string id) => Activate<IAudioEndpointVolume>(id);

        public static IAudioRenderClient Writer(IAudioClient client)
        {
            Guid iid = typeof(IAudioRenderClient).GUID;
            Check(client.GetService(ref iid, out object o));
            return (IAudioRenderClient)o;
        }

        private static T Activate<T>(string id) where T : class
        {
            Check(Enumerator().GetDevice(id, out var device));
            Guid iid = typeof(T).GUID;
            Check(device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object o));
            return (T)o;
        }

        /// <summary>The name the driver gives the device: not translated, not editable by the user.</summary>
        public static string DriverName(IMMDevice device)
        {
            if (device.OpenPropertyStore(0, out var store) != 0) return "";
            var key = new PropertyKey { Format = new Guid("026e516e-b814-414b-83cd-856d6fef4822"), Id = 2 };
            if (store.GetValue(ref key, out var value) != 0) return "";
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
            finally { PropVariantClear(ref value); }
        }

        /// <summary>Shared, woken by the device, and with Windows converting from our format to its own.</summary>
        public static int InitializeMono16(this IAudioClient client, int rate, long bufferTime)
        {
            var format = new WaveFormat
            {
                Tag = 1, Channels = 1, Rate = (uint)rate, BytesPerSecond = (uint)rate * 2, BlockAlign = 2, Bits = 16,
            };
            return client.Initialize(ShareModeShared, StreamEventCallback | StreamAutoConvert | StreamSrcQuality,
                                     bufferTime, 0, ref format, IntPtr.Zero);
        }

        /// <summary>
        /// Gives both ends 2 channels, 48 kHz, 32 bit — what Steam's playing end has from the factory.
        /// Needs neither administrator rights nor a restart of the audio services. Done only when they
        /// differ: setting a format interrupts whatever uses the device.
        /// </summary>
        public static void MakeSameFormat(string playId, string recordId)
        {
            var policy = Policy();
            WaveFormatExtensible wanted = WaveFormatExtensible.Pcm(2, 48_000, 32);
            foreach (string id in new[] { playId, recordId })
            {
                if (policy.GetDeviceFormat(id, 0, out IntPtr now) == 0 && now != IntPtr.Zero)
                {
                    var f = Marshal.PtrToStructure<WaveFormat>(now);
                    Marshal.FreeCoTaskMem(now);
                    if (f.Channels == wanted.Format.Channels && f.Rate == wanted.Format.Rate && f.Bits == wanted.Format.Bits) continue;
                    DebugLogger.Log($"[Mic] {(id == playId ? "playing" : "recording")} end: {f.Channels} ch, {f.Rate} Hz, {f.Bits} bit → 2 ch, 48000 Hz, 32 bit");
                }
                Check(policy.SetDeviceFormat(id, ref wanted, ref wanted));
            }
        }

        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);

        [DllImport("avrt.dll")]
        public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        // ── Structures ────────────────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WaveFormat
        {
            public ushort Tag, Channels;
            public uint Rate, BytesPerSecond;
            public ushort BlockAlign, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WaveFormatExtensible
        {
            public WaveFormat Format;
            public ushort ValidBits;
            public uint ChannelMask;
            public Guid SubFormat;

            public static WaveFormatExtensible Pcm(ushort channels, uint rate, ushort bits)
            {
                ushort align = (ushort)(channels * bits / 8);
                return new()
                {
                    Format = new WaveFormat
                    {
                        Tag = 0xFFFE, Channels = channels, Rate = rate, BytesPerSecond = rate * align,
                        BlockAlign = align, Bits = bits, Extra = 22,
                    },
                    ValidBits = bits,
                    ChannelMask = 3,                                                  // front left, front right
                    SubFormat = new Guid("00000001-0000-0010-8000-00aa00389b71"),     // PCM
                };
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PropertyKey { public Guid Format; public int Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }

        // ── Interfaces. The methods we do not call are only there to keep the order. ──

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object o);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig] int Initialize(int mode, uint flags, long buffer, long period, ref WaveFormat format, IntPtr session);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long usual, out long shortest);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
            [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out int count);
            [PreserveSig] int SetMasterVolumeLevel(float db, IntPtr context);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr context);
            [PreserveSig] int GetMasterVolumeLevel(out float db);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(int channel, float db, IntPtr context);
            [PreserveSig] int SetChannelVolumeLevelScalar(int channel, float level, IntPtr context);
            [PreserveSig] int GetChannelVolumeLevel(int channel, out float db);
            [PreserveSig] int GetChannelVolumeLevelScalar(int channel, out float level);
            [PreserveSig] int SetMute(int mute, IntPtr context);
        }

        [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
            [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int factory, out IntPtr format);
            [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, ref WaveFormatExtensible endpoint, ref WaveFormatExtensible mix);
            [PreserveSig] int GetProcessingPeriod();
            [PreserveSig] int SetProcessingPeriod();
            [PreserveSig] int GetShareMode();
            [PreserveSig] int SetShareMode();
            [PreserveSig] int GetPropertyValue();
            [PreserveSig] int SetPropertyValue();
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        }
    }
}
