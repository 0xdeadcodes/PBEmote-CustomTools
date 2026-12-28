using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PBEmoteStudio.Core;

public sealed class WavClipInfo
{
    public string Name { get; set; } = string.Empty;
    public ushort AudioFormat { get; set; }
    public ushort Channels { get; set; }
    public uint SampleRate { get; set; }
    public uint ByteRate { get; set; }
    public ushort BlockAlign { get; set; }
    public ushort BitsPerSample { get; set; }
    public int DataOffset { get; set; }
    public int DataSize { get; set; }
    public float DurationSeconds => ByteRate > 0 ? (float)DataSize / ByteRate : 0f;
    public byte[] RawWavBytes { get; set; } = Array.Empty<byte>();
    public byte[] Pcm16Data { get; set; } = Array.Empty<byte>(); // Normalized to 16-bit PCM for universal waveOut playback
    public float[] WaveformPeaks { get; set; } = Array.Empty<float>();

    public string FormatSummary => $"{SampleRate} Hz • {BitsPerSample}-bit • {(Channels == 2 ? "Stereo" : "Mono")} • {DurationSeconds:F2}s";
}

/// <summary>
/// Pure C# WinMM waveOut PCM audio player supporting both 16-bit and 24-bit PB WAV files
/// directly from memory with instant timestamp seeking, volume control, and waveform extraction.
/// </summary>
public sealed class WavAudioPlayer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hWaveOut, ref WAVEHDR lpWaveOutHdr, int uSize);
    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, ref WAVEHDR lpWaveOutHdr, int uSize);
    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hWaveOut, ref WAVEHDR lpWaveOutHdr, int uSize);
    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hWaveOut);
    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hWaveOut);
    [DllImport("winmm.dll")]
    private static extern int waveOutSetVolume(IntPtr hWaveOut, uint dwVolume);

    private const uint WAVE_MAPPER = 0xFFFFFFFF;

    private readonly object _lock = new();
    private IntPtr _hWaveOut = IntPtr.Zero;
    private GCHandle _bufHandle;
    private WAVEHDR _header;
    private bool _prepared;
    private float _volume = 0.85f;
    private bool _muted;

    public WavClipInfo? CurrentClip { get; private set; }
    public bool IsPlaying { get; private set; }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            ApplyVolume();
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyVolume();
        }
    }

    public static WavClipInfo ParseWav(byte[] wavBytes, string name = "", int waveformBins = 240)
    {
        if (wavBytes.Length < 44 ||
            Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(wavBytes, 8, 4) != "WAVE")
            throw new InvalidDataException("Not a valid RIFF WAVE file.");

        ushort audioFmt = 0, ch = 0, blockAlign = 0, bps = 0;
        uint sampleRate = 0, byteRate = 0;
        int dataOff = -1, dataSz = 0;

        int p = 12;
        while (p + 8 <= wavBytes.Length)
        {
            string cid = Encoding.ASCII.GetString(wavBytes, p, 4);
            int csz = BitConverter.ToInt32(wavBytes, p + 4);
            int payload = p + 8;
            if (cid == "fmt " && payload + 16 <= wavBytes.Length)
            {
                audioFmt = BitConverter.ToUInt16(wavBytes, payload);
                ch = BitConverter.ToUInt16(wavBytes, payload + 2);
                sampleRate = BitConverter.ToUInt32(wavBytes, payload + 4);
                byteRate = BitConverter.ToUInt32(wavBytes, payload + 8);
                blockAlign = BitConverter.ToUInt16(wavBytes, payload + 12);
                bps = BitConverter.ToUInt16(wavBytes, payload + 14);
            }
            else if (cid == "data")
            {
                dataOff = payload;
                dataSz = Math.Min(csz, wavBytes.Length - payload);
                break;
            }
            p = payload + csz + (csz & 1);
        }

        if (audioFmt != 1 || dataOff < 0 || ch == 0 || sampleRate == 0)
            throw new NotSupportedException($"Only uncompressed PCM WAV (fmt=1) is supported (got fmt={audioFmt}).");

        // Convert 24-bit PCM -> 16-bit PCM for guaranteed waveOut compatibility
        byte[] pcm16;
        if (bps == 16)
        {
            pcm16 = wavBytes[dataOff..(dataOff + dataSz)];
        }
        else if (bps == 24)
        {
            int samples = dataSz / 3;
            pcm16 = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                // Little-endian 24-bit signed -> take upper 16 bits (bytes [1], [2])
                pcm16[i * 2] = wavBytes[dataOff + i * 3 + 1];
                pcm16[i * 2 + 1] = wavBytes[dataOff + i * 3 + 2];
            }
        }
        else if (bps == 8)
        {
            pcm16 = new byte[dataSz * 2];
            for (int i = 0; i < dataSz; i++)
            {
                short s = (short)((wavBytes[dataOff + i] - 128) << 8);
                pcm16[i * 2] = (byte)(s & 0xFF);
                pcm16[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported PCM bit depth: {bps}-bit.");
        }

        // Compute normalized waveform peaks
        var peaks = new float[waveformBins];
        int totalFrames = pcm16.Length / (2 * ch);
        if (totalFrames > 0)
        {
            int step = Math.Max(1, totalFrames / waveformBins);
            for (int b = 0; b < waveformBins; b++)
            {
                int fStart = (int)((long)b * totalFrames / waveformBins);
                int fEnd = Math.Min(totalFrames, fStart + step);
                int maxAbs = 0;
                int stride = Math.Max(1, (fEnd - fStart) / 64);
                for (int f = fStart; f < fEnd; f += stride)
                {
                    int bo = f * 2 * ch;
                    int s = Math.Abs(BitConverter.ToInt16(pcm16, bo));
                    if (ch > 1 && bo + 2 < pcm16.Length)
                        s = Math.Max(s, Math.Abs(BitConverter.ToInt16(pcm16, bo + 2)));
                    if (s > maxAbs) maxAbs = s;
                }
                peaks[b] = maxAbs / 32768f;
            }
        }

        return new WavClipInfo
        {
            Name = name,
            AudioFormat = audioFmt,
            Channels = ch,
            SampleRate = sampleRate,
            ByteRate = byteRate,
            BlockAlign = blockAlign,
            BitsPerSample = bps,
            DataOffset = dataOff,
            DataSize = dataSz,
            RawWavBytes = wavBytes,
            Pcm16Data = pcm16,
            WaveformPeaks = peaks
        };
    }

    public void LoadClip(WavClipInfo? clip)
    {
        Stop();
        CurrentClip = clip;
    }

    public void PlayFrom(float offsetSeconds)
    {
        lock (_lock)
        {
            StopInternal();
            if (CurrentClip == null || CurrentClip.Pcm16Data.Length == 0) return;
            if (offsetSeconds >= CurrentClip.DurationSeconds) return;

            int bytesPerFrame = CurrentClip.Channels * 2;
            int startFrame = Math.Max(0, (int)(offsetSeconds * CurrentClip.SampleRate));
            int startByte = Math.Min(CurrentClip.Pcm16Data.Length, startFrame * bytesPerFrame);
            int remain = CurrentClip.Pcm16Data.Length - startByte;
            if (remain <= bytesPerFrame) return;

            byte[] slice = startByte == 0 ? CurrentClip.Pcm16Data : CurrentClip.Pcm16Data[startByte..];

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = CurrentClip.Channels,
                nSamplesPerSec = CurrentClip.SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)bytesPerFrame,
                nAvgBytesPerSec = CurrentClip.SampleRate * (uint)bytesPerFrame,
                cbSize = 0
            };

            if (waveOutOpen(out _hWaveOut, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            {
                _hWaveOut = IntPtr.Zero;
                return;
            }

            ApplyVolumeInternal();

            _bufHandle = GCHandle.Alloc(slice, GCHandleType.Pinned);
            _header = new WAVEHDR
            {
                lpData = _bufHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)slice.Length
            };

            if (waveOutPrepareHeader(_hWaveOut, ref _header, Marshal.SizeOf<WAVEHDR>()) == 0)
            {
                _prepared = true;
                if (waveOutWrite(_hWaveOut, ref _header, Marshal.SizeOf<WAVEHDR>()) == 0)
                    IsPlaying = true;
            }
        }
    }

    public void Stop()
    {
        lock (_lock) StopInternal();
    }

    private void StopInternal()
    {
        IsPlaying = false;
        if (_hWaveOut != IntPtr.Zero)
        {
            waveOutReset(_hWaveOut);
            if (_prepared)
            {
                waveOutUnprepareHeader(_hWaveOut, ref _header, Marshal.SizeOf<WAVEHDR>());
                _prepared = false;
            }
            waveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }
        if (_bufHandle.IsAllocated)
            _bufHandle.Free();
    }

    private void ApplyVolume()
    {
        lock (_lock) ApplyVolumeInternal();
    }

    private void ApplyVolumeInternal()
    {
        if (_hWaveOut == IntPtr.Zero) return;
        ushort v = _muted ? (ushort)0 : (ushort)(_volume * 0xFFFF);
        uint stereo = ((uint)v << 16) | v;
        waveOutSetVolume(_hWaveOut, stereo);
    }

    public void Dispose() => Stop();
}
