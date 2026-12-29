using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CX.Framework;
using static CX.Graphics.Rhi.VkNative;

namespace CX.Graphics.Rhi;

/// <summary>
/// NVIDIA DLSS Super Resolution on this device, through native/dlss/cxdlss.cpp built as <see cref="DlssShim"/>: loaded from
/// the install folder the first time DLSS is picked, never at boot and never unloaded. NGX runs on the device Rust made,
/// with the extensions it asks for enabled at its creation (Rust's <c>open::ngx_why</c>), and is shut down with the GPU idle and every
/// feature released, at the game's quit or before the device goes (Guide 5.5, 5.6).
/// </summary>
internal sealed unsafe partial class VkBackend
{
    /// <summary>The shim, and NVIDIA's signed runtime NGX loads beside it; both ship beside version.dll.</summary>
    internal const string DlssShim = "cx_dlss.dll", DlssRuntime = "nvngx_dlss.dll";

    /// <summary>NVIDIA's line in About while its runtime stands beside version.dll, else null: the terms it comes under ask for one there.</summary>
    internal static string? DlssCredit()
        => File.Exists(Path.Combine(VulkanToolchain.InstallFolder, DlssRuntime)) ? "with NVIDIA DLSS, an NVIDIA RTX technology" : null;

    /// <summary>The device's name, as the probe found it.</summary>
    internal static string DeviceName => ProbedDevice;

    /// <summary>The first name in <paramref name="wanted"/> (one per line) that <paramref name="enabled"/> lacks, or null.</summary>
    internal static string? MissingExt(string wanted, string[] enabled)
    {
        foreach (string w in wanted.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Array.IndexOf(enabled, w) < 0) return w;
        return null;
    }

    private const uint NgxFail = 0xBAD00000;

    /// <summary>An NVSDK_NGX_Result succeeded.</summary>
    internal static bool NgxOk(uint r) => (r & 0xFFF00000) != NgxFail;

    /// <summary>An NVSDK_NGX_Result by NGX's own name (Guide 8.7).</summary>
    internal static string NgxName(uint r) => r switch
    {
        1 => "Success",
        NgxFail => "Fail",
        NgxFail | 1 => "FAIL_FeatureNotSupported",
        NgxFail | 2 => "FAIL_PlatformError",
        NgxFail | 3 => "FAIL_FeatureAlreadyExists",
        NgxFail | 4 => "FAIL_FeatureNotFound",
        NgxFail | 5 => "FAIL_InvalidParameter",
        NgxFail | 6 => "FAIL_ScratchBufferTooSmall",
        NgxFail | 7 => "FAIL_NotInitialized",
        NgxFail | 8 => "FAIL_UnsupportedInputFormat",
        NgxFail | 9 => "FAIL_RWFlagMissing",
        NgxFail | 10 => "FAIL_MissingInput",
        NgxFail | 11 => "FAIL_UnableToInitializeFeature",
        NgxFail | 12 => "FAIL_OutOfDate (the driver is too old)",
        NgxFail | 13 => "FAIL_OutOfGPUMemory",
        NgxFail | 14 => "FAIL_UnsupportedFormat",
        NgxFail | 15 => "FAIL_UnableToWriteToAppDataPath",
        NgxFail | 16 => "FAIL_UnsupportedParameter",
        NgxFail | 17 => "FAIL_Denied",
        NgxFail | 18 => "FAIL_NotImplemented",
        _ => $"0x{r:X8}",
    };

    /// <summary>NGX's feature-requirement bits as words (Guide 2.3).</summary>
    internal static string NgxSupport(uint bits)
    {
        if (bits == 0) return "supported";
        string s = "";
        if ((bits & 1) != 0) s += ", the driver cannot check";
        if ((bits & 2) != 0) s += ", the driver is too old";
        if ((bits & 4) != 0) s += ", this GPU cannot run it (Turing or newer)";
        if ((bits & 8) != 0) s += ", Windows is too old";
        if ((bits & 16) != 0) s += ", not implemented here";
        return s.Length > 0 ? s[2..] : $"bits 0x{bits:x}";
    }

    // NGX itself (its library, identity, sizes, log and quit) is kept here; the two calls that need a command buffer are
    // Rust's (rust/cx_vk/src/execute/ngx.rs), which gets their addresses once the library is loaded.

    /// <summary>The shim's ABI this side speaks: native/dlss/cxdlss.cpp's <c>CXDLSS_ABI</c>.</summary>
    private const int DlssAbi = 2;

    /// <summary>NGX's own log lines carried into cx.log per device; past it they are counted, not written.</summary>
    private const int NgxLogCap = 400;

    /// <summary>Seconds DLSS goes unasked before its feature is released, so a quick A/B with FSR keeps it.</summary>
    private const double DlssIdleSeconds = 10;

    /// <summary>NGX's device memory per output pixel at which a model that is not J or K is the likelier one: J/K hold
    /// about 37 to 41 bytes a pixel and L/M about 54 to 56 (Guide's VRAM table: 1920x1080 to 3840x2160).</summary>
    private const double NgxBytesPerPixelLm = 46;

    /// <summary>The smallest output the table covers: below it NGX's fixed buffers dominate (K held 52 bytes a pixel at
    /// 1280x688 on the 4090), so the memory says nothing about the model.</summary>
    private const double NgxStatsMinPixels = 1920.0 * 1080.0;

    /// <summary>The device as cxdlss_init takes it (40 bytes), off Rust's <c>cx_vk::execute::ngx::NgxDevice</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NgxDevice { public nint Instance, Gipa, Physical, Device, Gdpa; }

    /// <summary>DLSS SR's availability as NGX's capability parameters state it: cxdlss.cpp's <c>CxDlssCaps</c> (20 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DlssCaps
    {
        public int Available, NeedsDriver;
        public uint MinMajor, MinMinor;
        public int InitResult;
    }

    /// <summary>The shim's entry points, resolved once from the loaded library. <see cref="Create"/> and
    /// <see cref="Evaluate"/> go to Rust as they are: it calls them on its own command buffers.</summary>
    private sealed class DlssApi
    {
        public delegate* unmanaged<char*, char*, byte*, uint> Discover;
        public delegate* unmanaged<NgxDevice*, uint*, uint> Init;
        public delegate* unmanaged<DlssCaps*, void> Caps;
        public delegate* unmanaged<nint, nint, byte*, int, int> DeviceExts;
        public delegate* unmanaged<byte*, int, int> InstanceExts;
        public delegate* unmanaged<uint, uint, int, uint*, uint> Optimal;
        public nint Create, Evaluate;
        public delegate* unmanaged<ulong> Vram;
        public delegate* unmanaged<nint, uint> Release;
        public delegate* unmanaged<byte*, int, int> DrainLog;
        public delegate* unmanaged<nint, void> Shutdown;
    }

    /// <summary>Frames a new output size must hold before the feature is made again at it: a window drag asks for one a frame
    /// (Rust <c>SETTLE_FRAMES</c>, what FSR and depth of field wait).</summary>
    private const int SettleFrames = 8;

    /// <summary>The size last asked for and how many frames running.</summary>
    private sealed class SizeSettle
    {
        private (int, int, int, int) _want;
        private int _held;

        /// <summary>Has <paramref name="size"/> now been asked for <see cref="SettleFrames"/> frames running?</summary>
        public bool Held((int, int, int, int) size)
        {
            if (size != _want) { _want = size; _held = 0; }
            return ++_held >= SettleFrames;
        }

        /// <summary>The feature's own size was asked for: a size passed through on the way starts from nothing.</summary>
        public void Clear() => _held = 0;
    }

    /// <summary>NGX on this device: the shim, its initialisation, the live feature and what it was made for, the features
    /// waiting out their last submit, and the runtime NGX loaded. A refusal holds for the device's life; so does a quit.</summary>
    private sealed class DlssState
    {
        public DlssApi? Api;
        public bool Inited, Quit;
        public string? Refused;
        public nint Feature, Device;
        /// <summary>NGX's device memory with every feature released, read by the quit just before NGX goes; MaxValue before.</summary>
        public ulong VramAtShutdown = ulong.MaxValue;
        public (int Mode, uint Preset, int Flags, int Rw, int Rh, int Dw, int Dh) Made;
        public readonly SizeSettle Settle = new();
        public long Asked, FsrAsked;
        /// <summary>Replaced features by number, each released once the submit that last could reach it has finished, or by
        /// the quit, which releases every one before NGX goes.</summary>
        public readonly Dictionary<int, nint> Pending = new();
        public int Retired;
        /// <summary>The runtime NGX says it loaded ("feature dlss snippet: path version: v"), empty until it does.</summary>
        public string SnippetPath = "", SnippetVersion = "";
        public readonly byte[] LogBuf = new byte[16384];
        public int LogLines;
    }

    private readonly DlssState _dlss = new();
    private Action<int, bool>? _dlssGone;

    [DllImport("cxrs")] private static extern byte cxrs_vk_ngx_refusal(IntPtr dev, byte* buf, nuint cap, nuint* outLen);
    [DllImport("cxrs")] private static extern nuint cxrs_vk_ngx_device_exts(IntPtr dev, byte* buf, nuint cap);
    [DllImport("cxrs")] private static extern nuint cxrs_vk_ngx_instance_exts(IntPtr dev, byte* buf, nuint cap);
    [DllImport("cxrs")] private static extern byte cxrs_vk_ngx_device(IntPtr dev, NgxDevice* @out);
    [DllImport("cxrs")] private static extern byte cxrs_vk_ngx_create(IntPtr dev, nint create, uint rw, uint rh, uint dw, uint dh, int mode,
                                                                      uint preset, int flags, nint* outFeature, uint* outResult);
    [DllImport("cxrs")] private static extern byte cxrs_vk_ngx_select(IntPtr dev, nint evaluate, nint feature);
    [DllImport("cxrs")] private static extern uint cxrs_vk_ngx_failed(IntPtr dev, byte forget);
    [DllImport("cxrs")] private static extern byte cxrs_vk_fx_fsr_drop(IntPtr dev);

    /// <summary>NGX on this device, loaded and initialised at the first ask: null when DLSS SR can run, else why not (and then
    /// for the device's life). The shim and the runtime come from the install folder; NGX's data folder is
    /// <paramref name="dataDir"/>, made here. Nothing brings NGX back after the game's quit.</summary>
    internal string? DlssPrepare(string dataDir)
    {
        DlssState s = _dlss;
        if (s.Refused != null) return s.Refused;
        if (s.Quit) return s.Refused = "the game is quitting";
        if (s.Inited) return null;
        return s.Refused = DlssOpen(s, dataDir);
    }

    /// <summary><see cref="DlssPrepare"/>'s first time: every step, the first refusal returned. NGX's extension lists are
    /// compared with the device's before NGX starts (Guide 2.3.1).</summary>
    private string? DlssOpen(DlssState s, string dataDir)
    {
        if (!OnThread("DlssPrepare")) return "it was asked off the render thread";
        if (Why(_dev, &cxrs_vk_ngx_refusal) is string off) return off;
        string dir = VulkanToolchain.InstallFolder;
        if (!File.Exists(Path.Combine(dir, DlssShim))) return $"this build has no DLSS ({DlssShim} is not beside version.dll in {dir})";
        if (!File.Exists(Path.Combine(dir, DlssRuntime))) return $"{DlssRuntime}, NVIDIA's DLSS runtime, is not beside version.dll in {dir}";
        if (!NativeLibrary.TryLoad(Path.Combine(dir, DlssShim), out nint lib)) return $"{DlssShim} did not load";
        if (DlssResolve(lib) is not DlssApi api) return $"{DlssShim} is not the shim this build speaks (ABI {DlssAbi}, or an entry point missing)";
        s.Api = api;
        try { Directory.CreateDirectory(dataDir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"NGX's data folder {dataDir} could not be made ({e.Message})"; }
        NgxDevice dev;
        if (!Ok(cxrs_vk_ngx_device(_dev, &dev))) return $"the Vulkan backend did not name its device ({LastFault})";
        s.Device = dev.Device;
        byte[] version = System.Text.Encoding.UTF8.GetBytes(Product.Version + "\0");
        uint r;
        fixed (char* data = dataDir) fixed (char* dll = dir) fixed (byte* v = version) r = api.Discover(data, dll, v);
        if (!NgxOk(r)) return $"NGX would not take CX's identity ({NgxName(r)})";
        byte[] names = new byte[4096];
        int nd, ni;
        fixed (byte* b = names) nd = api.DeviceExts(dev.Instance, dev.Physical, b, names.Length);
        string devWanted = nd >= 0 ? NamesOf(names) : "";
        fixed (byte* b = names) ni = api.InstanceExts(b, names.Length);
        string instWanted = ni >= 0 ? NamesOf(names) : "";
        DlssDrainLog();
        if (nd < 0 || ni < 0) return "NGX would not list the Vulkan extensions it needs";
        if (MissingExt(devWanted, Text(_dev, &cxrs_vk_ngx_device_exts).Split('\n')) is string dm) return $"NGX wants the device extension {dm}, which the device was not created with";
        if (MissingExt(instWanted, Text(_dev, &cxrs_vk_ngx_instance_exts).Split('\n')) is string im) return $"NGX wants the instance extension {im}, which the instance was not created with";
        uint bits = 0;
        r = api.Init(&dev, &bits);
        DlssDrainLog();
        if (bits != 0) return $"NGX says DLSS SR cannot run here: {NgxSupport(bits)}";
        if (!NgxOk(r)) return $"NGX would not initialise ({NgxName(r)})";
        s.Inited = true;
        DlssCaps caps;
        api.Caps(&caps);
        if (caps.Available != 1)
            return caps.NeedsDriver != 0 ? $"NGX says DLSS SR needs driver {caps.MinMajor}.{caps.MinMinor} or newer"
                                         : $"NGX says DLSS SR is not available (init result {NgxName((uint)caps.InitResult)})";
        _log.Always($"VkBackend: NGX initialised for DLSS SR from {dir} (driver minimum {caps.MinMajor}.{caps.MinMinor}; extensions as asked: "
                  + $"{devWanted.Replace('\n', ' ').Trim()}, {instWanted.Replace('\n', ' ').Trim()})");
        return null;
    }

    /// <summary>The NUL-terminated text at the head of <paramref name="b"/>.</summary>
    private static string NamesOf(byte[] b)
    {
        int n = Array.IndexOf(b, (byte)0);
        return System.Text.Encoding.UTF8.GetString(b, 0, n < 0 ? b.Length : n);
    }

    /// <summary>The shim's entry points from <paramref name="lib"/>, or null when one is missing or its ABI is another's.</summary>
    private static DlssApi? DlssResolve(nint lib)
    {
        nint Get(string name) => NativeLibrary.TryGetExport(lib, name, out nint p) ? p : 0;
        nint abi = Get("cxdlss_abi");
        if (abi == 0 || ((delegate* unmanaged<int>)abi)() != DlssAbi) return null;
        var a = new DlssApi
        {
            Discover = (delegate* unmanaged<char*, char*, byte*, uint>)Get("cxdlss_discover"),
            Init = (delegate* unmanaged<NgxDevice*, uint*, uint>)Get("cxdlss_init"),
            Caps = (delegate* unmanaged<DlssCaps*, void>)Get("cxdlss_caps"),
            DeviceExts = (delegate* unmanaged<nint, nint, byte*, int, int>)Get("cxdlss_device_exts"),
            InstanceExts = (delegate* unmanaged<byte*, int, int>)Get("cxdlss_instance_exts"),
            Optimal = (delegate* unmanaged<uint, uint, int, uint*, uint>)Get("cxdlss_optimal"),
            Create = Get("cxdlss_create"),
            Evaluate = Get("cxdlss_evaluate"),
            Vram = (delegate* unmanaged<ulong>)Get("cxdlss_vram"),
            Release = (delegate* unmanaged<nint, uint>)Get("cxdlss_release"),
            DrainLog = (delegate* unmanaged<byte*, int, int>)Get("cxdlss_drain_log"),
            Shutdown = (delegate* unmanaged<nint, void>)Get("cxdlss_shutdown"),
        };
        bool all = a.Discover != null && a.Init != null && a.Caps != null && a.DeviceExts != null && a.InstanceExts != null
                && a.Optimal != null && a.Create != 0 && a.Evaluate != 0 && a.Vram != null && a.Release != null
                && a.DrainLog != null && a.Shutdown != null;
        return all ? a : null;
    }

    /// <summary>NGX's optimal render size for a <paramref name="dw"/> x <paramref name="dh"/> output in <paramref name="mode"/>
    /// (an NVSDK_NGX_PerfQuality_Value). False with <paramref name="why"/> when NGX gives none: a size or mode it does not
    /// offer, which is "not at this size", never a refusal (Guide 5.2.8.1). Asks NGX each time: the caller caches.</summary>
    internal bool DlssOptimal(int dw, int dh, int mode, out int rw, out int rh, out string why)
    {
        rw = rh = 0;
        why = "";
        if (!_dlss.Inited || _dlss.Api == null) { why = _dlss.Refused ?? "NGX is not initialised"; return false; }
        uint* wh = stackalloc uint[2];
        uint r = _dlss.Api.Optimal((uint)dw, (uint)dh, mode, wh);
        if (!NgxOk(r)) { why = $"NGX gives no render size for {dw}x{dh} in this mode ({NgxName(r)})"; return false; }
        if (wh[0] == 0 || wh[1] == 0 || wh[0] > dw || wh[1] > dh) { why = $"NGX offers no render size for {dw}x{dh} in this mode ({wh[0]}x{wh[1]})"; return false; }
        (rw, rh) = ((int)wh[0], (int)wh[1]);
        return true;
    }

    /// <summary>A DLSS feature for <paramref name="rw"/> x <paramref name="rh"/> into <paramref name="dw"/> x <paramref name="dh"/>
    /// in <paramref name="mode"/>, <paramref name="preset"/> pinned, with <paramref name="flags"/>: null when ready, else
    /// <see cref="Settling"/> (a new output size not yet held) or why not. Anything else re-creates at once, the old feature
    /// freed once no submit can reach it; a feature NGX would not make leaves <see cref="DlssRefusal"/> null.</summary>
    internal string? DlssReady(int mode, uint preset, int flags, int rw, int rh, int dw, int dh, string modeName, string presetName)
    {
        DlssState s = _dlss;
        if (s.Refused != null) return s.Refused;
        if (!s.Inited) return "NGX is not initialised (DlssPrepare was not asked)";
        s.Asked = Stopwatch.GetTimestamp();
        var want = (mode, preset, flags, rw, rh, dw, dh);
        if (s.Feature != 0 && s.Made == want) { s.Settle.Clear(); return null; }
        if (s.Feature != 0)
        {
            // only a new output size waits out the settle; a new mode changes the render size alone and re-creates at once
            if ((s.Made.Dw, s.Made.Dh) != (dw, dh) && !s.Settle.Held((rw, rh, dw, dh))) return Settling;
            DlssRetire(s);
        }
        string? why = DlssCreate(s, mode, preset, flags, rw, rh, dw, dh);
        DlssDrainLog();
        if (why != null)
        {
            _log.Always($"VkBackend: NVIDIA DLSS could not make its feature: {why}");
            return why;
        }
        s.Made = want;
        _log.Always(DlssReadyLine(s, modeName, presetName, preset, dw, dh));
        return null;
    }

    /// <summary>Why NGX is off on this device for good (load, identity, extensions, init or capabilities), or null.</summary>
    internal string? DlssRefusal => _dlss.Refused;

    /// <summary>The player asked for DLSS again: a refused evaluate is forgotten, so the next frame may try once more.</summary>
    internal void DlssRearm() { if (OnThread("DlssRearm")) _ = cxrs_vk_ngx_failed(_dev, 1); }

    /// <summary>For the GPU golden: the live feature retired, so the next ask makes a fresh one and each measured run starts
    /// from the same state, whatever ran before it.</summary>
    internal void DlssDrop() => DlssRetire(_dlss);

    /// <summary>What the quit left: NGX initialised, a feature live, features waiting on their last submit, and NGX's device
    /// memory read just before it shut down (MaxValue when the quit never got that far). For the GPU golden.</summary>
    internal (bool Inited, bool Feature, int Pending, ulong Vram) DlssDown =>
        (_dlss.Inited, _dlss.Feature != 0, _dlss.Pending.Count, _dlss.VramAtShutdown);

    /// <summary>The ready line: what was asked, the runtime NGX loaded, and NGX's device memory, with a warning when that
    /// memory says a heavier model than the J or K asked for runs (a driver-side override, Guide 3.12.1).</summary>
    private static string DlssReadyLine(DlssState s, string modeName, string presetName, uint preset, int dw, int dh)
    {
        ulong bytes = s.Api!.Vram();
        string line = $"VkBackend: NVIDIA DLSS ready, {modeName} preset {presetName}, {s.Made.Rw}x{s.Made.Rh} into {dw}x{dh}, "
                    + $"{bytes / (1024.0 * 1024.0):F0} MiB of its own; runtime {(s.SnippetVersion.Length > 0 ? s.SnippetVersion : "?")} "
                    + $"from {(s.SnippetPath.Length > 0 ? s.SnippetPath : "an unnamed path")}";
        bool alone = s.Pending.Count == 0;
        double perPixel = bytes / Math.Max(1.0, (double)dw * dh);
        if (alone && (preset == 10 || preset == 11) && (double)dw * dh >= NgxStatsMinPixels && perPixel > NgxBytesPerPixelLm)
            line += $" -- {perPixel:F0} bytes a pixel suggests preset L or M, not the {presetName} asked for: a driver DLSS override may be active";
        return line;
    }

    /// <summary>The live feature let go: a list held for the present that still names it goes out first (Rust's select does
    /// that), and it is released once no submit can reach it.</summary>
    private void DlssRetire(DlssState s)
    {
        if (s.Feature == 0) return;
        nint old = s.Feature;
        s.Feature = 0;
        _ = Ok(cxrs_vk_ngx_select(_dev, 0, 0));
        DlssRelease(s, old);
    }

    /// <summary>A feature no evaluate will name again, released once no submit can reach it.</summary>
    private void DlssRelease(DlssState s, nint feature)
    {
        s.Pending.Add(++s.Retired, feature);
        WhenPassed(FreeStamp, _dlssGone ??= DlssGone, s.Retired);
    }

    /// <summary>A replaced feature's last submit has finished. One the device never reached is the quit's, which released it.</summary>
    private void DlssGone(int number, bool ran)
    {
        if (ran && _dlss.Api is DlssApi api && _dlss.Pending.Remove(number, out nint f)) api.Release(f);
    }

    /// <summary>A feature made on a one-shot list, submitted and waited out, and named to Rust for the evaluates after it;
    /// null when it is live in <paramref name="s"/>.</summary>
    private string? DlssCreate(DlssState s, int mode, uint preset, int flags, int rw, int rh, int dw, int dh)
    {
        nint feature = 0;
        uint r = 0;
        bool made = Ok(cxrs_vk_ngx_create(_dev, s.Api!.Create, (uint)rw, (uint)rh, (uint)dw, (uint)dh, mode, preset, flags, &feature, &r));
        DrainWhenDone();
        if (!made)
        {
            // NGX refused it: its list was never submitted. Made, with the submit or its wait failing: that list may still run
            if (feature != 0 && NgxOk(r)) DlssRelease(s, feature);
            else if (feature != 0) s.Api.Release(feature);
            return NgxOk(r) ? $"the submit that makes its feature did not finish ({LastFault})"
                            : $"creating its {rw}x{rh} to {dw}x{dh} feature returned {NgxName(r)}";
        }
        s.Feature = feature;
        return Ok(cxrs_vk_ngx_select(_dev, s.Api.Evaluate, feature)) ? null : $"the Vulkan backend would not take its feature ({LastFault})";
    }

    /// <summary>An evaluate NGX refused while a frame was recorded, or null: that frame blitted the colour instead.</summary>
    internal string? DlssEvalFailure => cxrs_vk_ngx_failed(_dev, 0) is uint r and not 0 ? $"its evaluate returned {NgxName(r)}" : null;

    /// <summary>The runtime NGX says it loaded for DLSS, as its log names it: path and version, empty before it did.</summary>
    internal (string Path, string Version) DlssRuntimeLoaded => (_dlss.SnippetPath, _dlss.SnippetVersion);

    /// <summary>Once a frame: DLSS unasked for <see cref="DlssIdleSeconds"/> lets its feature go, so a quick A/B keeps it and
    /// no feature lingers. True on the frame it went, so the caller frees DLSS's output image with it.</summary>
    internal bool DlssIdle(bool asked)
    {
        DlssState s = _dlss;
        long now = Stopwatch.GetTimestamp();
        if (asked) { s.Asked = now; return false; }
        if (s.Feature == 0 || now - s.Asked <= (long)(DlssIdleSeconds * Stopwatch.Frequency)) return false;
        DlssRetire(s);
        _log.Always($"VkBackend: NVIDIA DLSS unasked for {DlssIdleSeconds:F0} s -- its feature is released");
        return true;
    }

    /// <summary>While DLSS draws: FSR's context, unasked for <see cref="DlssIdleSeconds"/>, is freed once no submit can reach
    /// it, so the two upscalers sit in memory together only through a quick A/B. True on the frame it went.</summary>
    internal bool FsrIdle(bool asked)
    {
        DlssState s = _dlss;
        long now = Stopwatch.GetTimestamp();
        if (asked) { s.FsrAsked = now; return false; }
        if (now - s.FsrAsked <= (long)(DlssIdleSeconds * Stopwatch.Frequency) || cxrs_vk_fx_fsr_drop(_dev) == 0) return false;
        _log.Always($"VkBackend: FSR 3.1 unasked for {DlssIdleSeconds:F0} s while DLSS draws -- its context is released");
        return true;
    }

    /// <summary>NGX's log lines since the last drain into cx.log as <c>[ngx]</c> lines, up to <see cref="NgxLogCap"/> per
    /// device; the line naming the runtime NGX loaded is kept whatever the cap.</summary>
    internal void DlssDrainLog()
    {
        DlssState s = _dlss;
        if (s.Api == null) return;
        while (true)
        {
            int n;
            fixed (byte* b = s.LogBuf) n = s.Api.DrainLog(b, s.LogBuf.Length);
            if (n <= 0) return;
            int start = 0;
            for (int i = 0; i < n; i++)
            {
                if (s.LogBuf[i] != (byte)'\n') continue;
                string line = System.Text.Encoding.UTF8.GetString(s.LogBuf, start, i - start).TrimEnd();
                // this runs inside the frame: a line NGX words in some new way must never throw out of it
                try { NoteSnippet(s, line); }
                catch (ArgumentException) { }
                if (s.LogLines < NgxLogCap) _log.Always("[ngx] " + line);
                else if (s.LogLines == NgxLogCap) _log.Always($"[ngx] further NGX lines are not written to cx.log (cap {NgxLogCap} per device)");
                s.LogLines++;
                start = i + 1;
            }
        }
    }

    /// <summary>NGX's "feature dlss snippet: path version: v" line, kept: what the ready line and the harness report.</summary>
    private static void NoteSnippet(DlssState s, string line)
    {
        const string Key = "feature dlss snippet: ", Ver = " version: ";
        int k = line.IndexOf(Key, StringComparison.Ordinal);
        if (k < 0) return;
        // only the text past the key is searched, so the key's own trailing space can never start the version's match
        string rest = line[(k + Key.Length)..];
        int v = rest.IndexOf(Ver, StringComparison.Ordinal);
        s.SnippetPath = (v < 0 ? rest : rest[..v]).Trim();
        s.SnippetVersion = v < 0 ? "" : rest[(v + Ver.Length)..].Trim();
    }

    /// <summary>The game quitting, or the device going: with everything submitted finished, every feature (live, idle and
    /// waiting out its last submit) released, then NGX shut down (Guide 5.5, 5.6). No frame after this brings NGX back.</summary>
    internal void DlssQuit()
    {
        DlssState s = _dlss;
        s.Quit = true;
        if (s.Api == null || !s.Inited) return;
        // the held list goes out and every submit ends, or the device is lost: either way nothing can reach a feature after it
        _ = FinishInFlight();
        _ = cxrs_vk_ngx_select(_dev, 0, 0);
        if (s.Feature != 0) s.Api.Release(s.Feature);
        s.Feature = 0;
        foreach (nint f in s.Pending.Values) s.Api.Release(f);
        s.Pending.Clear();
        s.VramAtShutdown = s.Api.Vram();
        s.Api.Shutdown(s.Device);
        s.Inited = false;
        s.Refused ??= "the game is quitting";
        DlssDrainLog();
        _log.Always("VkBackend: NGX shut down -- every DLSS feature released, the GPU idle");
    }
}
