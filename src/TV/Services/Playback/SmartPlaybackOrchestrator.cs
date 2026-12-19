namespace TV.Services.Playback;

internal readonly record struct PlaybackFeatureFlags(
    bool NativeAdvancedColor,
    bool ColorRestoration,
    bool ClarityEnhancement,
    bool SmartPrefetch,
    bool AdaptiveQuality);

internal readonly record struct SmartPlaybackContext(
    PlaybackFeatureFlags Features,
    bool DisplayIsHdr,
    VideoColorKind SourceColorKind,
    bool IsHighResolution,
    int AdaptiveDowngradeSteps,
    bool WeakNetworkActive,
    double GpuFrameCostMs,
    double GpuFrameBudgetMs,
    bool IsNetworkStream,
    bool PreferFrameQueue = false);

internal readonly record struct SmartPlaybackPlan(
    bool UseCustomRenderer,
    bool OutputHdr10,
    bool SkipNativeVideoViewPreInit,
    double ClarityBoost,
    double EnhancementScaleCap,
    double TargetBufferSeconds,
    int PreferredConcurrencyCap,
    long ProxyGlobalCacheCapBytes,
    long ProxyOwnerCacheCapBytes,
    int PrewarmTimeoutMs,
    bool PauseRemoteSeekThumbnails,
    string SynergySummary,
    bool UseFrameQueue = false);

/// <summary>
/// Deep cross-feature orchestrator coordinating Native Advanced Color, Color Restoration,
/// Dual-Scale Clarity Enhancement, Smart Prefetch, and Adaptive Quality together.
/// Eliminates redundant swapchain double-init, couples proxy memory budgets to high-res D3D11 pools,
/// compensates adaptive bitrate/resolution step-downs with controlled clarity boosts,
/// and protects locked-quality playback horizons under weak network conditions.
/// </summary>
internal static class SmartPlaybackOrchestrator
{
    private const long Mb = 1024L * 1024L;

    // LibVLC 3.0.24 Direct3D11 occasionally waits ~500 ms at its render fence
    // on this adapter with 32.0.101.8332 and 32.0.101.8860. Only route
    // reproduced revisions through the frame queue. Other drivers keep zero-copy.
    internal static bool NeedsFrameQueue(int vendor, int device, long revision) =>
        vendor == 0x8086 && device == 0x7d67 &&
        revision is 0x0020_0000_0065_208c or 0x0020_0000_0065_229c;

    // Bounds are for visible source pixels, independent of window size or DPI.
    internal static bool FitsClarity(int width, int height) =>
        width > 0 && height > 0 && Math.Max(width, height) <= 1920 && Math.Min(width, height) <= 1080;

    internal static SmartPlaybackPlan Evaluate(in SmartPlaybackContext context)
    {
        var f = context.IsHighResolution ? context.Features with { ClarityEnhancement = false } : context.Features;
        var isEnhancedColor = VideoColorCompatibility.IsEnhancedColor(context.SourceColorKind);
        var isTenBit = VideoColorCompatibility.IsTenBitColor(context.SourceColorKind);
        var wantsNativeHdr = f.NativeAdvancedColor && context.DisplayIsHdr && isTenBit;

        // HDR/Dolby color processing and ordinary-resolution clarity share one custom pass.
        // High-resolution SDR without a color-conversion requirement stays on native D3D11,
        // avoiding the DX11 -> CPU NV12 -> GPU round trip that starves playback and audio.
        var requiresCustomColor = context.SourceColorKind == VideoColorKind.DolbyVisionProfile5 ||
            (f.ColorRestoration && isEnhancedColor && !wantsNativeHdr);
        var queueFrames = context.PreferFrameQueue && !context.IsHighResolution &&
            context.SourceColorKind is VideoColorKind.Unknown or VideoColorKind.Sdr;
        var useCustom = queueFrames || requiresCustomColor || f.ClarityEnhancement;
        var outputHdr10 = wantsNativeHdr;
        var skipVideoViewPreInit = useCustom;

        // AdaptiveQuality x ClarityEnhancement synergy: compensate clarity gently when stepped down.
        var clarityBoost = 1.0;
        if (f.ClarityEnhancement)
        {
            clarityBoost = context.AdaptiveDowngradeSteps switch
            {
                1 => 1.18,
                >= 2 => 1.30,
                _ => 1.0
            };
        }

        // GPU frame-budget guard: prioritize holding steady 60fps by stepping into 5-tap clarity (< 0.65)
        // before scaling down clarity compensation boost.
        var enhancementScaleCap = 1.0;
        if (context.GpuFrameBudgetMs > 1.0 && context.GpuFrameCostMs > context.GpuFrameBudgetMs * 1.05)
        {
            enhancementScaleCap = 0.60;
            clarityBoost = Math.Min(clarityBoost, 1.15);
        }

        // SmartPrefetch x AdaptiveQuality x Memory coupling:
        // - Prefetch ON + Adaptive OFF (user locked 原画/4K): expand target buffer horizon up to 36s and funnel to 1-lane on weak links.
        // - Both ON: 24s (30s weak link) + extended prewarm window.
        // - Prefetch OFF: compact 12s buffer horizon.
        double targetBufferSeconds;
        int concurrencyCap;
        if (f.SmartPrefetch && !f.AdaptiveQuality)
        {
            targetBufferSeconds = 36.0;
            concurrencyCap = context.WeakNetworkActive ? 1 : 3;
        }
        else if (f.SmartPrefetch)
        {
            targetBufferSeconds = context.WeakNetworkActive ? 30.0 : 24.0;
            concurrencyCap = context.WeakNetworkActive ? 1 : 3;
        }
        else
        {
            targetBufferSeconds = 12.0;
            concurrencyCap = 2;
        }

        long proxyGlobalCap;
        long proxyOwnerCap;
        if (useCustom && context.IsHighResolution)
        {
            // Tight memory footprint when 4K/HDR + custom D3D11 frame pool + SmartPrefetch + Adaptive are active together.
            proxyGlobalCap = 128L * Mb;
            proxyOwnerCap = 72L * Mb;
        }
        else if (useCustom || context.IsHighResolution)
        {
            proxyGlobalCap = 160L * Mb;
            proxyOwnerCap = 96L * Mb;
        }
        else
        {
            proxyGlobalCap = 192L * Mb;
            proxyOwnerCap = 128L * Mb;
        }

        var prewarmTimeoutMs = f.SmartPrefetch && f.AdaptiveQuality ? 1800 : 1200;
        var pauseRemoteSeekThumbs = context.IsNetworkStream && context.WeakNetworkActive && (f.SmartPrefetch || f.AdaptiveQuality);

        var summary = BuildSummary(f, wantsNativeHdr, useCustom, context.IsHighResolution, context.AdaptiveDowngradeSteps, clarityBoost, targetBufferSeconds, pauseRemoteSeekThumbs);

        return new SmartPlaybackPlan(
            useCustom,
            outputHdr10,
            skipVideoViewPreInit,
            clarityBoost,
            enhancementScaleCap,
            targetBufferSeconds,
            concurrencyCap,
            proxyGlobalCap,
            proxyOwnerCap,
            prewarmTimeoutMs,
            pauseRemoteSeekThumbs,
            summary,
            queueFrames);
    }

    private static string BuildSummary(
        PlaybackFeatureFlags f,
        bool wantsNativeHdr,
        bool useCustom,
        bool isHighRes,
        int downgradeSteps,
        double clarityBoost,
        double targetBufferSec,
        bool pauseThumbs)
    {
        var tags = new List<string>(4);
        if (wantsNativeHdr && f.ClarityEnhancement) tags.Add("HDR10+清晰度单Pass");
        else if (useCustom && f.ColorRestoration && f.ClarityEnhancement) tags.Add("色彩还原+清晰度融合");
        else if (f.ClarityEnhancement) tags.Add("清晰度增强");

        if (f.ClarityEnhancement && downgradeSteps > 0 && clarityBoost > 1.01)
            tags.Add($"降档清晰补偿({clarityBoost:0.00}x)");
        if (f.SmartPrefetch && !f.AdaptiveQuality)
            tags.Add($"锁画质大缓冲({targetBufferSec:0}s)");
        if (useCustom && isHighRes)
            tags.Add("高分紧致内存");
        if (pauseThumbs)
            tags.Add("弱网带宽护航");

        return tags.Count > 0 ? string.Join(" · ", tags) : "标准平衡";
    }
}
