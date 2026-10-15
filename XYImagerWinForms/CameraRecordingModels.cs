using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AForge.Video.DirectShow;

namespace XYImagerWinForms
{
    internal sealed class CameraModeChoice
    {
        public CameraModeChoice(VideoCapabilities capability)
        {
            if (capability == null) throw new ArgumentNullException(nameof(capability));

            Width = capability.FrameSize.Width;
            Height = capability.FrameSize.Height;
            AverageFrameRate = capability.AverageFrameRate > 0
                ? capability.AverageFrameRate
                : Math.Max(1, capability.MaximumFrameRate);
            MaximumFrameRate = Math.Max(AverageFrameRate, capability.MaximumFrameRate);
            BitCount = capability.BitCount;
        }

        public int Width { get; }
        public int Height { get; }
        public int AverageFrameRate { get; }
        public int MaximumFrameRate { get; }
        public int BitCount { get; }

        public bool Matches(VideoCapabilities capability)
        {
            if (capability == null) return false;

            int averageFrameRate = capability.AverageFrameRate > 0
                ? capability.AverageFrameRate
                : Math.Max(1, capability.MaximumFrameRate);
            int maximumFrameRate = Math.Max(
                capability.AverageFrameRate > 0 ? capability.AverageFrameRate : 1,
                capability.MaximumFrameRate);

            return capability.FrameSize.Width == Width &&
                   capability.FrameSize.Height == Height &&
                   averageFrameRate == AverageFrameRate &&
                   maximumFrameRate == MaximumFrameRate &&
                   capability.BitCount == BitCount;
        }

        public override string ToString()
        {
            string maxPart = MaximumFrameRate != AverageFrameRate
                ? string.Format(CultureInfo.InvariantCulture, " (max {0})", MaximumFrameRate)
                : string.Empty;
            return string.Format(CultureInfo.InvariantCulture,
                "{0} x {1} @ {2} fps{3}, {4} bit",
                Width, Height, AverageFrameRate, maxPart, BitCount);
        }
    }

    internal sealed class VideoRecordingResult
    {
        public string VideoPath { get; set; }
        public List<VideoFrameTiming> FrameTimings { get; } = new List<VideoFrameTiming>();
        public long DeliveredFrames { get; set; }
        public long WrittenFrames { get; set; }
        public long EstimatedCameraDrops { get; set; }
        public long QueueOverflowDrops { get; set; }
        public long FrameCopyFailures { get; set; }
        public double ActualFps { get; set; }
        public double ActualCaptureSpanSeconds { get; set; }
        public int EncodedFpsNumerator { get; set; }
        public int EncodedFpsDenominator { get; set; }
        public int PeakBufferedFrames { get; set; }
        public bool ExposureLockRequested { get; set; }
        public bool ExposureLocked { get; set; }
        public int ExposureValue { get; set; }
        public bool CaptureComplete { get; set; }
        public bool Success { get; set; }
        public string ErrorMessage { get; set; }
        public string RawSpoolPath { get; set; }
        public string CaptureTimingPath { get; set; }
        public Task<VideoRecordingResult> FinalizationTask { get; set; }
        public long VideoFileSizeBytes { get; set; }
        public double ActualDataRateBitsPerSecond { get; set; }
    }

    internal sealed class VideoFrameTiming
    {
        public long VideoFrameIndex { get; set; }
        public long SourceFrameIndex { get; set; }
        public DateTime UtcTimestamp { get; set; }
        public double ElapsedMilliseconds { get; set; }
        public double IntervalMilliseconds { get; set; }
        public long EstimatedMissingBefore { get; set; }
    }
}
