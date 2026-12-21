namespace AudioNovelify.SoundStage;

/// <summary>
/// Pure sidechain-style ducking math: voice-active intervals map to a gain
/// curve for the music bed. No audio, no NAudio — unit-testable in isolation.
/// </summary>
public static class DuckingEnvelope
{
    /// <summary>Merge overlapping/adjacent intervals into disjoint [startMs, endMs) spans.</summary>
    public static IReadOnlyList<(int StartMs, int EndMs)> MergeIntervals(
        IEnumerable<(int StartMs, int EndMs)> intervals)
    {
        var sorted = intervals
            .Where(i => i.EndMs > i.StartMs)
            .OrderBy(i => i.StartMs)
            .ThenBy(i => i.EndMs)
            .ToList();

        var merged = new List<(int, int)>(sorted.Count);
        foreach (var (start, end) in sorted)
        {
            if (merged.Count > 0 && start <= merged[^1].Item2)
            {
                var last = merged[^1];
                merged[^1] = (last.Item1, Math.Max(last.Item2, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }
        return merged;
    }

    /// <summary>
    /// Exponential smoothing coefficient for one sample at the given rate.
    /// tau = time constant in seconds; coefficient approaches 1 (follow input)
    /// as the window widens.
    /// </summary>
    public static double SmoothingCoeff(double sampleRateHz, double tauSeconds) =>
        1.0 - Math.Exp(-1.0 / (Math.Max(1e-9, tauSeconds) * sampleRateHz));

    /// <summary>
    /// Computes the bed gain (linear, 0..1) per sample from voice-active spans.
    /// Target gain is <paramref name="duckFloorLinear"/> while voice is active
    /// and <paramref name="bedLinear"/> otherwise; transitions use a single-pole
    /// exponential with separate attack/release time constants, so the curve is
    /// deterministic given the same inputs.
    /// </summary>
    /// <param name="totalSamples">Length of the output buffer.</param>
    /// <param name="sampleRateHz">Envelope sample rate (matches the bed rate).</param>
    /// <param name="voiceSpansMs">Raw voice intervals; overlapping spans are merged.</param>
    /// <param name="bedLinear">Unducked music level (e.g. 0.5 for -6 dB).</param>
    /// <param name="duckFloorLinear">Ducked music level (e.g. 0.125 for -18 dB).</param>
    /// <param name="attackSeconds">Time to drop to the duck floor while voice is active.</param>
    /// <param name="releaseSeconds">Time to rise back to bed level after voice stops.</param>
    public static float[] Compute(
        int totalSamples,
        double sampleRateHz,
        IEnumerable<(int StartMs, int EndMs)> voiceSpansMs,
        double bedLinear = 0.5,
        double duckFloorLinear = 0.125,
        double attackSeconds = 0.15,
        double releaseSeconds = 0.6)
    {
        if (totalSamples < 0)
            throw new ArgumentOutOfRangeException(nameof(totalSamples));
        bedLinear = Math.Clamp(bedLinear, 0.0, 1.0);
        duckFloorLinear = Math.Clamp(duckFloorLinear, 0.0, bedLinear);

        var gain = new float[totalSamples];
        if (totalSamples == 0)
            return gain;

        var spans = MergeIntervals(voiceSpansMs);
        if (spans.Count == 0)
        {
            Array.Fill(gain, (float)bedLinear);
            return gain;
        }

        var attackCoeff = SmoothingCoeff(sampleRateHz, attackSeconds);
        var releaseCoeff = SmoothingCoeff(sampleRateHz, releaseSeconds);

        var current = (float)bedLinear;
        var spanIndex = 0;
        // Pre-compute span boundaries in samples, clamped to the buffer.
        var spanStartSamples = new int[spans.Count];
        var spanEndSamples = new int[spans.Count];
        for (var s = 0; s < spans.Count; s++)
        {
            spanStartSamples[s] = Math.Clamp((int)(spans[s].StartMs / 1000.0 * sampleRateHz), 0, totalSamples);
            spanEndSamples[s] = Math.Clamp((int)(spans[s].EndMs / 1000.0 * sampleRateHz), 0, totalSamples);
        }

        for (var i = 0; i < totalSamples; i++)
        {
            // Advance past finished spans.
            while (spanIndex < spans.Count && i >= spanEndSamples[spanIndex])
                spanIndex++;

            var voiceActive = spanIndex < spans.Count && i >= spanStartSamples[spanIndex];
            var target = voiceActive ? duckFloorLinear : bedLinear;
            var coeff = voiceActive ? attackCoeff : releaseCoeff;
            current = (float)(current + coeff * (target - current));
            gain[i] = current;
        }
        return gain;
    }

    /// <summary>Equal-power crossfade weights, length n, t in [0,1].</summary>
    public static void CrossfadeWeights(float[] outA, float[] outB, int n, double t)
    {
        t = Math.Clamp((float)t, 0f, 1f);
        var angle = t * (float)(Math.PI / 2.0);
        var a = (float)Math.Cos(angle);
        var b = (float)Math.Sin(angle);
        // Snap float-roundoff negatives at the endpoints to exact 0/1.
        if (a < 1e-6f) a = 0f;
        if (b < 1e-6f) b = 0f;
        for (var i = 0; i < n; i++)
        {
            outA[i] = a;
            outB[i] = b;
        }
    }
}