// 单频段跟随器，照 AF Media Bar 的 SpectrumBandFollower / SpectrumPeakTracker 移植：
// 显示值上升快、下降慢，峰值先保持再回落，帧率无关——同一段真实时间跑多少帧结果一致。
namespace DimensionalRadio.Plugins.Shared;

/// <summary>跟随节奏的公共常量，时间常数都按动效时长折算。</summary>
internal static class SpectrumMotion
{
    /// <summary>跟随动画的基准时长，AF 的动效快速档。</summary>
    public static readonly TimeSpan FastDuration = TimeSpan.FromMilliseconds(120);

    /// <summary>帧间隔：跟随器按这个节奏推进。</summary>
    public static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    /// <summary>UI 卡顿后不能一次跳过整段动画。</summary>
    public static readonly TimeSpan MaximumFrameElapsed = TimeSpan.FromMilliseconds(50);

    /// <summary>指数跟随的吸附容差；没有它计时器会为 0.0001 的差距一直空转。</summary>
    public const float FollowerTolerance = 0.002f;

    /// <summary>上升时间常数占动效时长的比例；约 40 ms，打击乐不会拖慢。</summary>
    public const double RiseFraction = 0.33;

    /// <summary>下降时间常数占动效时长的比例；约 140 ms，回落比上升慢。</summary>
    public const double FallFraction = 1.17;

    /// <summary>峰值保持时长（秒）。</summary>
    public const float PeakHoldSeconds = 0.45f;

    /// <summary>峰值下落速度（单位/秒）。</summary>
    public const float PeakFallPerSecond = 0.8f;

    public static double RiseTimeConstantSeconds(TimeSpan fastDuration) =>
        Math.Max(0, fastDuration.TotalSeconds) * RiseFraction;

    public static double FallTimeConstantSeconds(TimeSpan fastDuration) =>
        Math.Max(0, fastDuration.TotalSeconds) * FallFraction;
}

/// <summary>单频段的跟随状态：显示值加一个保持后下落的峰值。</summary>
internal struct SpectrumBandFollower
{
    /// <summary>当前显示值（0–1）。</summary>
    public float Level { get; private set; }

    /// <summary>回落中的峰值（0–1）。</summary>
    public float Peak { get; private set; }

    /// <summary>峰值保持剩余时间（秒）。</summary>
    public double HoldSeconds { get; private set; }

    /// <summary>按真实经过时间向目标推进一步。</summary>
    public void Advance(float target, TimeSpan elapsed, TimeSpan fastDuration)
    {
        var goal = float.IsFinite(target) ? Math.Clamp(target, 0f, 1f) : 0f;
        if (!float.IsFinite(Level)) Level = 0;
        if (!float.IsFinite(Peak)) Peak = 0;
        if (elapsed <= TimeSpan.Zero)
        {
            if (Level == 0 && Peak == 0) Level = goal;
            return;
        }

        var seconds = elapsed.TotalSeconds;
        var timeConstant = goal > Level
            ? SpectrumMotion.RiseTimeConstantSeconds(fastDuration)
            : SpectrumMotion.FallTimeConstantSeconds(fastDuration);
        if (timeConstant <= 0 || seconds <= 0)
        {
            Level = goal;
        }
        else
        {
            var factor = 1 - Math.Exp(-seconds / timeConstant);
            Level += (goal - Level) * (float)factor;
            if (Math.Abs(goal - Level) <= SpectrumMotion.FollowerTolerance) Level = goal;
        }

        if (Level >= Peak)
        {
            Peak = Level;
            HoldSeconds = SpectrumMotion.PeakHoldSeconds;
        }
        else
        {
            var remaining = seconds;
            if (HoldSeconds > 0)
            {
                var consumed = Math.Min(HoldSeconds, remaining);
                HoldSeconds -= consumed;
                remaining -= consumed;
            }

            if (remaining > 0)
            {
                Peak = Math.Max(Level, Peak - SpectrumMotion.PeakFallPerSecond * (float)remaining);
                if (Peak - Level <= SpectrumMotion.FollowerTolerance) Peak = Level;
            }
        }
    }

    /// <summary>直接落到目标；隐藏或清空时使用。</summary>
    public void Snap(float target)
    {
        var goal = float.IsFinite(target) ? Math.Clamp(target, 0f, 1f) : 0f;
        Level = goal;
        Peak = goal;
        HoldSeconds = 0;
    }

    /// <summary>显示值和峰值是否都已落到目标附近。</summary>
    public readonly bool IsSettled(float target)
    {
        var goal = float.IsFinite(target) ? Math.Clamp(target, 0f, 1f) : 0f;
        return Math.Abs(Level - goal) <= SpectrumMotion.FollowerTolerance &&
               Math.Abs(Peak - Level) <= SpectrumMotion.FollowerTolerance;
    }
}

/// <summary>柱状图专用的峰值状态：柱高交给 WPF 合成线程动画，峰值帽按帧保持和下落。</summary>
internal struct SpectrumPeakTracker
{
    /// <summary>回落中的峰值（0–1）。</summary>
    public float Peak { get; private set; }

    /// <summary>峰值保持剩余时间（秒）。</summary>
    public double HoldSeconds { get; private set; }

    /// <summary>采样到达时立即抬高新的峰值，不等下一帧。</summary>
    public void Observe(float level)
    {
        var goal = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
        if (goal >= Peak)
        {
            Peak = goal;
            HoldSeconds = SpectrumMotion.PeakHoldSeconds;
        }
    }

    /// <summary>用当前采样电平推进峰值。</summary>
    public void Advance(float level, TimeSpan elapsed)
    {
        var goal = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
        if (!float.IsFinite(Peak)) Peak = 0;
        if (elapsed <= TimeSpan.Zero) return;

        var seconds = elapsed.TotalSeconds;
        if (goal >= Peak)
        {
            Peak = goal;
            HoldSeconds = SpectrumMotion.PeakHoldSeconds;
        }
        else
        {
            var remaining = seconds;
            if (HoldSeconds > 0)
            {
                var consumed = Math.Min(HoldSeconds, remaining);
                HoldSeconds -= consumed;
                remaining -= consumed;
            }

            if (remaining > 0)
            {
                Peak = Math.Max(goal, Peak - SpectrumMotion.PeakFallPerSecond * (float)remaining);
                if (Peak - goal <= SpectrumMotion.FollowerTolerance) Peak = goal;
            }
        }
    }

    /// <summary>直接落到电平；隐藏或清空时使用。</summary>
    public void Snap(float level)
    {
        Peak = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
        HoldSeconds = 0;
    }

    /// <summary>峰值是否已经回到当前电平附近。</summary>
    public readonly bool IsSettled(float level) =>
        Peak - (float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f) <= SpectrumMotion.FollowerTolerance;
}
