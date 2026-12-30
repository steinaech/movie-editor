namespace MovieEditor.Core;

/// <summary>
/// Integer time helpers using flicks (1 / 705,600,000 second).
/// Every common video frame rate (24, 25, 30, 48, 50, 60, 23.976, 29.97, 59.94)
/// and audio sample rate (44.1 kHz, 48 kHz) divides 705,600,000 evenly or with exact rational precision.
/// </summary>
public static class Flicks
{
    public const long PerSecond = 705_600_000L;
    public const long PerMillisecond = 705_600L;
    public const long PerMicrosecond = 705L; // approximate; prefer rational conversion for exactness

    public static long FromSeconds(double seconds) => (long)Math.Round(seconds * PerSecond);

    public static double ToSeconds(long flicks) => (double)flicks / PerSecond;

    public static double ToMilliseconds(long flicks) => (double)flicks / PerMillisecond;

    public static long FromMilliseconds(double ms) => (long)Math.Round(ms * PerMillisecond);

    /// <summary>
    /// Converts a rational timestamp (value * num / den seconds) to flicks using 128-bit integer math
    /// to avoid overflow and floating-point drift.
    /// </summary>
    public static long FromRational(long value, long num, long den)
    {
        if (den <= 0)
            throw new ArgumentOutOfRangeException(nameof(den), "Denominator must be positive.");

        Int128 scaled = (Int128)value * num * PerSecond;
        Int128 half = scaled >= 0 ? den / 2 : -(den / 2);
        return (long)((scaled + half) / den);
    }

    /// <summary>
    /// Converts a sample index at the given audio sample rate to flicks.
    /// </summary>
    public static long FromAudioSamples(long sampleIndex, int sampleRate)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        return FromRational(sampleIndex, 1, sampleRate);
    }

    /// <summary>
    /// Converts flicks to the nearest audio sample index at the given sample rate.
    /// </summary>
    public static long ToAudioSamples(long flicks, int sampleRate)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        Int128 scaled = (Int128)flicks * sampleRate;
        Int128 half = scaled >= 0 ? PerSecond / 2 : -(PerSecond / 2);
        return (long)((scaled + half) / PerSecond);
    }

    /// <summary>
    /// Formats flicks as H:MM:SS.ff (centiseconds, matching Movie Maker's time display).
    /// </summary>
    public static string FormatTimecode(long flicks)
    {
        if (flicks < 0) flicks = 0;
        long totalCentiseconds = (long)Math.Floor((double)flicks / (PerSecond / 100.0));
        long cs = totalCentiseconds % 100;
        long totalSeconds = totalCentiseconds / 100;
        long sec = totalSeconds % 60;
        long totalMinutes = totalSeconds / 60;
        long min = totalMinutes % 60;
        long hours = totalMinutes / 60;
        return $"{hours}:{min:00}:{sec:00}.{cs:00}";
    }
}
