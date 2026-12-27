namespace Flora.Audio;

/// Lock-free snapshot of real-time PC (loopback) and microphone RMS audio levels [0..1].
public readonly record struct AudioLevels(float PcRms, float MicRms, long TimestampTicks)
{
    public static readonly AudioLevels Zero = new(0f, 0f, 0L);

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return 0f;
        double sumSq = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }
        var rms = (float)Math.Sqrt(sumSq / samples.Length);
        return float.IsFinite(rms) ? Math.Clamp(rms, 0f, 1f) : 0f;
    }

    /// Maps linear PCM RMS [0..1] onto a perceptual dB scale [0..1] (-48 dBFS .. 0 dBFS).
    public static double ToNormalized(float rms)
    {
        if (!float.IsFinite(rms) || rms <= 0.0005f) return 0.0;
        var db = 20.0 * Math.Log10(Math.Clamp(rms, 1e-4f, 1f));
        return Math.Clamp((db + 48.0) / 48.0, 0.0, 1.0);
    }

    /// Smoothly damps current level toward target (fast attack, gentle decay at ~16fps).
    public static double StepDamped(double current, float targetRms, bool active = true, double attack = 0.55, double decay = 0.22)
    {
        var target = active ? ToNormalized(targetRms) : 0.0;
        var alpha = target > current ? attack : decay;
        var next = current + (target - current) * alpha;
        return next < 0.01 ? 0.0 : Math.Clamp(next, 0.0, 1.0);
    }
}
