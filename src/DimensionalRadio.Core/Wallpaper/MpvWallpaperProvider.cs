namespace DimensionalRadio.Core.Wallpaper;

/// <summary>画质增强开关。RTX/Intel VSR 走 D3D11 硬件滤镜，AMD FSR / Anime4K / NIS 走着色器，去色带走 mpv 内置 deband。</summary>
public sealed record MpvQualityOptions(
    bool EnableVsr,
    bool EnableRtxHdr,
    bool EnableNis,
    bool EnableIntelVsr = false,
    bool EnableDeband = false,
    bool EnableFsr = false,
    bool EnableAnime4K = false)
{
    public static MpvQualityOptions FromSettings(Storage.RadioSettings settings) =>
        new(settings.EnableVsr, settings.EnableRtxHdr, settings.EnableNis,
            settings.EnableIntelVsr, settings.EnableDeband,
            settings.EnableFsr, settings.EnableAnime4K);
}

/// <summary>
/// 基于 libmpv 的壁纸后端：进程内渲染到桌面 WorkerW 层。
///
/// 核心优势是能读真实播放位置（time-pos），进度对齐从"按百分比盲猜"变成闭环校准。
/// 关闭 = 销毁 mpv 实例和窗口，没有外部进程的时序不确定。
/// </summary>
public sealed class MpvWallpaperProvider : IWallpaperProvider
{
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly string _dllPath;
    private readonly int _monitorIndex;

    private MpvInterop? _mpv;
    private DesktopWallpaperWindow? _window;
    private string? _currentPath;
    private MpvQualityOptions _quality = new(false, false, true);
    private bool _qualityDirty;
    private CancellationTokenSource? _eventLoop;
    private bool _disposed;

    public MpvWallpaperProvider(string dllPath, int monitorIndex = 0)
    {
        _dllPath = dllPath;
        _monitorIndex = monitorIndex;
        IsAvailable = CanLoad(dllPath);
    }

    private static bool CanLoad(string dllPath) =>
        !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);

    /// <summary>
    /// 设一个 mpv 参数。设不上不算致命（比如老版本不支持 d3d11-flip），
    /// 但得在日志里留一句，不然下次又是"切了但桌面没画面"查半天。
    /// </summary>
    private static void SetOption(MpvInterop mpv, string name, string value)
    {
        if (mpv.SetOption(name, value)) return;

        RadioLog.Warn($"libmpv 没接受这个参数，跳过了：{name} = {value}");
    }

    public string ProviderName => "libmpv 壁纸";
    public bool IsAvailable { get; }

    public void UpdateQuality(MpvQualityOptions quality)
    {
        _quality = quality;
        _qualityDirty = true;
    }

    public async Task SetSceneAsync(string resourcePath, CancellationToken cancellationToken = default)
    {
        var job = Task.Run(() => SetSceneCore(resourcePath), CancellationToken.None);
        var finished = await Task.WhenAny(job, Task.Delay(SwitchTimeout));

        // mpv 在网络流上卡死时，切场景的调用可能几十秒回不来。
        // 调度循环不能陪着它停，到点就按失败处理。
        if (finished != job) throw new WallpaperException("切换壁纸超时，mpv 那边卡住了");

        await job;
    }

    private void SetSceneCore(string resourcePath)
    {
        lock (_gate)
        {
            if (_disposed) throw new WallpaperException("壁纸后端已经释放了");
            if (!IsAvailable) throw new WallpaperException("没有找到 libmpv DLL，请在设置里指定");
            if (string.IsNullOrWhiteSpace(resourcePath)) throw new WallpaperException("这个场景还没有指定壁纸文件");
            if (!File.Exists(resourcePath)) throw new WallpaperException($"壁纸文件不存在：{resourcePath}");

            // 已经有一份能用的 mpv 和窗口，换个文件就行。
            // d3d11-flip 的交换链绑在窗口上，重建窗口、或者重建 mpv 都容易接不上 ——
            // 表现就是歌换了、日志也写了"已切到"，桌面还停在上一首的画面上。
            if (!_qualityDirty && _mpv is not null && _window is { IsAlive: true })
            {
                _window.Show(true);
                _mpv.Command("loadfile", resourcePath, "replace");
                _currentPath = resourcePath;
                RadioLog.Info($"libmpv：已切到 {resourcePath}");
                return;
            }

            // 仅画质设置变化且壁纸窗口仍存活时，只重建 mpv 实例、原地复用已挂载的桌面窗口，
            // 避免在播放中反复 DestroyWindow / SetParent 惊动 explorer 窗口树引发 AppHangXProcB1。
            DesktopWallpaperWindow? reusableWindow = null;
            if (_qualityDirty && _window is { IsAlive: true })
            {
                _mpv?.Command("stop");
                TeardownMpv();
                _currentPath = null;
                reusableWindow = _window;
                reusableWindow.Show(true);
            }
            else
            {
                TearDown();
            }

            var interop = MpvInterop.TryLoad(_dllPath)
                ?? throw new WallpaperException("libmpv DLL 加载失败");

            var window = reusableWindow ?? new DesktopWallpaperWindow();
            if (reusableWindow is null && !window.Create(_monitorIndex))
            {
                interop.Dispose();
                throw new WallpaperException("创建桌面壁纸窗口失败");
            }

            if (!ConfigureAndStart(interop, window.Handle, resourcePath))
            {
                if (reusableWindow is null) window.Destroy();
                interop.Dispose();
                throw new WallpaperException("libmpv 初始化失败，看看日志里的具体原因");
            }

            _mpv = interop;
            _window = window;
            _currentPath = resourcePath;
            _qualityDirty = false;
            StartEventLoop();

            RadioLog.Info($"libmpv：已切到 {resourcePath}");
        }
    }

    private bool ConfigureAndStart(MpvInterop mpv, IntPtr hwnd, string resourcePath)
    {
        if (!mpv.Create()) return false;

        // 日志只记警告与错误，避免每帧刷大量 shader 调试文本拖慢磁盘 I/O。
        var logFile = Path.Combine(AppPaths.LogDirectory, "mpv-wallpaper.log");
        SetOption(mpv, "log-file", logFile);
        SetOption(mpv, "msg-level", "all=warn");

        // 让 mpv 直接画到我们的桌面窗口，不建自己的窗口。
        SetOption(mpv, "wid", hwnd.ToInt64().ToString());

        // 墙纸该有的行为：静音、循环、图片无限停留、无 OSD、无输入绑定、不弹终端。
        SetOption(mpv, "audio", "no");
        SetOption(mpv, "loop-file", "inf");
        SetOption(mpv, "image-display-duration", "inf");
        SetOption(mpv, "osc", "no");
        SetOption(mpv, "osd-level", "0");
        SetOption(mpv, "input-default-bindings", "no");
        SetOption(mpv, "terminal", "no");
        SetOption(mpv, "keep-open", "yes");
        SetOption(mpv, "stop-screensaver", "no");

        // 最小权限加固：壁纸只放本地文件，禁用外部脚本、ytdl 与非 file 协议，阻断恶意播放列表/SSRF。
        SetOption(mpv, "load-scripts", "no");
        SetOption(mpv, "ytdl", "no");
        SetOption(mpv, "demuxer-lavf-o", "protocol_whitelist=file");

        // D3D11 渲染 + 直接硬解：保持 vo=gpu 避免 gpu-next 在 Win11 桌面层触发全屏隐藏任务栏。
        SetOption(mpv, "vo", "gpu");
        SetOption(mpv, "gpu-context", "d3d11");
        SetOption(mpv, "gpu-api", "d3d11");
        SetOption(mpv, "hwdec", "d3d11va");
        SetOption(mpv, "taskbar-progress", "no");

        // 必须强制 flip-model 呈现：挂在桌面层（WorkerW/Progman）下的是子窗口，
        // libplacebo 对子窗口默认用 bitblt 呈现，内容要经父窗口的 GDI 重定向才能上屏，
        // 而 WorkerW 根本不配合，画面永远出不来。flip-model 直接把表面提交给 DWM，子窗口也能显示。
        SetOption(mpv, "d3d11-flip", "yes");

        ApplyQualityOptions(mpv, _quality, "壁纸");

        if (!mpv.Initialize()) return false;

        var loaded = mpv.Command("loadfile", resourcePath);

        // 这三个属性决定画面到底去哪了：wid 是否被接受、vo 是否真的起来。
        RadioLog.Info($"libmpv：wid={mpv.GetPropertyString("wid") ?? "无"} vo={mpv.GetPropertyString("current-vo") ?? "(未初始化)"} gpu={mpv.GetPropertyString("gpu-context") ?? "无"} flip={mpv.GetPropertyString("d3d11-flip") ?? "无"} hwdec={mpv.GetPropertyString("hwdec-current") ?? "无"} loadfile={loaded} 日志={logFile}");

        return loaded;
    }

    /// <summary>壁纸与预览播放器共用同一套画质增强配置（RTX/Intel VSR、RTX HDR、NIS 锐化、去色带）。</summary>
    internal static void ApplyQualityOptions(MpvInterop mpv, MpvQualityOptions quality, string targetLabel)
    {
        if (quality.EnableIntelVsr && !quality.EnableVsr)
        {
            const string filter = "d3d11vpp=scaling-mode=intel:scale=2.0";
            SetOption(mpv, "vf", filter);
            RadioLog.Info($"libmpv({targetLabel})：已配置画质滤镜 vf={filter}");
        }
        else if (quality.EnableVsr || quality.EnableRtxHdr)
        {
            var vppArgs = new List<string>();
            if (quality.EnableVsr)
            {
                vppArgs.Add("scaling-mode=nvidia");
                vppArgs.Add("scale=2.0");
            }
            if (quality.EnableRtxHdr)
            {
                SetOption(mpv, "target-colorspace-hint", "yes");
                vppArgs.Add("nvidia-true-hdr");
            }

            var filter = $"d3d11vpp={string.Join(':', vppArgs)}";
            SetOption(mpv, "vf", filter);
            RadioLog.Info($"libmpv({targetLabel})：已配置画质滤镜 vf={filter}");
        }

        if (!quality.EnableVsr && !quality.EnableIntelVsr)
        {
            if (quality.EnableAnime4K)
            {
                var files = new[]
                {
                    "Anime4K_Clamp_Highlights.glsl",
                    "Anime4K_Restore_CNN_M.glsl",
                    "Anime4K_Upscale_CNN_x2_M.glsl"
                };
                var resolved = files.Select(ResolveShaderPath).Where(File.Exists).ToArray();
                if (resolved.Length > 0)
                {
                    // Windows 下 libmpv 的 glsl-shaders 用分号串接多个着色器。
                    SetOption(mpv, "glsl-shaders", string.Join(';', resolved));
                    RadioLog.Info($"libmpv({targetLabel})：已启用 Anime4K 动漫超分（{resolved.Length} 阶段着色器）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 Anime4K 着色器，跳过动漫超分");
                }
            }
            else if (quality.EnableFsr)
            {
                var shader = ResolveShaderPath("FSR.glsl");
                if (File.Exists(shader))
                {
                    SetOption(mpv, "glsl-shaders", shader);
                    RadioLog.Info($"libmpv({targetLabel})：已启用 AMD FSR 超分（{shader}）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 FSR.glsl，跳过 AMD FSR 超分");
                }
            }
            else if (quality.EnableNis)
            {
                var shader = ResolveShaderPath("NVScaler.glsl");
                if (File.Exists(shader))
                {
                    // libmpv 的 mpv_set_option_string 只认复数 glsl-shaders（单数 glsl-shader 仅 CLI 别名会被跳过）。
                    SetOption(mpv, "glsl-shaders", shader);
                    RadioLog.Info($"libmpv({targetLabel})：已启用 NIS 锐化（{shader}）");
                }
                else
                {
                    RadioLog.Warn($"libmpv({targetLabel})：没有找到 NVScaler.glsl，跳过 NIS 锐化");
                }
            }
        }

        if (quality.EnableDeband)
        {
            SetOption(mpv, "deband", "yes");
            SetOption(mpv, "deband-iterations", "2");
            SetOption(mpv, "deband-threshold", "35");
            SetOption(mpv, "deband-range", "20");
            SetOption(mpv, "deband-grain", "12");
            RadioLog.Info($"libmpv({targetLabel})：已启用画面去色带（deband）");
        }
    }

    private static string ResolveShaderPath(string fileName)
    {
        var userShader = Path.Combine(AppPaths.Root, "shaders", fileName);
        return File.Exists(userShader)
            ? userShader
            : Path.Combine(AppContext.BaseDirectory, "Assets", "shaders", fileName);
    }

    public Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _mpv?.SetProperty("pause", playing ? "no" : "yes");
        }

        return Task.CompletedTask;
    }

    /// <summary>按秒精确 seek，供闭环校准用。</summary>
    public bool SeekSeconds(double seconds)
    {
        lock (_gate)
        {
            if (_mpv is null) return false;

            // 越过片尾的 seek 在碎片 MP4 上会让解码器顶到文件尾打转，卡死整个进程。
            // 宁可少跳半秒，也不许它去撞尾巴。
            var duration = _mpv.GetPropertyDouble("duration", out var total) ? total : 0;
            var goal = duration > 0 ? Math.Clamp(seconds, 0, Math.Max(0, duration - 0.5)) : Math.Max(0, seconds);

            return _mpv.Command("seek", goal.ToString("0.###"), "absolute");
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        var job = Task.Run(() =>
        {
            lock (_gate) Halt();
        }, CancellationToken.None);

        // 关壁纸也得有个上限，不然调度循环会一直等在这儿。
        var finished = await Task.WhenAny(job, Task.Delay(CloseTimeout));
        if (finished != job)
        {
            RadioLog.Warn("关闭壁纸超时，mpv 还在收尾，先不等了");
            return;
        }

        await job;
    }

    /// <summary>
    /// 读当前播放位置。这里不等锁：界面每几百毫秒来读一次，撞上后台正好在 seek
    /// 就让这一拍空着，卡在锁上会把界面连同任务栏一起拖住。
    /// </summary>
    public double? ReadPositionSeconds()
    {
        if (!Monitor.TryEnter(_gate, 0)) return null;

        try
        {
            return _mpv is not null && _mpv.GetPropertyDouble("time-pos", out var value) ? value : null;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public double? ReadDurationSeconds()
    {
        if (!Monitor.TryEnter(_gate, 0)) return null;

        try
        {
            return _mpv is not null && _mpv.GetPropertyDouble("duration", out var value) ? value : null;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private void StartEventLoop()
    {
        _eventLoop?.Cancel();
        _eventLoop = new CancellationTokenSource();
        var token = _eventLoop.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    lock (_gate) _mpv?.DrainEvents();
                    await Task.Delay(50, token);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出。
            }
        }, token);
    }

    private void TearDown()
    {
        // 网络流卡在读取时 terminate 会一直等。先 stop 把解码器打断，再收 mpv 和窗口。
        _mpv?.Command("stop");

        TeardownMpv();

        _window?.Destroy();
        _window = null;
        _currentPath = null;
    }

    /// <summary>
    /// 把壁纸收起来：mpv 停掉，窗口藏起来。窗口和 mpv 都不销毁 ——
    /// 每切一次歌就拆一次窗口，等于每首歌唱完都去敲一遍 explorer 的窗口树，
    /// 撞上它在收拾桌面就两边互相等（事件日志里的 AppHangXProcB1）。
    /// </summary>
    private void Halt()
    {
        // 先把窗口藏起来：mpv 万一卡在解码器里，至少桌面已经不显示它了。
        _window?.Show(false);
        _mpv?.Command("stop");
        _currentPath = null;
    }

    /// <summary>
    /// 把桌面当前画面存成一张图，首页拿它当场景预览。
    /// 只在正播的就是这个文件时截，否则截到的是上一段画面。
    /// </summary>
    public bool TryCaptureFrame(string resourcePath, string imagePath)
    {
        lock (_gate)
        {
            if (_mpv is null) return false;
            if (!string.Equals(_currentPath, resourcePath, StringComparison.OrdinalIgnoreCase)) return false;

            return _mpv.Command("screenshot-to-file", imagePath, "video");
        }
    }

    private void TeardownMpv()
    {
        _eventLoop?.Cancel();
        _eventLoop?.Dispose();
        _eventLoop = null;

        _mpv?.Dispose();
        _mpv = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var job = Task.Run(() =>
        {
            lock (_gate) TearDown();
        });

        // 退出流程不能被 mpv 拖死：给它两秒，超了就先走，剩下的交给进程退出时回收。
        if (!job.Wait(TimeSpan.FromSeconds(2)))
            RadioLog.Warn("壁纸后端释放超时，先放着不管了");
    }
}
