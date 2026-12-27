using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.Direct3D9;
using Buffer11 = SharpDX.Direct3D11.Buffer;
using Device9 = SharpDX.Direct3D9.Device;
using Device11 = SharpDX.Direct3D11.Device;
using DeviceContext11 = SharpDX.Direct3D11.DeviceContext;
using D3D9 = SharpDX.Direct3D9;
using D3D11 = SharpDX.Direct3D11;

namespace Zoc.App.Services;

/// <summary>
/// GPU-рендер анимированных обоев: полноэкранный HLSL-шейдер рисует живой фон
/// в общую D3D11/D3D9Ex-текстуру, которая выводится в WPF через D3DImage.
/// Фоновый планировщик будит UI-диспетчер 24 раза в секунду, поэтому
/// WPF не крутит цикл кадров на частоте монитора, а нагрузка на CPU и GPU
/// остаётся минимальной. При недоступности GPU рендерер сообщает об ошибке
/// через <see cref="Failed"/>, и фон переключается на WPF-сцену.
/// </summary>
public sealed class GpuBackgroundRenderer : IDisposable
{
    public const int TargetFps = 24;
    private const int MaxTargetDimension = 800;
    private const double ColorTransitionSeconds = 0.85;

    private readonly D3DImage _d3dImage = new();
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Dispatcher? _dispatcher;

    private Device11? _device11;
    private DeviceContext11? _context11;
    private D3D11.VertexShader? _vertexShader;
    private D3D11.PixelShader? _pixelShader;
    private Buffer11? _constantBuffer;
    private RasterizerState? _rasterizerState;
    private Texture2D? _texture11;
    private RenderTargetView? _renderTargetView;

    private D3D9.Direct3DEx? _d3d9;
    private D3D9.DeviceEx? _d3d9Device;
    private D3D9.Texture? _texture9;
    private D3D9.Surface? _surface9;
    private IntPtr _sharedHandle;

    private volatile bool _disposed;
    private bool _initialized;
    private volatile bool _failed;
    private int _pixelWidth;
    private int _pixelHeight;
    private Thread? _schedulerThread;
    private Action? _renderCallback;
    private int _renderQueued;
    private bool _stillRenderPending;
    private long _lastUiRenderTimestamp;
    private bool _uiRenderClockStarted;

    private bool _running;
    private bool _visible;
    private bool _stillFramePending;
    private int _templateIndex;
    private float _scrimTarget;
    private double _time;

    private bool _colorsInitialized;
    private Color _shownAccent = Color.FromRgb(0xCD, 0xB9, 0xFF);
    private Color _shownSecondary = Color.FromRgb(0x7A, 0x8C, 0xFF);
    private Color _shownTertiary = Color.FromRgb(0xFF, 0x8F, 0xB3);
    private Color _shownBase = Color.FromRgb(0x0F, 0x0F, 0x12);
    private Color _targetAccent = Color.FromRgb(0xCD, 0xB9, 0xFF);
    private Color _targetSecondary = Color.FromRgb(0x7A, 0x8C, 0xFF);
    private Color _targetTertiary = Color.FromRgb(0xFF, 0x8F, 0xB3);
    private Color _targetBase = Color.FromRgb(0x0F, 0x0F, 0x12);
    private Color _fromAccent;
    private Color _fromSecondary;
    private Color _fromTertiary;
    private Color _fromBase;
    private double _transitionElapsed = ColorTransitionSeconds;
    private double _transitionDuration = ColorTransitionSeconds;

    public ImageSource ImageSource => _d3dImage;

    public bool IsAvailable => _initialized && !_disposed && !_failed;

    public static string? LastError { get; private set; }

    /// <summary>Возникает на UI-потоке, если GPU-рендер перестал работать и нужен WPF-fallback.</summary>
    public event Action? Failed;

    public bool Initialize()
    {
        if (_initialized)
        {
            return true;
        }

        try
        {
            CreateDevicesAndPipeline();
            _dispatcher = Dispatcher.CurrentDispatcher;
            _renderCallback = RenderCallback;
            _schedulerThread = new Thread(SchedulerLoop)
            {
                IsBackground = true,
                Name = "ZocGpuWallpaperScheduler",
                Priority = ThreadPriority.Normal,
            };
            _schedulerThread.Start();
            _initialized = true;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
            Dispose();
            return false;
        }
    }

    private void Fail(Exception ex)
    {
        if (_failed || _disposed)
        {
            return;
        }

        LastError = ex.GetType().Name + ": " + ex.Message;
        _failed = true;
        lock (_gate)
        {
            _running = false;
            _stillFramePending = false;
            _stillRenderPending = false;
        }

        _wake.Set();
        try
        {
            Failed?.Invoke();
        }
        catch (Exception)
        {
            // Подписчик не должен ломать планировщик.
        }
    }

    private void CreateDevicesAndPipeline()
    {
        _device11 = new Device11(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
        _context11 = _device11.ImmediateContext;

        using (var vsResult = SharpDX.D3DCompiler.ShaderBytecode.Compile(ShaderSource, "VSMain", "vs_5_0", SharpDX.D3DCompiler.ShaderFlags.OptimizationLevel3))
        {
            if (vsResult.HasErrors || vsResult.Bytecode is null)
            {
                throw new InvalidOperationException("Не удалось скомпилировать вершинный шейдер фона: " + vsResult.Message);
            }

            _vertexShader = new D3D11.VertexShader(_device11, vsResult.Bytecode.Data, null);
        }

        using (var psResult = SharpDX.D3DCompiler.ShaderBytecode.Compile(ShaderSource, "PSMain", "ps_5_0", SharpDX.D3DCompiler.ShaderFlags.OptimizationLevel3))
        {
            if (psResult.HasErrors || psResult.Bytecode is null)
            {
                throw new InvalidOperationException("Не удалось скомпилировать пиксельный шейдер фона: " + psResult.Message);
            }

            _pixelShader = new D3D11.PixelShader(_device11, psResult.Bytecode.Data, null);
        }

        var bufferDescription = new BufferDescription
        {
            SizeInBytes = Marshal.SizeOf<ShaderConstants>(),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ConstantBuffer,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
            StructureByteStride = 0,
        };
        _constantBuffer = new Buffer11(_device11, bufferDescription);

        var rasterizerDescription = RasterizerStateDescription.Default();
        rasterizerDescription.CullMode = CullMode.None;
        rasterizerDescription.FillMode = D3D11.FillMode.Solid;
        _rasterizerState = new RasterizerState(_device11, rasterizerDescription);

        // D3D9Ex-устройство нужно только для общей поверхности, которую принимает D3DImage.
        _d3d9 = new D3D9.Direct3DEx();
        var presentParameters = new PresentParameters
        {
            Windowed = true,
            SwapEffect = D3D9.SwapEffect.Discard,
            DeviceWindowHandle = GetDesktopWindow(),
            PresentationInterval = D3D9.PresentInterval.Immediate,
            BackBufferFormat = D3D9.Format.Unknown,
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferCount = 1,
            EnableAutoDepthStencil = false,
            AutoDepthStencilFormat = D3D9.Format.Unknown,
            MultiSampleType = D3D9.MultisampleType.None,
            MultiSampleQuality = 0,
        };
        _d3d9Device = new D3D9.DeviceEx(
            _d3d9,
            0,
            D3D9.DeviceType.Hardware,
            GetDesktopWindow(),
            D3D9.CreateFlags.HardwareVertexProcessing | D3D9.CreateFlags.FpuPreserve,
            presentParameters);
    }

    public static (int Width, int Height) ComputeTargetSize(double dipWidth, double dipHeight, double dpiScaleX, double dpiScaleY)
    {
        if (dipWidth < 2 || dipHeight < 2)
        {
            return (0, 0);
        }

        var pixelWidth = Math.Max(2.0, dipWidth * Math.Max(1.0, dpiScaleX));
        var pixelHeight = Math.Max(2.0, dipHeight * Math.Max(1.0, dpiScaleY));
        var scale = Math.Min(1.0, MaxTargetDimension / Math.Max(pixelWidth, pixelHeight));
        var width = Math.Max(320, (int)Math.Round(pixelWidth * scale));
        var height = Math.Max(180, (int)Math.Round(pixelHeight * scale));
        return (width, height);
    }

    public void Resize(int pixelWidth, int pixelHeight)
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        pixelWidth = Math.Max(16, pixelWidth);
        pixelHeight = Math.Max(16, pixelHeight);

        if (pixelWidth == _pixelWidth && pixelHeight == _pixelHeight && _surface9 is not null)
        {
            return;
        }

        try
        {
            lock (_gate)
            {
                CreateSizeResourcesLocked(pixelWidth, pixelHeight);
                _pixelWidth = pixelWidth;
                _pixelHeight = pixelHeight;
                _stillFramePending = _visible && !_running;
                _uiRenderClockStarted = false;
            }

            _wake.Set();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void CreateSizeResourcesLocked(int width, int height)
    {
        if (_device11 is null || _d3d9Device is null || _d3dImage is null)
        {
            throw new InvalidOperationException("GPU-устройство не инициализировано.");
        }

        var oldTexture9 = _texture9;
        var oldSurface9 = _surface9;
        var oldTexture11 = _texture11;
        var oldRenderTargetView = _renderTargetView;

        _sharedHandle = IntPtr.Zero;
        var newTexture9 = new D3D9.Texture(
            _d3d9Device,
            width,
            height,
            1,
            D3D9.Usage.RenderTarget,
            D3D9.Format.A8R8G8B8,
            D3D9.Pool.Default,
            ref _sharedHandle);
        D3D9.Surface? newSurface9 = null;
        Texture2D? newTexture11 = null;
        RenderTargetView? newRenderTargetView = null;
        try
        {
            newSurface9 = newTexture9.GetSurfaceLevel(0);
            newTexture11 = _device11.OpenSharedResource<Texture2D>(_sharedHandle);
            newRenderTargetView = new RenderTargetView(_device11, newTexture11);

            // D3DImage.SetBackBuffer и AddDirtyRect разрешены только под Lock/Unlock.
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, newSurface9.NativePointer);
                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }
        catch (Exception)
        {
            newRenderTargetView?.Dispose();
            newTexture11?.Dispose();
            newSurface9?.Dispose();
            newTexture9.Dispose();
            throw;
        }

        _texture9 = newTexture9;
        _surface9 = newSurface9;
        _texture11 = newTexture11;
        _renderTargetView = newRenderTargetView;
        oldRenderTargetView?.Dispose();
        oldTexture11?.Dispose();
        oldSurface9?.Dispose();
        oldTexture9?.Dispose();
    }

    private void InvalidateSizeResourcesLocked()
    {
        _renderTargetView?.Dispose();
        _renderTargetView = null;
        _texture11?.Dispose();
        _texture11 = null;
        _surface9?.Dispose();
        _surface9 = null;
        _texture9?.Dispose();
        _texture9 = null;
    }

    public void UpdateState(
        bool running,
        bool visible,
        int templateIndex,
        Color accent,
        Color secondary,
        Color tertiary,
        Color baseColor,
        float scrimOpacity)
    {
        if (_disposed || !_initialized || _failed)
        {
            return;
        }

        lock (_gate)
        {
            var wasRunning = _running;
            _visible = visible;
            _running = running && visible;
            _templateIndex = Math.Clamp(templateIndex, 0, 3);
            _scrimTarget = Math.Clamp(scrimOpacity, 0f, 0.9f);

            var colorsChanged = !_colorsInitialized
                                || accent != _targetAccent
                                || secondary != _targetSecondary
                                || tertiary != _targetTertiary
                                || baseColor != _targetBase;
            if (colorsChanged)
            {
                _targetAccent = accent;
                _targetSecondary = secondary;
                _targetTertiary = tertiary;
                _targetBase = baseColor;
                if (_colorsInitialized && wasRunning && _running)
                {
                    _fromAccent = _shownAccent;
                    _fromSecondary = _shownSecondary;
                    _fromTertiary = _shownTertiary;
                    _fromBase = _shownBase;
                    _transitionElapsed = 0;
                    _transitionDuration = ColorTransitionSeconds;
                }
                else
                {
                    _shownAccent = _targetAccent;
                    _shownSecondary = _targetSecondary;
                    _shownTertiary = _targetTertiary;
                    _shownBase = _targetBase;
                    _transitionElapsed = _transitionDuration;
                }

                _colorsInitialized = true;
            }

            if (_running && !wasRunning)
            {
                // После паузы (сворачивание/уменьшенные анимации) не догоняем старую палитру.
                _shownAccent = _targetAccent;
                _shownSecondary = _targetSecondary;
                _shownTertiary = _targetTertiary;
                _shownBase = _targetBase;
                _transitionElapsed = _transitionDuration;
                _uiRenderClockStarted = false;
            }

            if (!_running && _visible)
            {
                _stillFramePending = true;
            }

            if (_running || _stillFramePending || wasRunning)
            {
                _wake.Set();
            }
        }
    }

    /// <summary>
    /// Планировщик в фоновом потоке будит UI-диспетчер ровно 24 раза в секунду.
    /// В отличие от CompositionTarget.Rendering, WPF не крутит цикл кадров
    /// на частоте монитора между кадрами обоев.
    /// </summary>
    private void SchedulerLoop()
    {
        var frameTicks = Stopwatch.Frequency / TargetFps;
        var nextFrame = Stopwatch.GetTimestamp();

        while (!_disposed)
        {
            bool wantRun;
            bool wantStill;
            lock (_gate)
            {
                wantRun = _running && _visible && _pixelWidth > 0 && _pixelHeight > 0;
                wantStill = !wantRun && _stillFramePending && _pixelWidth > 0 && _pixelHeight > 0;
            }

            if (!wantRun && !wantStill)
            {
                _wake.WaitOne(250);
                nextFrame = Stopwatch.GetTimestamp();
                continue;
            }

            if (wantStill)
            {
                lock (_gate)
                {
                    _stillFramePending = false;
                    _stillRenderPending = true;
                }

                QueueRender();
                _wake.WaitOne(250);
                nextFrame = Stopwatch.GetTimestamp();
                continue;
            }

            var now = Stopwatch.GetTimestamp();
            if (now < nextFrame)
            {
                var waitMs = (int)((nextFrame - now) * 1000L / Stopwatch.Frequency);
                _wake.WaitOne(Math.Max(1, waitMs));
                continue;
            }

            nextFrame += frameTicks;
            if (nextFrame < now)
            {
                nextFrame = now + frameTicks;
            }

            QueueRender();
        }
    }

    private void QueueRender()
    {
        if (_disposed || _dispatcher is null || _renderCallback is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _renderQueued, 1) == 1)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, _renderCallback);
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _renderQueued, 0);
        }
    }

    private void RenderCallback()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        if (_disposed || _failed)
        {
            return;
        }

        bool run;
        bool still;
        lock (_gate)
        {
            run = _running && _visible && _pixelWidth > 0 && _pixelHeight > 0;
            still = !run && _stillRenderPending && _pixelWidth > 0 && _pixelHeight > 0;
            _stillRenderPending = false;
        }

        double dt = 0;
        if (run)
        {
            var now = Stopwatch.GetTimestamp();
            if (_uiRenderClockStarted)
            {
                dt = Math.Clamp((now - _lastUiRenderTimestamp) / (double)Stopwatch.Frequency, 0.0, 2.5 / TargetFps);
            }

            _uiRenderClockStarted = true;
            _lastUiRenderTimestamp = now;
        }
        else if (!still)
        {
            _uiRenderClockStarted = false;
            return;
        }

        try
        {
            RenderFrame(dt);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void RenderFrame(double dt)
    {
        if (_device11 is null
            || _context11 is null
            || _vertexShader is null
            || _pixelShader is null
            || _constantBuffer is null
            || _rasterizerState is null
            || _renderTargetView is null)
        {
            return;
        }

        if (dt > 0)
        {
            _time += dt;
            if (_time > 100000.0)
            {
                _time -= 100000.0;
            }
        }

        if (_transitionElapsed < _transitionDuration)
        {
            _transitionElapsed = Math.Min(_transitionDuration, _transitionElapsed + dt);
            var progress = Math.Clamp(_transitionElapsed / Math.Max(0.05, _transitionDuration), 0.0, 1.0);
            var eased = progress < 0.5 ? 4 * progress * progress * progress : 1 - Math.Pow(-2 * progress + 2, 3) / 2;
            _shownAccent = Mix(_fromAccent, _targetAccent, eased);
            _shownSecondary = Mix(_fromSecondary, _targetSecondary, eased);
            _shownTertiary = Mix(_fromTertiary, _targetTertiary, eased);
            _shownBase = Mix(_fromBase, _targetBase, eased);
            if (progress >= 1.0)
            {
                _shownAccent = _targetAccent;
                _shownSecondary = _targetSecondary;
                _shownTertiary = _targetTertiary;
                _shownBase = _targetBase;
            }
        }

        var constants = new ShaderConstants
        {
            Time = (float)_time,
            Width = _pixelWidth,
            Height = _pixelHeight,
            Template = _templateIndex,
            AccentR = _shownAccent.R / 255f,
            AccentG = _shownAccent.G / 255f,
            AccentB = _shownAccent.B / 255f,
            AccentA = 1f,
            SecondaryR = _shownSecondary.R / 255f,
            SecondaryG = _shownSecondary.G / 255f,
            SecondaryB = _shownSecondary.B / 255f,
            SecondaryA = 1f,
            TertiaryR = _shownTertiary.R / 255f,
            TertiaryG = _shownTertiary.G / 255f,
            TertiaryB = _shownTertiary.B / 255f,
            TertiaryA = 1f,
            BaseR = _shownBase.R / 255f,
            BaseG = _shownBase.G / 255f,
            BaseB = _shownBase.B / 255f,
            BaseA = 1f,
            Scrim = _scrimTarget,
            Aspect = (float)_pixelWidth / Math.Max(1, _pixelHeight),
            Pad0 = 0f,
            Pad1 = 0f,
        };

        _context11.UpdateSubresource(ref constants, _constantBuffer);

        _d3dImage.Lock();
        try
        {
            _context11.OutputMerger.SetTargets(_renderTargetView);
            _context11.Rasterizer.SetViewport(0, 0, _pixelWidth, _pixelHeight, 0f, 1f);
            _context11.Rasterizer.State = _rasterizerState;
            _context11.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context11.InputAssembler.InputLayout = null;
            _context11.VertexShader.Set(_vertexShader);
            _context11.PixelShader.Set(_pixelShader);
            _context11.PixelShader.SetConstantBuffer(0, _constantBuffer);
            _context11.Draw(3, 0);
            _context11.Flush();
            _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _pixelWidth, _pixelHeight));
        }
        finally
        {
            _d3dImage.Unlock();
        }
    }

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        static byte MixByte(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
        return Color.FromRgb(
            MixByte(from.R, to.R, amount),
            MixByte(from.G, to.G, amount),
            MixByte(from.B, to.B, amount));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _initialized = false;
        try
        {
            _wake.Set();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        if (_schedulerThread is not null && Thread.CurrentThread != _schedulerThread)
        {
            try
            {
                _schedulerThread.Join(500);
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        }

        try
        {
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        InvalidateSizeResourcesLocked();
        _rasterizerState?.Dispose();
        _constantBuffer?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        _context11?.Dispose();
        _device11?.Dispose();
        _d3d9Device?.Dispose();
        _d3d9?.Dispose();
        _wake.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderConstants
    {
        public float Time;
        public float Width;
        public float Height;
        public float Template;
        public float AccentR;
        public float AccentG;
        public float AccentB;
        public float AccentA;
        public float SecondaryR;
        public float SecondaryG;
        public float SecondaryB;
        public float SecondaryA;
        public float TertiaryR;
        public float TertiaryG;
        public float TertiaryB;
        public float TertiaryA;
        public float BaseR;
        public float BaseG;
        public float BaseB;
        public float BaseA;
        public float Scrim;
        public float Aspect;
        public float Pad0;
        public float Pad1;
    }

    private const string ShaderSource = """
        cbuffer Params : register(b0)
        {
            float4 gTimeRes;
            float4 gAccent;
            float4 gSecondary;
            float4 gTertiary;
            float4 gBase;
            float4 gMisc;
        };

        struct VSOut
        {
            float4 pos : SV_Position;
            float2 uv : TEXCOORD0;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
            o.uv = uv;
            return o;
        }

        float2 hash22(float2 p)
        {
            float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
            p3 += dot(p3, p3.yzx + 33.33);
            return frac((p3.xx + p3.yz) * p3.zy);
        }

        float glow(float2 d, float sigma)
        {
            return exp(-dot(d, d) / (sigma * sigma));
        }

        float waveLine(float u, float y0, float amp, float phase, float layer)
        {
            float a = sin(u * (1.0 + layer * 0.22) + phase + layer * 0.55);
            float b = sin(u * (2.0 + layer * 0.15) - phase * 0.6 + layer * 0.9);
            float c = sin(u * (3.0 + layer * 0.10) + phase * 0.35 + layer * 0.5);
            return y0 + amp * (0.62 * a + 0.27 * b + 0.11 * c);
        }

        float4 PSMain(VSOut input) : SV_Target
        {
            float t = gTimeRes.x;
            float tmpl = gTimeRes.w;
            float2 uv = input.uv;
            float aspect = gMisc.y;
            float2 p = float2(uv.x * aspect, uv.y);
            float3 acc = gAccent.rgb;
            float3 sec = gSecondary.rgb;
            float3 ter = gTertiary.rgb;
            float3 baseCol = gBase.rgb;
            float3 col = baseCol + lerp(acc, sec, saturate(uv.x * 0.85 + uv.y * 0.15)) * 0.055;

            if (tmpl < 0.5)
            {
                float2 g1 = float2(aspect * (0.28 + 0.12 * sin(t * 0.33)), 0.34 + 0.14 * cos(t * 0.24));
                float2 g2 = float2(aspect * (0.74 + 0.10 * cos(t * 0.30 + 1.1)), 0.60 + 0.14 * sin(t * 0.26 + 0.4));
                float2 g3 = float2(aspect * (0.52 + 0.14 * sin(t * 0.21 + 2.0)), 0.16 + 0.08 * cos(t * 0.35 + 0.3));
                col += acc * 0.42 * glow(p - g1, 0.34);
                col += sec * 0.34 * glow(p - g2, 0.30);
                col += ter * 0.28 * glow(p - g3, 0.24);

                float u = uv.x * 6.2831853;
                for (int i = 0; i < 3; i++)
                {
                    float fi = (float)i;
                    float y0 = 0.13 + fi * 0.17;
                    float speed = (i == 1) ? -0.22 : (0.34 + fi * 0.05);
                    float ph = fi * 1.35 + t * speed;
                    float wave = waveLine(u, y0, 0.075 * (1.0 - fi * 0.12), ph, fi);
                    float d = p.y - wave;
                    float fill = saturate(d * 55.0) * exp(-max(d, 0.0) * 4.4);
                    float edge = exp(-abs(d) * 75.0);
                    float shimmer = 0.75 + 0.25 * sin(u * 2.0 + t * 0.55 + fi * 1.7);
                    float3 c = (i == 0) ? acc : ((i == 1) ? sec : ter);
                    col = lerp(col, c, saturate(fill * 0.30 * shimmer));
                    col += c * edge * 0.14 * shimmer;
                }
            }
            else if (tmpl < 1.5)
            {
                float2 g1 = float2(aspect * (0.30 + 0.08 * sin(t * 0.27)), 0.36 + 0.08 * cos(t * 0.23));
                float2 g2 = float2(aspect * (0.76 + 0.06 * cos(t * 0.29 + 1.2)), 0.64 + 0.08 * sin(t * 0.21));
                col += acc * 0.26 * glow(p - g1, 0.34);
                col += sec * 0.22 * glow(p - g2, 0.31);

                const float grid = 5.0;
                float2 gp = p * grid;
                float2 cellBase = floor(gp);
                float2 cellWorld = 1.0 / grid;
                float3 particles = float3(0.0, 0.0, 0.0);
                for (int j = -1; j <= 1; j++)
                {
                    for (int i = -1; i <= 1; i++)
                    {
                        float2 cell = cellBase + float2((float)i, (float)j);
                        float2 seed = hash22(cell);
                        float2 seed2 = hash22(cell + 17.3);
                        float2 center = cell + 0.5 + 0.36 * sin(t * (float2(0.26, 0.22) + seed.yx * 0.28) + seed2 * 6.2831853);
                        float2 d = (gp - center) * cellWorld;
                        float r = cellWorld * (0.078 + 0.105 * seed.x);
                        float g = exp(-dot(d, d) / (r * r));
                        float tw = 0.64 + 0.36 * sin(t * (0.8 + 1.3 * seed.y) + seed.x * 9.0);
                        float3 pc = lerp(sec, ter, seed.y);
                        if (seed.x > 0.72)
                        {
                            pc = acc;
                        }

                        particles += pc * g * tw * (0.55 + 0.45 * seed.x);
                    }
                }

                col += particles * 0.42;
            }
            else if (tmpl < 2.5)
            {
                float2 g1 = float2(aspect * (0.20 + 0.10 * sin(t * 0.27)), 0.30 + 0.08 * cos(t * 0.23));
                float2 g2 = float2(aspect * (0.80 + 0.08 * cos(t * 0.29 + 1.2)), 0.70 + 0.08 * sin(t * 0.21));
                col += acc * 0.32 * glow(p - g1, 0.30);
                col += sec * 0.28 * glow(p - g2, 0.30);

                float u = uv.x * 6.2831853;
                for (int i = 0; i < 4; i++)
                {
                    float fi = (float)i;
                    float y0 = 0.35 + fi * 0.135;
                    float amp = 0.060 * (1.0 - fi * 0.12);
                    float dir = (i == 0 || i == 2) ? 1.0 : -1.0;
                    float ph = fi * 1.35 + t * dir * (0.55 + fi * 0.06);
                    float wave = waveLine(u, y0, amp, ph, fi);
                    float d = p.y - wave;
                    float fill = saturate(d * 55.0) * exp(-max(d, 0.0) * 3.6);
                    float edge = exp(-abs(d) * 75.0);
                    float shimmer = 0.82 + 0.18 * sin(u * 2.0 + t * 0.8 + fi * 1.3);
                    float3 c = (i % 3 == 0) ? acc : ((i % 3 == 1) ? sec : ter);
                    col = lerp(col, c, saturate(fill * 0.27 * shimmer));
                    col += c * edge * 0.13 * shimmer;
                }
            }
            else
            {
                float2 center = float2(aspect * 0.74, 0.56);
                col += acc * (0.30 + 0.03 * sin(t * 0.45)) * glow(p - center, 0.27);
                float2 g2 = float2(aspect * 0.20, 0.80);
                col += sec * 0.20 * glow(p - g2, 0.33);

                float maxDim = max(aspect, 1.0);
                const float deg = 0.0174532925;
                for (int i = 0; i < 4; i++)
                {
                    float fi = (float)i;
                    float3 c = (i == 0) ? acc : ((i == 1) ? sec : ((i == 2) ? ter : acc));
                    float ax = maxDim * (0.24 + fi * 0.08);
                    float ay = ax * (0.34 + fi * 0.025);
                    float angle0 = (i == 0) ? -24.0 : ((i == 1) ? 20.0 : ((i == 2) ? -6.0 : 34.0));
                    float angle = (angle0 + t * ((i == 0 || i == 2) ? 1.25 : -1.1)) * deg;
                    float ca = cos(angle);
                    float sa = sin(angle);
                    float2 q = p - center;
                    float2 rq = float2(ca * q.x + sa * q.y, -sa * q.x + ca * q.y);
                    float f = length(rq / float2(ax, ay));
                    float ringDistance = abs(f - 1.0);
                    float aa = max(fwidth(f) * 1.4, 0.0002);
                    float ringLine = 1.0 - smoothstep(0.0, aa, ringDistance);
                    col = lerp(col, c, ringLine * 0.28);

                    float period = 18.0 + fi * 3.2;
                    float theta = t * (((i == 0 || i == 2) ? 1.0 : -1.0) * 6.2831853 / period) + fi * 1.7 + 0.9;
                    float2 local = float2(ax * cos(theta), ay * sin(theta));
                    float2 dotOffset = float2(ca * local.x - sa * local.y, sa * local.x + ca * local.y);
                    float2 dd = q - dotOffset;
                    float d2 = dot(dd, dd);
                    float core = exp(-d2 * 10500.0);
                    float halo = exp(-d2 * 900.0);
                    col += c * (halo * 0.55 + core * 0.95);
                }
            }

            col = lerp(col, baseCol, saturate(gMisc.x));
            return float4(saturate(col), 1.0);
        }
        """;
}
