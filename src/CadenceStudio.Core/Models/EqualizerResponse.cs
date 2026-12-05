namespace CadenceStudio.Core.Models;

/// <summary>
/// Magnitude response of the equalizer's cascaded peaking filters (RBJ cookbook design,
/// the same design NAudio's BiQuadFilter.PeakingEQ uses). Used to size automatic headroom
/// from the combined curve, because overlapping boosts add up beyond any single band gain.
/// </summary>
public static class EqualizerResponse
{
    public const double FilterQ = 1.4;
    public const int ReferenceSampleRate = 48000;

    /// <summary>The highest frequency a band centre may use at the given sample rate.</summary>
    public static double SafeCentreFrequency(int band, int sampleRate) =>
        Math.Min(EqualizerSettings.FrequenciesHz[band], sampleRate * 0.45);

    /// <summary>Combined gain in dB of all bands at <paramref name="frequencyHz"/>, excluding preamp.</summary>
    public static double CascadeGainDb(IReadOnlyList<double> bandGainsDb, double frequencyHz, int sampleRate)
    {
        var total = 0d;
        for (var band = 0; band < EqualizerSettings.BandCount && band < bandGainsDb.Count; band++)
        {
            total += PeakingGainDb(frequencyHz, sampleRate, SafeCentreFrequency(band, sampleRate), bandGainsDb[band]);
        }

        return total;
    }

    /// <summary>Highest combined gain in dB between 10 Hz and Nyquist, excluding preamp.</summary>
    public static double PeakCascadeGainDb(IReadOnlyList<double> bandGainsDb, int sampleRate)
    {
        if (bandGainsDb.All(gain => gain == 0))
        {
            return 0;
        }

        // Dense 1/48-octave scan that also includes every band centre exactly, so a lone
        // boost reports its own gain without approximation.
        var nyquist = sampleRate / 2d;
        var step = Math.Pow(2, 1d / 48);
        var candidates = new List<double>();
        for (var f = 10d; f < nyquist; f *= step)
        {
            candidates.Add(f);
        }

        for (var band = 0; band < EqualizerSettings.BandCount; band++)
        {
            candidates.Add(SafeCentreFrequency(band, sampleRate));
        }

        var bestFrequency = candidates[0];
        var best = double.NegativeInfinity;
        foreach (var frequency in candidates)
        {
            var gain = CascadeGainDb(bandGainsDb, frequency, sampleRate);
            if (gain > best)
            {
                best = gain;
                bestFrequency = frequency;
            }
        }

        // Refine between the neighbouring scan points (golden-section search on log frequency).
        var low = Math.Log(Math.Max(10, bestFrequency / step));
        var high = Math.Log(Math.Min(nyquist * 0.9999, bestFrequency * step));
        var ratio = (Math.Sqrt(5) - 1) / 2;
        for (var iteration = 0; iteration < 40 && high > low; iteration++)
        {
            var a = high - ratio * (high - low);
            var b = low + ratio * (high - low);
            if (CascadeGainDb(bandGainsDb, Math.Exp(a), sampleRate) >= CascadeGainDb(bandGainsDb, Math.Exp(b), sampleRate))
            {
                high = b;
            }
            else
            {
                low = a;
            }
        }

        return Math.Max(best, CascadeGainDb(bandGainsDb, Math.Exp((low + high) / 2), sampleRate));
    }

    private static double PeakingGainDb(double frequencyHz, int sampleRate, double centreHz, double gainDb)
    {
        if (gainDb == 0)
        {
            return 0;
        }

        var a = Math.Pow(10, gainDb / 40);
        var w0 = 2 * Math.PI * centreHz / sampleRate;
        var alpha = Math.Sin(w0) / (2 * FilterQ);
        var cos = Math.Cos(w0);
        var w = 2 * Math.PI * frequencyHz / sampleRate;

        // |H(e^jw)| for H(z) = (b0 + b1 z^-1 + b2 z^-2) / (a0 + a1 z^-1 + a2 z^-2)
        double b0 = 1 + alpha * a, b1 = -2 * cos, b2 = 1 - alpha * a;
        double a0 = 1 + alpha / a, a1 = -2 * cos, a2 = 1 - alpha / a;
        var numeratorRe = b0 + b1 * Math.Cos(w) + b2 * Math.Cos(2 * w);
        var numeratorIm = -(b1 * Math.Sin(w) + b2 * Math.Sin(2 * w));
        var denominatorRe = a0 + a1 * Math.Cos(w) + a2 * Math.Cos(2 * w);
        var denominatorIm = -(a1 * Math.Sin(w) + a2 * Math.Sin(2 * w));
        var magnitudeSquared = (numeratorRe * numeratorRe + numeratorIm * numeratorIm) /
            (denominatorRe * denominatorRe + denominatorIm * denominatorIm);
        return 10 * Math.Log10(magnitudeSquared);
    }
}
