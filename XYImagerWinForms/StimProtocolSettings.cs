using System;
using System.Globalization;

namespace XYImagerWinForms
{
    /// <summary>
    /// Immutable, validated stimulation settings. WireText properties retain the exact
    /// invariant-culture text accepted from the UI, so validation does not alter the
    /// existing microcontroller command format, field order, spacing, or line ending.
    /// </summary>
    internal sealed class StimProtocolSettings
    {
        private StimProtocolSettings(string frequencyText, string pulseText,
            string durationText, string intervalText, double frequencyHz,
            double pulseValue, double durationHours, double intervalHours)
        {
            FrequencyText = frequencyText;
            PulseText = pulseText;
            DurationText = durationText;
            IntervalText = intervalText;
            FrequencyHz = frequencyHz;
            PulseValue = pulseValue;
            DurationHours = durationHours;
            IntervalHours = intervalHours;
        }

        public string FrequencyText { get; }
        public string PulseText { get; }
        public string DurationText { get; }
        public string IntervalText { get; }
        public double FrequencyHz { get; }
        public double PulseValue { get; }
        public double DurationHours { get; }
        public double IntervalHours { get; }

        public string ToWireLine(char channel, bool zeroInterval)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4}",
                channel, FrequencyText, PulseText, DurationText,
                zeroInterval ? "0" : IntervalText);
        }

        public static bool TryCreate(string frequency, string pulse, string duration,
            string interval, out StimProtocolSettings settings, out string error)
        {
            settings = null;
            error = null;
            string f = (frequency ?? string.Empty).Trim();
            string p = (pulse ?? string.Empty).Trim();
            string d = (duration ?? string.Empty).Trim();
            string i = (interval ?? string.Empty).Trim();

            double frequencyHz = 0, pulseValue = 0, durationHours = 0, intervalHours = 0;
            if (!TryInvariant(f, out frequencyHz) || frequencyHz <= 0)
                error = "Frequency must be a positive number using '.' as decimal separator.";
            else if (!TryInvariant(p, out pulseValue) || pulseValue <= 0)
                error = "Pulse value must be a positive number using '.' as decimal separator.";
            else if (!TryInvariant(d, out durationHours) || durationHours < 0)
                error = "Duration must be zero or positive, in hours, using '.' as decimal separator.";
            else if (!TryInvariant(i, out intervalHours) || intervalHours < 0)
                error = "Interval must be zero or positive, in hours, using '.' as decimal separator.";

            if (error != null) return false;
            settings = new StimProtocolSettings(f, p, d, i, frequencyHz,
                pulseValue, durationHours, intervalHours);
            return true;
        }

        private static bool TryInvariant(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                   !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
