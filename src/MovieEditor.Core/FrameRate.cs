namespace MovieEditor.Core;

/// <summary>
/// Exact rational frame rate (e.g. 30/1, 30000/1001 for 29.97 fps, 24000/1001 for 23.976 fps).
/// </summary>
public readonly record struct FrameRate(int Numerator, int Denominator)
{
    public static readonly FrameRate Fps23976 = new(24000, 1001);
    public static readonly FrameRate Fps24 = new(24, 1);
    public static readonly FrameRate Fps25 = new(25, 1);
    public static readonly FrameRate Fps2997 = new(30000, 1001);
    public static readonly FrameRate Fps30 = new(30, 1);
    public static readonly FrameRate Fps50 = new(50, 1);
    public static readonly FrameRate Fps5994 = new(60000, 1001);
    public static readonly FrameRate Fps60 = new(60, 1);

    public double Value => Denominator > 0 ? (double)Numerator / Denominator : 0;

    /// <summary>
    /// Exact integer flicks per frame (exact for 24, 25, 30, 48, 50, 60, 23.976, 29.97, 59.94, 120).
    /// Note: for 30000/1001, 705,600,000 * 1001 / 30000 = 23,543,520 exact flicks!
    /// </summary>
    public long FlicksPerFrame
    {
        get
        {
            if (Numerator <= 0 || Denominator <= 0)
                throw new InvalidOperationException($"Invalid frame rate {Numerator}/{Denominator}.");

            Int128 num = (Int128)Flicks.PerSecond * Denominator;
            return (long)((num + Numerator / 2) / Numerator);
        }
    }

    /// <summary>
    /// Whether this frame rate divides flicks with zero remainder.
    /// </summary>
    public bool IsExactInFlicks =>
        Numerator > 0 && Denominator > 0 && ((Int128)Flicks.PerSecond * Denominator) % Numerator == 0;

    public long FrameToFlicks(long frameIndex)
    {
        if (Numerator <= 0 || Denominator <= 0)
            throw new InvalidOperationException($"Invalid frame rate {Numerator}/{Denominator}.");

        return Flicks.FromRational(frameIndex, Denominator, Numerator);
    }

    public long FlicksToFrameIndex(long flicks)
    {
        if (Numerator <= 0 || Denominator <= 0)
            throw new InvalidOperationException($"Invalid frame rate {Numerator}/{Denominator}.");

        Int128 scaled = (Int128)flicks * Numerator;
        Int128 denom = (Int128)Flicks.PerSecond * Denominator;
        if (scaled >= 0)
            return (long)((scaled + denom / 2) / denom);
        return (long)((scaled - denom / 2) / denom);
    }

    public long SnapToFrame(long flicks) => FrameToFlicks(FlicksToFrameIndex(flicks));

    public override string ToString()
    {
        if (Denominator == 1) return $"{Numerator} fps";
        return $"{Value:0.##} fps";
    }
}
