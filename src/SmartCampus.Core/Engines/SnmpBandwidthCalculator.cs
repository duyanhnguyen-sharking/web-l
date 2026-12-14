using SmartCampus.Core.Interfaces;

namespace SmartCampus.Core.Engines;

public sealed class SnmpBandwidthCalculator : ISnmpBandwidthCalculator
{
    /// <summary>
    /// Computes link throughput in Mbps from two SNMP octet counter samples.
    /// Returns null if elapsed time &lt;= 0 or if the counter reset/wrapped (current &lt; previous)
    /// to avoid negative bandwidth or synthetic spikes.
    /// </summary>
    public double? CalculateMbps(ulong previousOctets, ulong currentOctets, TimeSpan elapsed, bool is64BitCounter = true)
    {
        if (elapsed.TotalSeconds <= 0)
            return null;

        if (currentOctets < previousOctets)
            return null;

        var deltaBytes = currentOctets - previousOctets;
        var bitsPerSecond = (deltaBytes * 8.0) / elapsed.TotalSeconds;
        var mbps = bitsPerSecond / 1_000_000.0;

        return Math.Round(mbps, 3);
    }
}

