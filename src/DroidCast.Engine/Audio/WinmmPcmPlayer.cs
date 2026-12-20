using System.Runtime.InteropServices;

namespace DroidCast.Engine.Audio;

/// <summary>
/// Ultra-low-latency Windows waveOut PCM player for 48 kHz 16-bit stereo scrcpy raw audio.
/// Uses preallocated pinned WAVEHDR buffers to avoid GC allocations on the audio thread.
/// </summary>
public sealed unsafe class WinmmPcmPlayer : IDisposable
{
    private const int BufferCount = 8;
    private const int BufferCapacityBytes = 16384;
    private const int WhdrDone = 0x00000001;
    private const int WhdrPrepared = 0x00000002;
    private const int WaveFormatPcm = 1;

    private readonly nint _waveOut;
    private readonly byte[][] _buffers = new byte[BufferCount][];
    private readonly GCHandle[] _bufferPins = new GCHandle[BufferCount];
    private readonly WAVEHDR*[] _headers = new WAVEHDR*[BufferCount];
    private readonly GCHandle[] _headerPins = new GCHandle[BufferCount];
    private readonly object _gate = new();
    private int _nextIndex;
    private bool _disposed;

    public WinmmPcmPlayer(int sampleRate = 48000, short channels = 2, short bitsPerSample = 16)
    {
        var format = new WAVEFORMATEX
        {
            wFormatTag = WaveFormatPcm,
            nChannels = channels,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = bitsPerSample,
            nBlockAlign = (ushort)(channels * (bitsPerSample / 8)),
            nAvgBytesPerSec = (uint)(sampleRate * channels * (bitsPerSample / 8)),
            cbSize = 0
        };

        int rc = waveOutOpen(out _waveOut, -1, ref format, nint.Zero, nint.Zero, 0);
        if (rc != 0 || _waveOut == nint.Zero)
        {
            throw new InvalidOperationException($"waveOutOpen failed with error code {rc}.");
        }

        for (int i = 0; i < BufferCount; i++)
        {
            _buffers[i] = new byte[BufferCapacityBytes];
            _bufferPins[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);

            var hdr = new WAVEHDR
            {
                lpData = _bufferPins[i].AddrOfPinnedObject(),
                dwBufferLength = (uint)BufferCapacityBytes,
                dwFlags = WhdrDone
            };
            var hdrBox = new WAVEHDR[1];
            hdrBox[0] = hdr;
            _headerPins[i] = GCHandle.Alloc(hdrBox, GCHandleType.Pinned);
            _headers[i] = (WAVEHDR*)_headerPins[i].AddrOfPinnedObject();
        }
    }

    public void Write(ReadOnlySpan<byte> pcmBytes)
    {
        if (pcmBytes.IsEmpty || Volatile.Read(ref _disposed))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _waveOut == nint.Zero)
            {
                return;
            }

            int offset = 0;
            while (offset < pcmBytes.Length)
            {
                int chunk = Math.Min(BufferCapacityBytes, pcmBytes.Length - offset);
                int idx = FindReadySlot();
                if (idx < 0)
                {
                    // Drop chunk rather than blocking the socket reader or growing an audio lag queue.
                    return;
                }

                WAVEHDR* hdr = _headers[idx];
                if ((hdr->dwFlags & WhdrPrepared) != 0)
                {
                    _ = waveOutUnprepareHeader(_waveOut, hdr, (uint)sizeof(WAVEHDR));
                }

                pcmBytes.Slice(offset, chunk).CopyTo(_buffers[idx]);
                hdr->lpData = _bufferPins[idx].AddrOfPinnedObject();
                hdr->dwBufferLength = (uint)chunk;
                hdr->dwFlags = 0;

                if (waveOutPrepareHeader(_waveOut, hdr, (uint)sizeof(WAVEHDR)) == 0)
                {
                    _ = waveOutWrite(_waveOut, hdr, (uint)sizeof(WAVEHDR));
                }

                offset += chunk;
            }
        }
    }

    private int FindReadySlot()
    {
        for (int n = 0; n < BufferCount; n++)
        {
            int idx = (_nextIndex + n) % BufferCount;
            WAVEHDR* hdr = _headers[idx];
            if ((hdr->dwFlags & WhdrPrepared) == 0 || (hdr->dwFlags & WhdrDone) != 0)
            {
                _nextIndex = (idx + 1) % BufferCount;
                return idx;
            }
        }

        return -1;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_waveOut != nint.Zero)
            {
                _ = waveOutReset(_waveOut);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (_headers[i] != null && (_headers[i]->dwFlags & WhdrPrepared) != 0)
                    {
                        _ = waveOutUnprepareHeader(_waveOut, _headers[i], (uint)sizeof(WAVEHDR));
                    }
                }
                _ = waveOutClose(_waveOut);
            }

            for (int i = 0; i < BufferCount; i++)
            {
                if (_headerPins[i].IsAllocated) _headerPins[i].Free();
                if (_bufferPins[i].IsAllocated) _bufferPins[i].Free();
                _headers[i] = null;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public short nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public short wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out nint phwo, int uDeviceID, ref WAVEFORMATEX pwfx, nint dwCallback, nint dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(nint hwo, WAVEHDR* pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(nint hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(nint hwo);
}
