using DroidCast.Core.Contracts;
using FFmpeg.AutoGen;

namespace DroidCast.Engine.Audio;

/// <summary>
/// Low-latency FFmpeg Opus audio decoder converting 48 kHz stereo frames to 16-bit signed PCM.
/// </summary>
public sealed unsafe class OpusAudioDecoder : IDisposable
{
    private readonly object _sync = new();
    private AVCodecContext* _codecCtx;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private byte[] _pcmScratch = new byte[16384];
    private bool _disposed;

    public OpusAudioDecoder()
    {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_OPUS);
        Guard.Requires(codec != null, "Opus decoder not found in FFmpeg.");

        _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        Guard.Requires(_codecCtx != null, "Failed to allocate Opus AVCodecContext.");
        _codecCtx->sample_rate = 48000;
        _codecCtx->ch_layout.nb_channels = 2;

        int openRc = ffmpeg.avcodec_open2(_codecCtx, codec, null);
        Guard.Requires(openRc >= 0, $"Failed to open Opus decoder ({openRc}).");

        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        Guard.Requires(_frame != null && _packet != null, "Failed to allocate Opus frame/packet.");
    }

    public ReadOnlySpan<byte> DecodeToPcm16(ReadOnlySpan<byte> opusPacket, bool isConfigPacket)
    {
        if (opusPacket.IsEmpty || isConfigPacket)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        lock (_sync)
        {
            if (_disposed || _codecCtx == null)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            fixed (byte* ptr = opusPacket)
            {
                _packet->data = ptr;
                _packet->size = opusPacket.Length;
                int sendRc = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                _packet->data = null;
                _packet->size = 0;
                if (sendRc < 0)
                {
                    return ReadOnlySpan<byte>.Empty;
                }
            }

            int totalBytes = 0;
            while (ffmpeg.avcodec_receive_frame(_codecCtx, _frame) == 0)
            {
                try
                {
                    int samples = _frame->nb_samples;
                    int channels = Math.Min(2, Math.Max(1, _frame->ch_layout.nb_channels));
                    int neededBytes = samples * 2 * sizeof(short);
                    if (_pcmScratch.Length < totalBytes + neededBytes)
                    {
                        Array.Resize(ref _pcmScratch, Math.Max(_pcmScratch.Length * 2, totalBytes + neededBytes));
                    }

                    Span<byte> dst = _pcmScratch.AsSpan(totalBytes, neededBytes);
                    ConvertFrameToStereoS16(_frame, samples, channels, dst);
                    totalBytes += neededBytes;
                }
                finally
                {
                    ffmpeg.av_frame_unref(_frame);
                }
            }

            return _pcmScratch.AsSpan(0, totalBytes);
        }
    }

    private static void ConvertFrameToStereoS16(AVFrame* frame, int samples, int channels, Span<byte> dst)
    {
        var fmt = (AVSampleFormat)frame->format;
        fixed (byte* dstPtr = dst)
        {
            short* outS16 = (short*)dstPtr;
            if (fmt == AVSampleFormat.AV_SAMPLE_FMT_FLTP)
            {
                float* ch0 = (float*)frame->data[0];
                float* ch1 = channels > 1 ? (float*)frame->data[1] : ch0;
                for (int i = 0; i < samples; i++)
                {
                    outS16[i * 2] = FloatToS16(ch0[i]);
                    outS16[i * 2 + 1] = FloatToS16(ch1[i]);
                }
            }
            else if (fmt == AVSampleFormat.AV_SAMPLE_FMT_FLT)
            {
                float* src = (float*)frame->data[0];
                for (int i = 0; i < samples; i++)
                {
                    float l = src[i * channels];
                    float r = channels > 1 ? src[i * channels + 1] : l;
                    outS16[i * 2] = FloatToS16(l);
                    outS16[i * 2 + 1] = FloatToS16(r);
                }
            }
            else if (fmt == AVSampleFormat.AV_SAMPLE_FMT_S16)
            {
                short* src = (short*)frame->data[0];
                if (channels == 2)
                {
                    Buffer.MemoryCopy(src, outS16, samples * 4L, samples * 4L);
                }
                else
                {
                    for (int i = 0; i < samples; i++)
                    {
                        outS16[i * 2] = src[i];
                        outS16[i * 2 + 1] = src[i];
                    }
                }
            }
            else if (fmt == AVSampleFormat.AV_SAMPLE_FMT_S16P)
            {
                short* ch0 = (short*)frame->data[0];
                short* ch1 = channels > 1 ? (short*)frame->data[1] : ch0;
                for (int i = 0; i < samples; i++)
                {
                    outS16[i * 2] = ch0[i];
                    outS16[i * 2 + 1] = ch1[i];
                }
            }
        }
    }

    private static short FloatToS16(float sample)
    {
        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)Math.Clamp((int)MathF.Round(clamped * 32767.0f), short.MinValue, short.MaxValue);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_packet != null)
            {
                fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p);
            }
            if (_frame != null)
            {
                fixed (AVFrame** f = &_frame) ffmpeg.av_frame_free(f);
            }
            if (_codecCtx != null)
            {
                fixed (AVCodecContext** c = &_codecCtx) ffmpeg.avcodec_free_context(c);
            }
        }
    }
}
