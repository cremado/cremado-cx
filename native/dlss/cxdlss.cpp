// NVIDIA DLSS Super Resolution behind a flat C API, built as cx_dlss.dll, which cx_managed loads only once DLSS is picked.
// It statically links NGX (nvsdk_ngx_s.lib, /MT) from the SDK named by DLSS_SDK at build time; the SDK itself never
// enters this tree. Every entry point but the log drain runs on the render thread. NGX's own log files and console
// stay off: its lines go to a ring the render thread drains into cx.log. NGX is C++ built with exceptions, so every
// entry point catches what might escape: an exception crossing into cx_managed would end the process.
#define VK_NO_PROTOTYPES
#include <windows.h>
#include <vulkan/vulkan.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "nvsdk_ngx_vk.h"
#include "nvsdk_ngx_helpers.h"
#include "nvsdk_ngx_helpers_vk.h"

#define CXDLSS_API extern "C" __declspec(dllexport)

// Bumped whenever a struct or a signature below changes; the managed side refuses any other value.
#define CXDLSS_ABI 2

// The application's NGX identity: a custom engine with a Project ID (Guide 5.2.1).
static const char* const kProjectId = "0207d92e-e0a7-45ab-b6b1-4879130881f8";

// The host's device, as cxdlss_init takes it.
struct CxDlssDevice
{
    VkInstance instance;
    PFN_vkGetInstanceProcAddr gipa;
    VkPhysicalDevice physical;
    VkDevice device;
    PFN_vkGetDeviceProcAddr gdpa;
};

// What NGX says about DLSS SR on this device once initialised.
struct CxDlssCaps
{
    int32_t available, needsDriver;
    uint32_t minDriverMajor, minDriverMinor;
    int32_t initResult;
};

// One image of an evaluate: its view is what NGX reads or writes (Guide 5.4.1). A null image is an absent input.
struct CxDlssImage
{
    VkImage image;
    VkImageView view;
    VkFormat format;
    uint32_t width, height, aspect;
};

struct CxDlssEval
{
    VkCommandBuffer cmd;
    CxDlssImage color, depth, motion, exposure, output;
    float jitterX, jitterY, mvScaleX, mvScaleY;
    uint32_t renderW, renderH;
    float preExposure, exposureScale, frameMs;
    uint32_t reset, invertY;
};

// One process, one device at a time: CX makes one Vulkan device and NGX is initialised against it alone.
static VkDevice s_device;
static NVSDK_NGX_Parameter* s_params;
static NVSDK_NGX_FeatureCommonInfo s_common;
static NVSDK_NGX_FeatureDiscoveryInfo s_disc;
static wchar_t s_dllDir[MAX_PATH], s_dataDir[MAX_PATH];
static const wchar_t* s_paths[1];
static char s_engineVersion[64];

// NGX may log from its own threads, so the ring is locked; the render thread drains it.
static SRWLOCK s_lock = SRWLOCK_INIT;
static char s_ring[128 * 1024];
static size_t s_ringLen;
static uint32_t s_dropped;

static void NVSDK_CONV OnLog(const char* m, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature)
{
    if (!m) return;
    size_t n = strlen(m);
    while (n && (m[n - 1] == '\n' || m[n - 1] == '\r')) n--;
    AcquireSRWLockExclusive(&s_lock);
    if (s_ringLen + n + 1 > sizeof(s_ring)) s_dropped++;
    else
    {
        for (size_t i = 0; i < n; i++) s_ring[s_ringLen + i] = (m[i] == '\n' || m[i] == '\r') ? ' ' : m[i];
        s_ringLen += n;
        s_ring[s_ringLen++] = '\n';
    }
    ReleaseSRWLockExclusive(&s_lock);
}

static void CopyW(wchar_t* dst, size_t cap, const wchar_t* src)
{
    size_t i = 0;
    for (; src && src[i] && i + 1 < cap; i++) dst[i] = src[i];
    dst[i] = 0;
}

static NVSDK_NGX_Resource_VK Wrap(const CxDlssImage& i, bool readWrite)
{
    VkImageSubresourceRange r = {};
    r.aspectMask = i.aspect;
    r.levelCount = 1;
    r.layerCount = 1;
    return NVSDK_NGX_Create_ImageView_Resource_VK(i.view, i.image, r, i.format, i.width, i.height, readWrite);
}

static const char* const kPresetHints[] = {
    NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_DLAA, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Quality,
    NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Balanced, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Performance,
    NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraPerformance, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraQuality,
};

// Writes NGX's list of extension names into buf, one per line; the count, or -1 when buf is too small.
static int Names(const VkExtensionProperties* p, uint32_t n, char* buf, int cap)
{
    int at = 0;
    for (uint32_t i = 0; i < n && p; i++)
    {
        size_t len = strnlen(p[i].extensionName, VK_MAX_EXTENSION_NAME_SIZE);
        if (at + (int)len + 2 > cap) return -1;
        memcpy(buf + at, p[i].extensionName, len);
        at += (int)len;
        buf[at++] = '\n';
    }
    if (cap > 0) buf[at < cap ? at : cap - 1] = 0;
    return (int)n;
}

CXDLSS_API int cxdlss_abi() { return CXDLSS_ABI; }

// CX's NGX identity, data folder and DLL folder, set before anything else: the extension queries need them and no
// initialisation (Guide 2.3, 2.3.1), so the managed side compares NGX's list with the device's before NGX starts.
CXDLSS_API uint32_t cxdlss_discover(const wchar_t* dataDir, const wchar_t* dllDir, const char* engineVersion)
{
    if (s_device) return NVSDK_NGX_Result_FAIL_FeatureAlreadyExists;
    CopyW(s_dllDir, MAX_PATH, dllDir);
    CopyW(s_dataDir, MAX_PATH, dataDir);
    strncpy_s(s_engineVersion, sizeof(s_engineVersion), engineVersion ? engineVersion : "0", _TRUNCATE);
    s_paths[0] = s_dllDir;
    s_common = {};
    s_common.PathListInfo.Path = s_paths;
    s_common.PathListInfo.Length = 1;
    s_common.LoggingInfo.LoggingCallback = OnLog;
    s_common.LoggingInfo.MinimumLoggingLevel = NVSDK_NGX_LOGGING_LEVEL_ON;
    s_common.LoggingInfo.DisableOtherLoggingSinks = true;
    s_disc = {};
    s_disc.SDKVersion = NVSDK_NGX_Version_API;
    s_disc.FeatureID = NVSDK_NGX_Feature_SuperSampling;
    s_disc.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Project_Id;
    s_disc.Identifier.v.ProjectDesc.ProjectId = kProjectId;
    s_disc.Identifier.v.ProjectDesc.EngineType = NVSDK_NGX_ENGINE_TYPE_CUSTOM;
    s_disc.Identifier.v.ProjectDesc.EngineVersion = s_engineVersion;
    s_disc.ApplicationDataPath = s_dataDir;
    s_disc.FeatureInfo = &s_common;
    return NVSDK_NGX_Result_Success;
}

// NGX initialised on the host's device with CX's Project ID, after cxdlss_discover; an NVSDK_NGX_Result (1 is success).
// supportBits receives NGX's feature requirement verdict first (0: supported); when it is not 0, NGX is not initialised
// and the result is NVSDK_NGX_Result_FAIL_FeatureNotSupported.
CXDLSS_API uint32_t cxdlss_init(const CxDlssDevice* dev, uint32_t* supportBits)
{
    *supportBits = 0;
    if (s_device) return NVSDK_NGX_Result_FAIL_FeatureAlreadyExists;
    if (!s_disc.FeatureInfo) return NVSDK_NGX_Result_FAIL_NotInitialized;
    try
    {
    NVSDK_NGX_FeatureRequirement req = {};
    NVSDK_NGX_Result r = NVSDK_NGX_VULKAN_GetFeatureRequirements(dev->instance, dev->physical, &s_disc, &req);
    if (NVSDK_NGX_FAILED(r)) return (uint32_t)r;
    *supportBits = (uint32_t)req.FeatureSupported;
    if (req.FeatureSupported != NVSDK_NGX_FeatureSupportResult_Supported) return NVSDK_NGX_Result_FAIL_FeatureNotSupported;

    r = NVSDK_NGX_VULKAN_Init_with_ProjectID(kProjectId, NVSDK_NGX_ENGINE_TYPE_CUSTOM, s_engineVersion, s_dataDir,
                                             dev->instance, dev->physical, dev->device, dev->gipa, dev->gdpa, &s_common,
                                             NVSDK_NGX_Version_API);
    if (NVSDK_NGX_FAILED(r)) return (uint32_t)r;
    s_device = dev->device;
    r = NVSDK_NGX_VULKAN_GetCapabilityParameters(&s_params);
    if (NVSDK_NGX_FAILED(r) || !s_params)
    {
        s_params = nullptr;
        NVSDK_NGX_VULKAN_Shutdown1(s_device);
        s_device = VK_NULL_HANDLE;
        return NVSDK_NGX_FAILED(r) ? (uint32_t)r : (uint32_t)NVSDK_NGX_Result_Fail;
    }
    return (uint32_t)r;
    }
    catch (...) { return NVSDK_NGX_Result_Fail; }
}

// DLSS SR's availability as NGX's capability parameters state it.
CXDLSS_API void cxdlss_caps(CxDlssCaps* out)
{
    *out = {};
    out->available = -1;
    if (!s_params) return;
    try
    {
    NVSDK_NGX_Parameter_GetI(s_params, NVSDK_NGX_Parameter_SuperSampling_Available, &out->available);
    NVSDK_NGX_Parameter_GetI(s_params, NVSDK_NGX_Parameter_SuperSampling_NeedsUpdatedDriver, &out->needsDriver);
    NVSDK_NGX_Parameter_GetUI(s_params, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMajor, &out->minDriverMajor);
    NVSDK_NGX_Parameter_GetUI(s_params, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMinor, &out->minDriverMinor);
    NVSDK_NGX_Parameter_GetI(s_params, NVSDK_NGX_Parameter_SuperSampling_FeatureInitResult, &out->initResult);
    }
    catch (...) { out->available = -1; }
}

// The device extensions NGX wants for DLSS SR on this device, one per line in buf; the count, or a negative value:
// -1 for a short buffer, -2 when NGX would not say.
CXDLSS_API int cxdlss_device_exts(VkInstance instance, VkPhysicalDevice physical, char* buf, int cap)
{
    if (!s_disc.FeatureInfo) return -2;
    try
    {
        uint32_t n = 0;
        VkExtensionProperties* p = nullptr;
        NVSDK_NGX_Result r = NVSDK_NGX_VULKAN_GetFeatureDeviceExtensionRequirements(instance, physical, &s_disc, &n, &p);
        return NVSDK_NGX_FAILED(r) ? -2 : Names(p, n, buf, cap);
    }
    catch (...) { return -2; }
}

// The instance extensions NGX wants, as cxdlss_device_exts.
CXDLSS_API int cxdlss_instance_exts(char* buf, int cap)
{
    if (!s_disc.FeatureInfo) return -2;
    try
    {
        uint32_t n = 0;
        VkExtensionProperties* p = nullptr;
        NVSDK_NGX_Result r = NVSDK_NGX_VULKAN_GetFeatureInstanceExtensionRequirements(&s_disc, &n, &p);
        return NVSDK_NGX_FAILED(r) ? -2 : Names(p, n, buf, cap);
    }
    catch (...) { return -2; }
}

// NGX's optimal render size for a dw x dh output in mode (an NVSDK_NGX_PerfQuality_Value) into out[0..1]; an
// NVSDK_NGX_Result.
CXDLSS_API uint32_t cxdlss_optimal(uint32_t dw, uint32_t dh, int mode, uint32_t* out)
{
    out[0] = out[1] = 0;
    if (!s_params) return NVSDK_NGX_Result_FAIL_NotInitialized;
    unsigned int mxw = 0, mxh = 0, mnw = 0, mnh = 0;
    float sharp = 0;
    try
    {
        return (uint32_t)NGX_DLSS_GET_OPTIMAL_SETTINGS(s_params, dw, dh, (NVSDK_NGX_PerfQuality_Value)mode, &out[0], &out[1],
                                                       &mxw, &mxh, &mnw, &mnh, &sharp);
    }
    catch (...) { out[0] = out[1] = 0; return NVSDK_NGX_Result_Fail; }
}

// A DLSS SR feature for rw x rh frames into dw x dh, recorded into cmd (which the caller submits and waits for); preset
// pins every mode's model (an NVSDK_NGX_DLSS_Hint_Render_Preset); flags are NVSDK_NGX_DLSS_Feature_Flags. An
// NVSDK_NGX_Result, the handle in *out.
CXDLSS_API uint32_t cxdlss_create(VkCommandBuffer cmd, uint32_t rw, uint32_t rh, uint32_t dw, uint32_t dh, int mode,
                                  uint32_t preset, int flags, void** out)
{
    *out = nullptr;
    if (!s_params) return NVSDK_NGX_Result_FAIL_NotInitialized;
    try
    {
    for (const char* hint : kPresetHints) NVSDK_NGX_Parameter_SetUI(s_params, hint, preset);
    NVSDK_NGX_Parameter_SetI(s_params, NVSDK_NGX_Parameter_FreeMemOnReleaseFeature, 1);
    NVSDK_NGX_DLSS_Create_Params c = {};
    c.Feature.InWidth = rw;
    c.Feature.InHeight = rh;
    c.Feature.InTargetWidth = dw;
    c.Feature.InTargetHeight = dh;
    c.Feature.InPerfQualityValue = (NVSDK_NGX_PerfQuality_Value)mode;
    c.InFeatureCreateFlags = flags;
    c.InEnableOutputSubrects = false;
    NVSDK_NGX_Handle* h = nullptr;
    NVSDK_NGX_Result r = NGX_VULKAN_CREATE_DLSS_EXT1(s_device, cmd, 1, 1, &h, s_params, &c);
    if (NVSDK_NGX_SUCCEED(r)) *out = h;
    return (uint32_t)r;
    }
    catch (...) { return NVSDK_NGX_Result_Fail; }
}

// One upscale recorded into e->cmd. Every input in SHADER_READ_ONLY_OPTIMAL and the output in GENERAL, where NGX leaves
// them again (Guide 3.4). An NVSDK_NGX_Result.
CXDLSS_API uint32_t cxdlss_evaluate(void* feature, const CxDlssEval* e)
{
    if (!s_params || !feature) return NVSDK_NGX_Result_FAIL_NotInitialized;
    try
    {
    NVSDK_NGX_Resource_VK color = Wrap(e->color, false), depth = Wrap(e->depth, false), motion = Wrap(e->motion, false);
    NVSDK_NGX_Resource_VK exposure = Wrap(e->exposure, false), output = Wrap(e->output, true);
    NVSDK_NGX_VK_DLSS_Eval_Params p = {};
    p.Feature.pInColor = &color;
    p.Feature.pInOutput = &output;
    p.pInDepth = &depth;
    p.pInMotionVectors = &motion;
    p.pInExposureTexture = e->exposure.image ? &exposure : nullptr;
    p.InJitterOffsetX = e->jitterX;
    p.InJitterOffsetY = e->jitterY;
    p.InMVScaleX = e->mvScaleX;
    p.InMVScaleY = e->mvScaleY;
    p.InRenderSubrectDimensions.Width = e->renderW;
    p.InRenderSubrectDimensions.Height = e->renderH;
    p.InReset = e->reset ? 1 : 0;
    p.InPreExposure = e->preExposure;
    p.InExposureScale = e->exposureScale;
    p.InFrameTimeDeltaInMsec = e->frameMs;
    p.InIndicatorInvertYAxis = e->invertY ? 1 : 0;
    return (uint32_t)NGX_VULKAN_EVALUATE_DLSS_EXT(e->cmd, (NVSDK_NGX_Handle*)feature, s_params, &p);
    }
    catch (...) { return NVSDK_NGX_Result_Fail; }
}

// The device memory every live DLSS feature holds, in bytes; 0 when NGX cannot say.
CXDLSS_API uint64_t cxdlss_vram()
{
    unsigned long long bytes = 0;
    try { return s_params && NVSDK_NGX_SUCCEED(NGX_DLSS_GET_STATS(s_params, &bytes)) ? bytes : 0; }
    catch (...) { return 0; }
}

// Free a feature once no submit can still reach it; an NVSDK_NGX_Result.
CXDLSS_API uint32_t cxdlss_release(void* feature)
{
    try { return feature ? (uint32_t)NVSDK_NGX_VULKAN_ReleaseFeature((NVSDK_NGX_Handle*)feature) : (uint32_t)NVSDK_NGX_Result_Success; }
    catch (...) { return NVSDK_NGX_Result_Fail; }
}

// Moves whole NGX log lines into buf (at most cap - 1 bytes, NUL-terminated); the bytes written. Lines the ring had no
// room for are counted and reported once as a line of their own.
CXDLSS_API int cxdlss_drain_log(char* buf, int cap)
{
    if (cap <= 1) return 0;
    AcquireSRWLockExclusive(&s_lock);
    size_t take = 0;
    for (size_t i = 0; i < s_ringLen && i < (size_t)cap - 1; i++)
        if (s_ring[i] == '\n') take = i + 1;
    memcpy(buf, s_ring, take);
    memmove(s_ring, s_ring + take, s_ringLen - take);
    s_ringLen -= take;
    int at = (int)take;
    if (s_dropped && s_ringLen == 0)
    {
        char line[96];
        int n = _snprintf_s(line, sizeof(line), _TRUNCATE, "cx_dlss: %u NGX log line(s) dropped, the ring was full\n", s_dropped);
        if (n > 0 && at + n < cap) { memcpy(buf + at, line, (size_t)n); at += n; s_dropped = 0; }
    }
    ReleaseSRWLockExclusive(&s_lock);
    buf[at] = 0;
    return at;
}

// NGX shut down on device (every feature released first); its parameters go with it.
CXDLSS_API void cxdlss_shutdown(VkDevice device)
{
    if (!s_device || s_device != device) return;
    try
    {
        if (s_params) NVSDK_NGX_VULKAN_DestroyParameters(s_params);
        NVSDK_NGX_VULKAN_Shutdown1(s_device);
    }
    catch (...) { }
    s_params = nullptr;
    s_device = VK_NULL_HANDLE;
    s_disc.FeatureInfo = nullptr;
}
