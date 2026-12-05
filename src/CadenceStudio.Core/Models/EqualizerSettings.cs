namespace CadenceStudio.Core.Models;

public sealed class EqualizerSettings
{
    public const int BandCount = 10;
    public static readonly double[] FrequenciesHz = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public bool Enabled { get; set; }
    public string PresetName { get; set; } = "Flat";
    public double PreampDb { get; set; }
    public bool AutoHeadroomEnabled { get; set; } = true;
    public List<double> BandGainsDb { get; set; } = Enumerable.Repeat(0d, BandCount).ToList();

    public void Normalize()
    {
        PresetName = string.IsNullOrWhiteSpace(PresetName) ? "Custom" : PresetName.Trim();
        PreampDb = NormalizeGain(PreampDb);
        BandGainsDb ??= [];

        var normalized = new List<double>(BandCount);
        for (var index = 0; index < BandCount; index++)
        {
            normalized.Add(index < BandGainsDb.Count ? NormalizeGain(BandGainsDb[index]) : 0d);
        }

        BandGainsDb = normalized;
    }

    public EqualizerSettings Clone()
    {
        Normalize();
        return new EqualizerSettings
        {
            Enabled = Enabled,
            PresetName = PresetName,
            PreampDb = PreampDb,
            AutoHeadroomEnabled = AutoHeadroomEnabled,
            BandGainsDb = [.. BandGainsDb]
        };
    }

    /// <summary>Effective preamp at the 48 kHz reference rate (display and logging).</summary>
    public double EffectivePreampDb => EffectivePreampDbAt(EqualizerResponse.ReferenceSampleRate);

    /// <summary>
    /// Preamp actually applied at <paramref name="sampleRate"/>. With auto headroom the
    /// reduction covers the peak of the combined band response, because neighbouring
    /// boosts overlap and add up beyond the largest single band gain.
    /// </summary>
    public double EffectivePreampDbAt(int sampleRate)
    {
        Normalize();
        if (!Enabled)
        {
            return 0;
        }

        if (!AutoHeadroomEnabled)
        {
            return PreampDb;
        }

        var combinedPeak = Math.Max(0, EqualizerResponse.PeakCascadeGainDb(BandGainsDb, sampleRate));
        // A negative user preamp already supplies headroom. Add only the
        // missing reduction instead of subtracting the boost a second time.
        return Math.Min(PreampDb, -combinedPeak);
    }

    private static double NormalizeGain(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, -12, 12) : 0;
}
