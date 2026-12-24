using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace NovaSonics.Services
{
    public static partial class AutoEqParser
    {
        public const long MaxFileSizeBytes = 256 * 1024; // 256 KB
        private const double ReferenceSampleRateHz = 96000.0;

        public static readonly double[] Nova7BandFrequencies =
        {
            31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0
        };

        [GeneratedRegex(
            @"^Filter(?:\s+\d+)?\s*:\s*(?:(?<off>OFF)\b.*|ON\s+(?<type>PK|LSC?|HSC?)\s+Fc\s+(?<fc>[+-]?\d+(?:\.\d+)?)\s*Hz\s+Gain\s+(?<gain>[+-]?\d+(?:\.\d+)?)\s*dB(?:\s+Q\s+(?<q>[+-]?\d+(?:\.\d+)?))?\s*(?:#.*)?)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ApoFilterRegex();

        private readonly record struct ApoFilter(string Type, double FcHz, double GainDb, double Q);

        public static bool TryParseFile(string filePath, out float[] bands, out string error)
        {
            bands = new float[10];
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                error = "AutoEQ file could not be found.";
                return false;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.Length <= 0)
                {
                    error = "AutoEQ file is empty.";
                    return false;
                }
                if (info.Length > MaxFileSizeBytes)
                {
                    error = "AutoEQ file exceeds the 256 KB size limit.";
                    return false;
                }

                string content = File.ReadAllText(filePath);
                return TryParse(content, out bands, out error);
            }
            catch (Exception ex)
            {
                error = $"Could not read AutoEQ file: {ex.Message}";
                return false;
            }
        }

        public static bool TryParse(string? content, out float[] bands, out string error)
        {
            bands = new float[10];
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(content))
            {
                error = "AutoEQ file is empty.";
                return false;
            }

            // 1. Check for GraphicEQ line first
            using var reader = new StringReader(content);
            string? line;
            var apoFilters = new List<ApoFilter>();
            bool hasDisabledFilter = false;
            bool invalidFilter = false;

            while ((line = reader.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

                if (trimmed.StartsWith("GraphicEQ:", StringComparison.OrdinalIgnoreCase))
                {
                    string payload = trimmed["GraphicEQ:".Length..].Trim();
                    return TryParseGraphicEq(payload, out bands, out error);
                }

                if (!trimmed.StartsWith("Filter", StringComparison.OrdinalIgnoreCase)) continue;
                var match = ApoFilterRegex().Match(trimmed);
                if (!match.Success)
                {
                    // Export headers such as "Filter Settings file" and "Filters: 2"
                    // are metadata. A malformed Filter: or Filter N: is still an error.
                    var suffix = trimmed.AsSpan("Filter".Length).TrimStart();
                    if (!suffix.IsEmpty && (suffix[0] == ':' || char.IsAsciiDigit(suffix[0]))) invalidFilter = true;
                    continue;
                }
                if (match.Groups["off"].Success)
                {
                    hasDisabledFilter = true;
                    continue;
                }

                string type = match.Groups["type"].Value.ToUpperInvariant();
                double q = 0.7071067811865476;
                if (!double.TryParse(match.Groups["fc"].Value, CultureInfo.InvariantCulture, out double fc) ||
                    !double.TryParse(match.Groups["gain"].Value, CultureInfo.InvariantCulture, out double gain) ||
                    !double.IsFinite(fc) || fc <= 0 || fc >= ReferenceSampleRateHz / 2.0 || !double.IsFinite(gain) ||
                    (match.Groups["q"].Success
                        ? !double.TryParse(match.Groups["q"].Value, CultureInfo.InvariantCulture, out q) || !double.IsFinite(q) || q <= 0.01
                        : type == "PK"))
                {
                    invalidFilter = true;
                    continue;
                }
                apoFilters.Add(new ApoFilter(type, fc, gain, q));
            }

            if (invalidFilter)
            {
                error = "Invalid or unsupported EqualizerAPO filter. Check the filter type, frequency, gain and Q.";
                return false;
            }

            if (apoFilters.Count > 0)
            {
                bands = EvaluateApoFilters(apoFilters);
                return true;
            }

            if (hasDisabledFilter)
            {
                // All declared filters were OFF -> flat curve
                return true;
            }

            error = "Unsupported AutoEQ format. Expected a GraphicEQ: line or EqualizerAPO Filter (PK/LS/HS) entries.";
            return false;
        }

        private static bool TryParseGraphicEq(string payload, out float[] bands, out string error)
        {
            bands = new float[10];
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(payload))
            {
                error = "GraphicEQ line contains no frequency/gain pairs.";
                return false;
            }

            var points = new List<(double Freq, double Gain)>();
            string[] segments = payload.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (string segment in segments)
            {
                string[] parts = segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    error = $"Malformed GraphicEQ point: \"{segment}\".";
                    return false;
                }

                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double freq) ||
                    !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double gain) ||
                    !double.IsFinite(freq) || freq <= 0 || !double.IsFinite(gain))
                {
                    error = $"Invalid numeric values in GraphicEQ point: \"{segment}\".";
                    return false;
                }

                points.Add((freq, gain));
            }

            if (points.Count == 0)
            {
                error = "GraphicEQ line contains no valid frequency/gain pairs.";
                return false;
            }

            // Collapse exact duplicate frequencies (last value wins)
            var deduped = new List<(double Freq, double Gain)>(points.Count);
            foreach (var pt in points.OrderBy(p => p.Freq))
            {
                if (deduped.Count > 0 && Math.Abs(deduped[^1].Freq - pt.Freq) < 1e-6)
                {
                    deduped[^1] = pt;
                }
                else
                {
                    deduped.Add(pt);
                }
            }

            for (int i = 0; i < Nova7BandFrequencies.Length; i++)
            {
                double targetFreq = Nova7BandFrequencies[i];
                double interpolated = InterpolateLogFrequency(deduped, targetFreq);
                bands[i] = ClampAndRoundHalfDb(interpolated);
            }

            return true;
        }

        private static double InterpolateLogFrequency(List<(double Freq, double Gain)> points, double targetFreq)
        {
            if (targetFreq <= points[0].Freq) return points[0].Gain;
            if (targetFreq >= points[^1].Freq) return points[^1].Gain;

            double logTarget = Math.Log10(targetFreq);
            for (int i = 0; i < points.Count - 1; i++)
            {
                var (f1, g1) = points[i];
                var (f2, g2) = points[i + 1];
                if (targetFreq >= f1 && targetFreq <= f2)
                {
                    double log1 = Math.Log10(f1);
                    double log2 = Math.Log10(f2);
                    double span = log2 - log1;
                    if (span <= 1e-12) return g1;
                    double t = (logTarget - log1) / span;
                    return g1 + (g2 - g1) * t;
                }
            }

            return points[^1].Gain;
        }

        private static float[] EvaluateApoFilters(List<ApoFilter> filters)
        {
            var result = new float[Nova7BandFrequencies.Length];
            for (int i = 0; i < Nova7BandFrequencies.Length; i++)
            {
                double totalDb = 0.0;
                double freq = Nova7BandFrequencies[i];
                for (int f = 0; f < filters.Count; f++)
                {
                    totalDb += EvaluateBiquadMagnitudeDb(filters[f], freq);
                }
                result[i] = ClampAndRoundHalfDb(totalDb);
            }
            return result;
        }

        private static double EvaluateBiquadMagnitudeDb(ApoFilter filter, double evalFreqHz)
        {
            if (Math.Abs(filter.GainDb) < 1e-9) return 0.0;

            double w0 = 2.0 * Math.PI * filter.FcHz / ReferenceSampleRateHz;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double a = Math.Pow(10.0, filter.GainDb / 40.0);
            double alpha = sinW0 / (2.0 * filter.Q);

            double b0, b1, b2, a0, a1, a2;
            switch (filter.Type)
            {
                case "PK":
                    b0 = 1.0 + alpha * a;
                    b1 = -2.0 * cosW0;
                    b2 = 1.0 - alpha * a;
                    a0 = 1.0 + alpha / a;
                    a1 = -2.0 * cosW0;
                    a2 = 1.0 - alpha / a;
                    break;

                case "LS":
                case "LSC":
                {
                    double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
                    b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
                    b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
                    b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
                    a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
                    a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
                    a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
                    break;
                }

                case "HS":
                case "HSC":
                {
                    double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
                    b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
                    b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
                    b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
                    a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
                    a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
                    a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
                    break;
                }

                default:
                    return 0.0;
            }

            double w = 2.0 * Math.PI * evalFreqHz / ReferenceSampleRateHz;
            double cosW = Math.Cos(w);
            double sinW = Math.Sin(w);
            double cos2W = Math.Cos(2.0 * w);
            double sin2W = Math.Sin(2.0 * w);

            double numRe = b0 + b1 * cosW + b2 * cos2W;
            double numIm = -b1 * sinW - b2 * sin2W;
            double denRe = a0 + a1 * cosW + a2 * cos2W;
            double denIm = -a1 * sinW - a2 * sin2W;

            double numMagSq = numRe * numRe + numIm * numIm;
            double denMagSq = denRe * denRe + denIm * denIm;
            if (denMagSq <= 1e-24 || numMagSq <= 1e-24) return 0.0;

            return 10.0 * Math.Log10(numMagSq / denMagSq);
        }

        internal static float ClampAndRoundHalfDb(double gainDb)
        {
            if (!double.IsFinite(gainDb)) return 0f;
            double clamped = Math.Clamp(gainDb, -10.0, 10.0);
            return (float)(Math.Round(clamped * 2.0, MidpointRounding.AwayFromZero) / 2.0);
        }
    }
}
