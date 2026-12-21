using System.Diagnostics;
using System.Runtime.InteropServices;
using DroidCast.Core.Contracts;
using DroidCast.Core.Diagnostics;
using DroidCast.Core.Protocol;
using FFmpeg.AutoGen;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using D3D11Device = Vortice.Direct3D11.ID3D11Device;
using D3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using D3D11ResultCode = Vortice.DXGI.ResultCode;
using D3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using D3D11VideoContext = Vortice.Direct3D11.ID3D11VideoContext;
using D3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;

namespace DroidCast.Engine.Video;

/// <summary>
/// Hardware-accelerated FFmpeg D3D11VA H.264 decoder and DXGI FlipDiscard swapchain presenter.
/// </summary>
public sealed unsafe class D3D11VideoPipeline : IDisposable
{
    private static readonly AVCodecContext_get_format SelectD3D11FormatDelegate = SelectD3D11Format;

    private readonly object _sync = new();
    private readonly VideoProcessorStream[] _vpStreams = new VideoProcessorStream[1];

    private D3D11Device? _device;
    private D3D11DeviceContext? _context;
    private D3D11VideoDevice? _videoDevice;
    private D3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _videoProcessor;
    private ID3D11VideoProcessorOutputView? _vpOutputView;
    private IDXGISwapChain1? _swapChain;

    private bool _allowTearing;
    private int _width;
    private int _height;
    private int _vpInputWidth;
    private int _vpInputHeight;
    private int _lastSrcWidth;
    private int _lastSrcHeight;
    private int _lastDstWidth;
    private int _lastDstHeight;
    private long _decodeErrors;
    private long _lastPresentTimestamp;
    private ulong _lastPtsUs;
    private double _smoothedRenderFps = 60.0;
    private double _smoothedCaptureFps = 60.0;
    private uint _activeCodecId = ScrcpyFrameParser.CodecH264;
    private bool _aspectFill;
    private FrameTimingSnapshot _lastSnapshot;
    private bool _disposed;

    private AVBufferRef* _hwDeviceCtx;
    private AVCodecContext* _codecCtx;
    private AVFrame* _frame;
    private AVPacket* _packet;

    public FrameTimingSnapshot LastSnapshot
    {
        get
        {
            lock (_sync)
            {
                return _lastSnapshot;
            }
        }
    }

    /// <summary>
    /// Resolves the directory containing FFmpeg 7.x shared DLLs (<c>avcodec-*.dll</c>).
    /// </summary>
    public static string ResolveFFmpegRootPath()
    {
        if (HasAvCodecDll(AppContext.BaseDirectory))
        {
            return AppContext.BaseDirectory;
        }

        string appRelativeNative = Path.Combine(AppContext.BaseDirectory, "native-deps", "ffmpeg");
        if (HasAvCodecDll(appRelativeNative))
        {
            return appRelativeNative;
        }

        string cwdNative = Path.Combine(Environment.CurrentDirectory, "native-deps", "ffmpeg");
        if (HasAvCodecDll(cwdNative))
        {
            return cwdNative;
        }

        DirectoryInfo? probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 6 && probe is not null; depth++)
        {
            string candidate = Path.Combine(probe.FullName, "native-deps", "ffmpeg");
            if (HasAvCodecDll(candidate))
            {
                return candidate;
            }

            probe = probe.Parent;
        }

        return Directory.Exists(appRelativeNative) ? appRelativeNative : AppContext.BaseDirectory;
    }

    /// <summary>
    /// Initializes the D3D11 device, multithread protection, DXGI FlipDiscard swapchain, VideoProcessor, and FFmpeg D3D11VA context.
    /// </summary>
    public void Initialize(nint hwnd, int width, int height)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Guard.Requires(_device is null && _swapChain is null, "D3D11VideoPipeline is already initialized.");
            Guard.Requires(hwnd != nint.Zero, "HWND must be non-zero.");

            _width = Math.Max(1, width);
            _height = Math.Max(1, height);

            ffmpeg.RootPath = ResolveFFmpegRootPath();

            try
            {
                D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                    out _device,
                    out _context).CheckError();

                using (ID3D11Multithread multithread = _device!.QueryInterface<ID3D11Multithread>())
                {
                    multithread.SetMultithreadProtected(true);
                }

                _videoDevice = _device.QueryInterface<D3D11VideoDevice>();
                _videoContext = _context!.QueryInterface<D3D11VideoContext>();

                using IDXGIDevice1 dxgiDevice = _device.QueryInterface<IDXGIDevice1>();
                dxgiDevice.MaximumFrameLatency = 1;
                using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
                using IDXGIFactory2 factory2 = adapter.GetParent<IDXGIFactory2>();
                using IDXGIFactory5? factory5 = factory2.QueryInterfaceOrNull<IDXGIFactory5>();
                _allowTearing = factory5 is not null && factory5.PresentAllowTearing;

                var swapChainDesc = new SwapChainDescription1
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    Format = Format.B8G8R8A8_UNorm,
                    BufferCount = 2,
                    BufferUsage = Usage.RenderTargetOutput,
                    SampleDescription = new SampleDescription(1, 0),
                    SwapEffect = SwapEffect.FlipDiscard,
                    Flags = _allowTearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None
                };

                _swapChain = factory2.CreateSwapChainForHwnd(_device, hwnd, swapChainDesc);
                factory2.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

                InitializeVideoProcessor(_width, _height, _width, _height);
                InitializeFFmpegD3D11VA();
            }
            catch
            {
                DisposeNativeResources();
                throw;
            }
        }
    }

    /// <summary>
    /// Decodes an H.264 NAL packet via D3D11VA and blits/presents the decoded surface to the DXGI swapchain.
    /// </summary>
    public void DecodeAndPresent(
        ReadOnlySpan<byte> nal,
        ScrcpyPacketMeta meta,
        double socketReadMs,
        long mailboxOverwrites,
        bool present = true)
    {
        if (nal.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _codecCtx == null || _swapChain is null)
            {
                return;
            }

            long t0 = Stopwatch.GetTimestamp();
            int sendResult = SendPacket(nal, meta);

            if (sendResult == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                t0 = DrainDecodedFrames(t0, meta, socketReadMs, mailboxOverwrites, present);
                sendResult = SendPacket(nal, meta);
            }

            if (sendResult < 0)
            {
                Interlocked.Increment(ref _decodeErrors);
                return;
            }

            DrainDecodedFrames(t0, meta, socketReadMs, mailboxOverwrites, present);
        }
    }

    private int SendPacket(ReadOnlySpan<byte> nal, ScrcpyPacketMeta meta)
    {
        fixed (byte* ptr = nal)
        {
            _packet->data = ptr;
            _packet->size = nal.Length;
            _packet->pts = meta.IsConfigPacket ? ffmpeg.AV_NOPTS_VALUE : (long)meta.PtsUs;

            int result = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
            _packet->data = null;
            _packet->size = 0;
            return result;
        }
    }

    private long DrainDecodedFrames(
        long startTimestamp,
        ScrcpyPacketMeta meta,
        double socketReadMs,
        long mailboxOverwrites,
        bool present)
    {
        long t0 = startTimestamp;
        while (ffmpeg.avcodec_receive_frame(_codecCtx, _frame) == 0)
        {
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                if (present)
                {
                    PresentD3D11Frame(_frame);
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_frame);
            }

            long t2 = Stopwatch.GetTimestamp();
            double decodeMs = Math.Max(0.0, Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds);
            double presentMs = Math.Max(0.0, Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds);

            UpdateFpsEstimates(t2, meta);

            _lastSnapshot = new FrameTimingSnapshot(
                _smoothedCaptureFps,
                _smoothedRenderFps,
                Math.Max(0.0, socketReadMs),
                decodeMs,
                presentMs,
                Math.Max(0, mailboxOverwrites),
                Interlocked.Read(ref _decodeErrors));

            t0 = t2;
        }

        return t0;
    }

    /// <summary>
    /// Resizes the DXGI swapchain backbuffers and reconfigures the D3D11 video processor output dimensions.
    /// </summary>
    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _swapChain is null || _videoDevice is null)
            {
                return;
            }

            _width = width;
            _height = height;

            ReleaseVideoProcessorResources();

            _swapChain.ResizeBuffers(
                2,
                (uint)_width,
                (uint)_height,
                Format.B8G8R8A8_UNorm,
                _allowTearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None);

            int inputW = _vpInputWidth > 0 ? _vpInputWidth : _width;
            int inputH = _vpInputHeight > 0 ? _vpInputHeight : _height;
            InitializeVideoProcessor(inputW, inputH, _width, _height);
        }
    }

    private void InitializeVideoProcessor(int inputWidth, int inputHeight, int outputWidth, int outputHeight)
    {
        _vpInputWidth = Math.Max(1, inputWidth);
        _vpInputHeight = Math.Max(1, inputHeight);

        ReleaseVideoProcessorResources();

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)_vpInputWidth,
            InputHeight = (uint)_vpInputHeight,
            OutputWidth = (uint)Math.Max(1, outputWidth),
            OutputHeight = (uint)Math.Max(1, outputHeight),
            Usage = VideoUsage.PlaybackNormal
        };

        _vpEnum = _videoDevice!.CreateVideoProcessorEnumerator(contentDesc);
        _videoProcessor = _videoDevice.CreateVideoProcessor(_vpEnum, 0);
        _lastSrcWidth = 0;
        _lastSrcHeight = 0;
        _lastDstWidth = 0;
        _lastDstHeight = 0;
        _videoContext!.VideoProcessorSetOutputBackgroundColor(
            _videoProcessor,
            false,
            new VideoColor { Rgba = new VideoColorRgba { R = 0f, G = 0f, B = 0f, A = 1f } });
        ApplyGameGraphicsFilterUnlocked();

        using D3D11Texture2D backBuffer = _swapChain!.GetBuffer<D3D11Texture2D>(0);
        var outDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D
        };
        _vpOutputView = _videoDevice.CreateVideoProcessorOutputView(backBuffer, _vpEnum, outDesc);
    }

    public void SetAspectFill(bool aspectFill)
    {
        lock (_sync)
        {
            if (_aspectFill == aspectFill)
            {
                return;
            }

            _aspectFill = aspectFill;
            _lastSrcWidth = 0;
            _lastDstWidth = 0;
        }
    }

    public void ConfigureCodec(uint codecId)
    {
        lock (_sync)
        {
            if (_disposed || _hwDeviceCtx == null || _activeCodecId == codecId)
            {
                return;
            }

            if (codecId != ScrcpyFrameParser.CodecH264 && codecId != ScrcpyFrameParser.CodecH265)
            {
                return;
            }

            if (_codecCtx != null)
            {
                fixed (AVCodecContext** c = &_codecCtx)
                {
                    ffmpeg.avcodec_free_context(c);
                }
            }

            _activeCodecId = codecId;
            OpenVideoDecoderUnlocked(codecId);
        }
    }

    private void ApplyGameGraphicsFilterUnlocked()
    {
        if (_vpEnum is null || _videoProcessor is null || _videoContext is null)
        {
            return;
        }

        VideoProcessorFilterCaps caps = _vpEnum.VideoProcessorCaps.FilterCaps;
        ApplyFilterBoost(caps, VideoProcessorFilterCaps.Saturation, VideoProcessorFilter.Saturation, 0.22);
        ApplyFilterBoost(caps, VideoProcessorFilterCaps.Contrast, VideoProcessorFilter.Contrast, 0.10);
    }

    private void ApplyFilterBoost(
        VideoProcessorFilterCaps caps,
        VideoProcessorFilterCaps requiredCap,
        VideoProcessorFilter filter,
        double boostFraction)
    {
        if ((caps & requiredCap) == 0)
        {
            return;
        }

        try
        {
            _vpEnum!.GetVideoProcessorFilterRange(filter, out VideoProcessorFilterRange range);
            int span = Math.Max(0, range.Maximum - range.Default);
            int level = Math.Clamp(range.Default + (int)Math.Round(span * boostFraction), range.Minimum, range.Maximum);
            _videoContext!.VideoProcessorSetStreamFilter(_videoProcessor!, 0, filter, true, level);
        }
        catch
        {
            // Ignore driver-specific filter rejection to keep video pipeline running.
        }
    }

    private void ReleaseVideoProcessorResources()
    {
        _vpOutputView?.Dispose();
        _vpOutputView = null;
        _videoProcessor?.Dispose();
        _videoProcessor = null;
        _vpEnum?.Dispose();
        _vpEnum = null;
    }

    private void InitializeFFmpegD3D11VA()
    {
        _hwDeviceCtx = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        Guard.Requires(_hwDeviceCtx != null, "av_hwdevice_ctx_alloc failed.");

        AVHWDeviceContext* hwCtx = (AVHWDeviceContext*)_hwDeviceCtx->data;
        AVD3D11VADeviceContext* d3dCtx = (AVD3D11VADeviceContext*)hwCtx->hwctx;

        Marshal.AddRef(_device!.NativePointer);
        Marshal.AddRef(_context!.NativePointer);
        Marshal.AddRef(_videoDevice!.NativePointer);
        Marshal.AddRef(_videoContext!.NativePointer);

        d3dCtx->device = (FFmpeg.AutoGen.ID3D11Device*)_device.NativePointer;
        d3dCtx->device_context = (FFmpeg.AutoGen.ID3D11DeviceContext*)_context.NativePointer;
        d3dCtx->video_device = (FFmpeg.AutoGen.ID3D11VideoDevice*)_videoDevice.NativePointer;
        d3dCtx->video_context = (FFmpeg.AutoGen.ID3D11VideoContext*)_videoContext.NativePointer;

        int hwInit = ffmpeg.av_hwdevice_ctx_init(_hwDeviceCtx);
        Guard.Requires(hwInit >= 0, $"av_hwdevice_ctx_init failed ({hwInit}).");

        OpenVideoDecoderUnlocked(_activeCodecId);

        _frame = ffmpeg.av_frame_alloc();
        Guard.Requires(_frame != null, "av_frame_alloc failed.");

        _packet = ffmpeg.av_packet_alloc();
        Guard.Requires(_packet != null, "av_packet_alloc failed.");
    }

    private void OpenVideoDecoderUnlocked(uint codecId)
    {
        AVCodecID avCodecId = codecId == ScrcpyFrameParser.CodecH265
            ? AVCodecID.AV_CODEC_ID_HEVC
            : AVCodecID.AV_CODEC_ID_H264;
        AVCodec* codec = ffmpeg.avcodec_find_decoder(avCodecId);
        Guard.Requires(codec != null, $"Video decoder {avCodecId} not found.");

        _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        Guard.Requires(_codecCtx != null, "avcodec_alloc_context3 failed.");

        _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);
        _codecCtx->thread_count = 1;
        _codecCtx->thread_type = ffmpeg.FF_THREAD_SLICE;
        _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _codecCtx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
        _codecCtx->get_format = SelectD3D11FormatDelegate;

        int openResult = ffmpeg.avcodec_open2(_codecCtx, codec, null);
        Guard.Requires(openResult >= 0, $"avcodec_open2 failed ({openResult}).");
    }

    private static AVPixelFormat SelectD3D11Format(AVCodecContext* ctx, AVPixelFormat* pixFmts)
    {
        for (AVPixelFormat* p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == AVPixelFormat.AV_PIX_FMT_D3D11)
            {
                return *p;
            }
        }

        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    private void PresentD3D11Frame(AVFrame* frame)
    {
        if (frame->format != (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            Interlocked.Increment(ref _decodeErrors);
            return;
        }

        nint texPtr = (nint)frame->data[0];
        uint arraySlice = (uint)(nint)frame->data[1];
        if (texPtr == nint.Zero || _vpOutputView is null)
        {
            return;
        }

        Marshal.AddRef(texPtr);
        using var inputTex = new D3D11Texture2D(texPtr);
        Texture2DDescription texDesc = inputTex.Description;
        if ((int)texDesc.Width != _vpInputWidth || (int)texDesc.Height != _vpInputHeight)
        {
            InitializeVideoProcessor((int)texDesc.Width, (int)texDesc.Height, _width, _height);
        }

        int frameWidth = frame->width > 0 ? frame->width : (int)texDesc.Width;
        int frameHeight = frame->height > 0 ? frame->height : (int)texDesc.Height;

        var inDesc = new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = arraySlice }
        };

        using ID3D11VideoProcessorInputView inView = _videoDevice!.CreateVideoProcessorInputView(inputTex, _vpEnum!, inDesc);

        if (frameWidth != _lastSrcWidth || frameHeight != _lastSrcHeight ||
            _width != _lastDstWidth || _height != _lastDstHeight)
        {
            var sourceRect = new RawRect(0, 0, frameWidth, frameHeight);
            var destRect = _aspectFill
                ? ComputeSmartFullscreenDestRect(frameWidth, frameHeight, _width, _height)
                : ComputeAspectFitRect(frameWidth, frameHeight, _width, _height);
            var outputRect = new RawRect(0, 0, _width, _height);

            _videoContext!.VideoProcessorSetStreamSourceRect(_videoProcessor!, 0, true, sourceRect);
            _videoContext.VideoProcessorSetStreamDestRect(_videoProcessor!, 0, true, destRect);
            _videoContext.VideoProcessorSetOutputTargetRect(_videoProcessor!, true, outputRect);

            _lastSrcWidth = frameWidth;
            _lastSrcHeight = frameHeight;
            _lastDstWidth = _width;
            _lastDstHeight = _height;
        }

        _vpStreams[0] = new VideoProcessorStream
        {
            Enable = true,
            InputSurface = inView
        };

        try
        {
            _videoContext!.VideoProcessorBlt(_videoProcessor!, _vpOutputView!, 0, 1, _vpStreams);
        }
        finally
        {
            _vpStreams[0] = default;
        }

        PresentFlags presentFlags = _allowTearing ? PresentFlags.AllowTearing : PresentFlags.None;
        SharpGen.Runtime.Result res = _swapChain!.Present(0, presentFlags);
        if (res == D3D11ResultCode.DeviceRemoved || res == D3D11ResultCode.DeviceReset)
        {
            throw new InvalidOperationException("D3D11 device lost; reinitialization required.");
        }
    }

    public static RawRect ComputeSmartFullscreenDestRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
        {
            return new RawRect(0, 0, Math.Max(1, dstWidth), Math.Max(1, dstHeight));
        }

        // Preserve 100% uncropped game frame and cap aspect expansion at 8% to avoid overstretching.
        const double maxStretchRatio = 1.08;
        RawRect fit = ComputeAspectFitRect(srcWidth, srcHeight, dstWidth, dstHeight);
        int fitW = fit.Right - fit.Left;
        int fitH = fit.Bottom - fit.Top;

        if (fitH < dstHeight)
        {
            int softH = Math.Min(dstHeight, (int)Math.Round(fitH * maxStretchRatio));
            int top = (dstHeight - softH) / 2;
            return new RawRect(0, top, dstWidth, top + softH);
        }

        if (fitW < dstWidth)
        {
            int softW = Math.Min(dstWidth, (int)Math.Round(fitW * maxStretchRatio));
            int left = (dstWidth - softW) / 2;
            return new RawRect(left, 0, left + softW, dstHeight);
        }

        return fit;
    }

    public static RawRect ComputeAspectFillSourceRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
        {
            return new RawRect(0, 0, Math.Max(1, srcWidth), Math.Max(1, srcHeight));
        }

        double srcAspect = (double)srcWidth / srcHeight;
        double dstAspect = (double)dstWidth / dstHeight;

        if (srcAspect > dstAspect)
        {
            int cropWidth = Math.Clamp((int)Math.Round(srcHeight * dstAspect), 1, srcWidth);
            int left = (srcWidth - cropWidth) / 2;
            return new RawRect(left, 0, left + cropWidth, srcHeight);
        }

        int cropHeight = Math.Clamp((int)Math.Round(srcWidth / dstAspect), 1, srcHeight);
        int top = (srcHeight - cropHeight) / 2;
        return new RawRect(0, top, srcWidth, top + cropHeight);
    }

    public static RawRect ComputeAspectFitRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
        {
            return new RawRect(0, 0, Math.Max(1, dstWidth), Math.Max(1, dstHeight));
        }

        double srcAspect = (double)srcWidth / srcHeight;
        double dstAspect = (double)dstWidth / dstHeight;

        if (srcAspect > dstAspect)
        {
            int fitHeight = Math.Clamp((int)Math.Round(dstWidth / srcAspect), 1, dstHeight);
            int top = (dstHeight - fitHeight) / 2;
            return new RawRect(0, top, dstWidth, top + fitHeight);
        }

        int fitWidth = Math.Clamp((int)Math.Round(dstHeight * srcAspect), 1, dstWidth);
        int left = (dstWidth - fitWidth) / 2;
        return new RawRect(left, 0, left + fitWidth, dstHeight);
    }

    private void UpdateFpsEstimates(long presentTimestamp, ScrcpyPacketMeta meta)
    {
        if (_lastPresentTimestamp != 0)
        {
            double elapsedSec = Stopwatch.GetElapsedTime(_lastPresentTimestamp, presentTimestamp).TotalSeconds;
            if (elapsedSec > 0.0001 && elapsedSec < 2.0)
            {
                double instantRenderFps = 1.0 / elapsedSec;
                _smoothedRenderFps = (_smoothedRenderFps * 0.85) + (instantRenderFps * 0.15);
            }
        }
        _lastPresentTimestamp = presentTimestamp;

        if (!meta.IsConfigPacket && meta.PtsUs > _lastPtsUs)
        {
            ulong deltaUs = meta.PtsUs - _lastPtsUs;
            if (deltaUs >= 1_000 && deltaUs <= 2_000_000)
            {
                double instantCaptureFps = 1_000_000.0 / deltaUs;
                _smoothedCaptureFps = (_smoothedCaptureFps * 0.85) + (instantCaptureFps * 0.15);
            }
            _lastPtsUs = meta.PtsUs;
        }
        else if (!meta.IsConfigPacket && _lastPtsUs == 0 && meta.PtsUs > 0)
        {
            _lastPtsUs = meta.PtsUs;
        }
    }

    private static bool HasAvCodecDll(string directory) =>
        Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory, "avcodec-*.dll", SearchOption.TopDirectoryOnly).Any();

    private void DisposeNativeResources()
    {
        _vpStreams[0] = default;

        if (_packet != null)
        {
            fixed (AVPacket** p = &_packet)
            {
                ffmpeg.av_packet_free(p);
            }
        }

        if (_frame != null)
        {
            fixed (AVFrame** f = &_frame)
            {
                ffmpeg.av_frame_free(f);
            }
        }

        if (_codecCtx != null)
        {
            fixed (AVCodecContext** c = &_codecCtx)
            {
                ffmpeg.avcodec_free_context(c);
            }
        }

        if (_hwDeviceCtx != null)
        {
            fixed (AVBufferRef** h = &_hwDeviceCtx)
            {
                ffmpeg.av_buffer_unref(h);
            }
        }

        ReleaseVideoProcessorResources();
        _swapChain?.Dispose();
        _swapChain = null;
        _videoContext?.Dispose();
        _videoContext = null;
        _videoDevice?.Dispose();
        _videoDevice = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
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
            DisposeNativeResources();
        }
    }
}
