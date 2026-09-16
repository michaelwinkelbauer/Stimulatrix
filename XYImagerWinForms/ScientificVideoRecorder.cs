using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AForge.Video;
using AForge.Video.DirectShow;
using Accord.Video.FFMPEG;

namespace XYImagerWinForms
{
    /// <summary>
    /// Timestamps camera frames and sends them to a concurrent encoder through a bounded
    /// queue. The AVI rate metadata is finalized from the measured capture interval. Exact
    /// irregular frame intervals remain available in the timing CSV.
    /// </summary>
    internal static class ScientificVideoRecorder
    {
        private const int PreferredFrameRateDenominator = 1000;
        private const int MaximumCodecFrameRateNumerator = 60000;
        private const int EncodingQueueCapacity = 32;

        private sealed class CapturedFrame : IDisposable
        {
            public Bitmap Bitmap;
            public long SourceIndex;
            public long StopwatchTicks;
            public DateTime UtcTimestamp;

            public void Dispose()
            {
                if (Bitmap != null)
                {
                    Bitmap.Dispose();
                    Bitmap = null;
                }
            }
        }

        public static async Task<VideoRecordingResult> RecordAsync(
            string cameraMoniker,
            CameraModeChoice requestedMode,
            string videoPath,
            int durationSeconds,
            bool lockExposure,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(cameraMoniker)) throw new ArgumentException("Camera is required.", nameof(cameraMoniker));
            if (requestedMode == null) throw new ArgumentNullException(nameof(requestedMode));
            if (durationSeconds < 1) throw new ArgumentOutOfRangeException(nameof(durationSeconds));

            int targetFps = Math.Max(1, requestedMode.AverageFrameRate);

            var result = new VideoRecordingResult
            {
                ExposureLockRequested = lockExposure,
                VideoPath = videoPath,
            };

            var capturedFrames = new List<CapturedFrame>();
            var capturedFramesLock = new object();
            var encodingQueue = new BlockingCollection<CapturedFrame>(EncodingQueueCapacity);
            var firstFrameSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerReadySignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerFailureSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new VideoCaptureDevice(cameraMoniker);

            VideoCapabilities selectedCapability = null;
            foreach (VideoCapabilities capability in source.VideoCapabilities)
            {
                if (requestedMode.Matches(capability))
                {
                    selectedCapability = capability;
                    break;
                }
            }
            if (selectedCapability == null)
            {
                throw new InvalidOperationException("The selected camera mode is no longer advertised by the camera. Refresh the camera list.");
            }

            source.VideoResolution = selectedCapability;

            if (lockExposure)
            {
                try
                {
                    int exposureValue;
                    CameraControlFlags exposureFlags;
                    if (source.GetCameraProperty(CameraControlProperty.Exposure, out exposureValue, out exposureFlags))
                    {
                        result.ExposureValue = exposureValue;
                        result.ExposureLocked = source.SetCameraProperty(
                            CameraControlProperty.Exposure,
                            exposureValue,
                            CameraControlFlags.Manual);
                    }
                }
                catch
                {
                    result.ExposureLocked = false;
                }
            }

            long callbackCount = 0;
            long frameCopyFailures = 0;
            long estimatedCameraDrops = 0;
            long queueOverflowDrops = 0;
            long writtenFrames = 0;
            long lastCallbackTick = 0;
            int peakBufferedFrames = 0;
            int writerHasFailed = 0;
            double expectedTicks = Stopwatch.Frequency / (double)targetFps;
            Exception writerError = null;

            Task writerTask = Task.Run(() =>
            {
                try
                {
                    using (var writer = new VideoFileWriter())
                    {
                        // AVI is opened with a provisional camera rate. Once capture is
                        // complete, its rate headers are replaced with the measured rate.
                        writer.Open(videoPath, requestedMode.Width, requestedMode.Height,
                            new Accord.Math.Rational(targetFps, 1), VideoCodec.MPEG4, 20 * 1024 * 1024);
                        writerReadySignal.TrySetResult(true);

                        foreach (CapturedFrame captured in encodingQueue.GetConsumingEnumerable())
                        {
                            try
                            {
                                writer.WriteVideoFrame(captured.Bitmap);
                                Interlocked.Increment(ref writtenFrames);
                            }
                            finally
                            {
                                captured.Dispose();
                            }
                        }

                        writer.Flush();
                    }
                }
                catch (Exception ex)
                {
                    writerError = ex;
                    Interlocked.Exchange(ref writerHasFailed, 1);
                    writerReadySignal.TrySetException(ex);
                    writerFailureSignal.TrySetResult(true);
                }
                finally
                {
                    CapturedFrame pending;
                    while (encodingQueue.TryTake(out pending)) pending.Dispose();
                }
            });

            NewFrameEventHandler handler = (sender, args) =>
            {
                long nowTick = Stopwatch.GetTimestamp();
                DateTime nowUtc = DateTime.UtcNow;
                long sourceIndex = Interlocked.Increment(ref callbackCount) - 1;
                long priorTick = Interlocked.Exchange(ref lastCallbackTick, nowTick);

                if (priorTick > 0)
                {
                    double intervals = (nowTick - priorTick) / expectedTicks;
                    long missing = Math.Max(0L, (long)Math.Round(intervals) - 1L);
                    if (missing > 0) Interlocked.Add(ref estimatedCameraDrops, missing);
                }

                Bitmap clone = null;
                CapturedFrame captured = null;
                try
                {
                    clone = (Bitmap)args.Frame.Clone();
                    captured = new CapturedFrame
                    {
                        Bitmap = clone,
                        SourceIndex = sourceIndex,
                        StopwatchTicks = nowTick,
                        UtcTimestamp = nowUtc
                    };
                    clone = null;

                    if (Volatile.Read(ref writerHasFailed) != 0)
                    {
                        Interlocked.Increment(ref queueOverflowDrops);
                        captured.Dispose();
                        captured = null;
                        return;
                    }

                    lock (capturedFramesLock)
                    {
                        // Serialize queue/list insertion so their frame order remains
                        // identical even if a camera driver invokes callbacks concurrently.
                        if (!encodingQueue.TryAdd(captured))
                        {
                            Interlocked.Increment(ref queueOverflowDrops);
                            captured.Dispose();
                            captured = null;
                            return;
                        }
                        UpdateMaximum(ref peakBufferedFrames, encodingQueue.Count);
                        capturedFrames.Add(captured);
                        captured = null;
                    }
                    firstFrameSignal.TrySetResult(true);
                }
                catch
                {
                    Interlocked.Increment(ref frameCopyFailures);
                    if (clone != null) clone.Dispose();
                    if (captured != null) captured.Dispose();
                }
            };

            bool cancelled = false;
            Exception captureError = null;
            source.NewFrame += handler;
            try
            {
                await writerReadySignal.Task;
                source.Start();

                Task firstCompleted = await Task.WhenAny(
                    firstFrameSignal.Task,
                    writerFailureSignal.Task,
                    Task.Delay(5000, cancellationToken));
                if (firstCompleted == writerFailureSignal.Task)
                    throw new IOException("The video encoder stopped before the first frame was captured.", writerError);
                if (firstCompleted != firstFrameSignal.Task)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException("No frame was received from the camera within 5 seconds.");
                }

                try
                {
                    Task durationTask = Task.Delay(TimeSpan.FromSeconds(durationSeconds), cancellationToken);
                    Task captureCompleted = await Task.WhenAny(durationTask, writerFailureSignal.Task);
                    if (captureCompleted == writerFailureSignal.Task)
                        throw new IOException("The video encoder stopped during acquisition.", writerError);
                    await durationTask;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
            }
            catch (Exception ex)
            {
                captureError = ex;
            }
            finally
            {
                source.NewFrame -= handler;
                try
                {
                    if (source.IsRunning)
                    {
                        source.SignalToStop();
                        source.WaitForStop();
                    }
                }
                catch
                {
                    try { if (source.IsRunning) source.Stop(); } catch { }
                }
            }

            encodingQueue.CompleteAdding();
            await writerTask;

            CapturedFrame[] frames;
            lock (capturedFramesLock)
            {
                frames = capturedFrames.ToArray();
                capturedFrames.Clear();
            }

            result.DeliveredFrames = Interlocked.Read(ref callbackCount);
            result.WrittenFrames = Interlocked.Read(ref writtenFrames);
            result.QueueOverflowDrops = Interlocked.Read(ref queueOverflowDrops);
            result.FrameCopyFailures = Interlocked.Read(ref frameCopyFailures);
            result.EstimatedCameraDrops = Interlocked.Read(ref estimatedCameraDrops);
            result.PeakBufferedFrames = peakBufferedFrames;

            try
            {
                if (writerError != null) throw writerError;
                if (frames.Length < 2 || frames[frames.Length - 1].StopwatchTicks <= frames[0].StopwatchTicks)
                    throw new InvalidOperationException(
                        "The camera delivered fewer than two timed frames, so an actual frame rate cannot be determined.");

                result.ActualCaptureSpanSeconds =
                    (frames[frames.Length - 1].StopwatchTicks - frames[0].StopwatchTicks) /
                    (double)Stopwatch.Frequency;
                if (!cancelled && result.ActualCaptureSpanSeconds < durationSeconds * 0.9)
                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                        "Camera frames cover only {0:F3} of the requested {1} seconds.",
                        result.ActualCaptureSpanSeconds, durationSeconds));
                if (result.QueueOverflowDrops != 0)
                    throw new InvalidOperationException(
                        "The encoding queue overflowed; the resulting video is incomplete.");
                if (result.WrittenFrames != frames.Length)
                    throw new InvalidOperationException(
                        "The number of encoded frames does not match the number of timestamped frames.");

                result.ActualFps = (frames.Length - 1) * Stopwatch.Frequency /
                                   (double)(frames[frames.Length - 1].StopwatchTicks - frames[0].StopwatchTicks);
                var measuredFrameRate = CreateMeasuredFrameRate(result.ActualFps);
                result.EncodedFpsNumerator = measuredFrameRate.Numerator;
                result.EncodedFpsDenominator = measuredFrameRate.Denominator;
                PatchAviFrameRate(videoPath, measuredFrameRate);
                PopulateFrameTiming(result.FrameTimings, frames, targetFps);
            }
            catch (Exception ex)
            {
                writerError = ex;
            }

            if (captureError != null) throw captureError;
            if (writerError != null)
                throw new IOException("Video encoding failed. A partial AVI may exist and is not scientifically valid.", writerError);
            if (cancelled) cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private static Accord.Math.Rational CreateMeasuredFrameRate(double actualFps)
        {
            if (double.IsNaN(actualFps) || double.IsInfinity(actualFps) || actualFps <= 0)
                throw new InvalidOperationException("The measured frame rate is not valid for video encoding.");

            int denominator = Math.Min(
                PreferredFrameRateDenominator,
                Math.Max(1, (int)Math.Floor(MaximumCodecFrameRateNumerator / actualFps)));
            double scaled = Math.Round(actualFps * denominator);
            if (scaled < 1 || scaled > MaximumCodecFrameRateNumerator)
                throw new InvalidOperationException("The measured frame rate is outside the supported encoding range.");

            // Accord 3.8's Rational(double) constructor can overflow Int32 for ordinary
            // non-integer rates. MPEG-4 also rejects very large time-base numerators, so
            // keep the measured rate within that codec limit while preserving milli-FPS
            // precision for normal camera rates. Exact capture times remain in the CSV.
            return new Accord.Math.Rational((int)scaled, denominator);
        }

        private static void UpdateMaximum(ref int maximum, int candidate)
        {
            int current = Volatile.Read(ref maximum);
            while (candidate > current)
            {
                int observed = Interlocked.CompareExchange(ref maximum, candidate, current);
                if (observed == current) return;
                current = observed;
            }
        }

        private static void PopulateFrameTiming(
            ICollection<VideoFrameTiming> output,
            CapturedFrame[] frames,
            int targetFps)
        {
            long previousTick = 0;
            long firstTick = frames[0].StopwatchTicks;

            for (int index = 0; index < frames.Length; index++)
            {
                CapturedFrame captured = frames[index];
                double elapsedMs = (captured.StopwatchTicks - firstTick) * 1000.0 / Stopwatch.Frequency;
                double intervalMs = previousTick == 0
                    ? 0.0
                    : (captured.StopwatchTicks - previousTick) * 1000.0 / Stopwatch.Frequency;
                long missingBefore = previousTick == 0
                    ? 0L
                    : Math.Max(0L, (long)Math.Round(intervalMs * targetFps / 1000.0) - 1L);

                output.Add(new VideoFrameTiming
                {
                    VideoFrameIndex = index,
                    SourceFrameIndex = captured.SourceIndex,
                    UtcTimestamp = captured.UtcTimestamp,
                    ElapsedMilliseconds = elapsedMs,
                    IntervalMilliseconds = intervalMs,
                    EstimatedMissingBefore = missingBefore
                });
                previousTick = captured.StopwatchTicks;
            }
        }

        private static void PatchAviFrameRate(string path, Accord.Math.Rational frameRate)
        {
            const int maximumHeaderBytes = 1024 * 1024;
            byte[] header;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int bytesToRead = (int)Math.Min(input.Length, maximumHeaderBytes);
                header = new byte[bytesToRead];
                int offset = 0;
                while (offset < header.Length)
                {
                    int read = input.Read(header, offset, header.Length - offset);
                    if (read == 0) break;
                    offset += read;
                }
            }

            int moviOffset = FindFourCc(header, "movi", 0, header.Length);
            int searchLimit = moviOffset >= 0 ? moviOffset : header.Length;
            int mainHeaderOffset = FindFourCc(header, "avih", 0, searchLimit);
            int streamHeaderOffset = -1;
            int searchOffset = 0;
            while (searchOffset < searchLimit)
            {
                int candidate = FindFourCc(header, "strh", searchOffset, searchLimit);
                if (candidate < 0) break;
                if (candidate + 12 <= header.Length &&
                    header[candidate + 8] == (byte)'v' &&
                    header[candidate + 9] == (byte)'i' &&
                    header[candidate + 10] == (byte)'d' &&
                    header[candidate + 11] == (byte)'s')
                {
                    streamHeaderOffset = candidate;
                    break;
                }
                searchOffset = candidate + 4;
            }

            if (mainHeaderOffset < 0 || mainHeaderOffset + 12 > header.Length ||
                BitConverter.ToInt32(header, mainHeaderOffset + 4) < 56)
                throw new InvalidDataException("The AVI main header could not be located for measured-FPS finalization.");
            if (streamHeaderOffset < 0 || streamHeaderOffset + 36 > header.Length ||
                BitConverter.ToInt32(header, streamHeaderOffset + 4) < 56)
                throw new InvalidDataException("The AVI video stream header could not be located for measured-FPS finalization.");

            uint microsecondsPerFrame = checked((uint)Math.Max(1.0,
                Math.Round(1000000.0 * frameRate.Denominator / frameRate.Numerator)));
            using (var output = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            using (var writer = new BinaryWriter(output))
            {
                output.Position = mainHeaderOffset + 8;
                writer.Write(microsecondsPerFrame);
                output.Position = streamHeaderOffset + 28;
                writer.Write(frameRate.Denominator);
                writer.Write(frameRate.Numerator);
                writer.Flush();
            }
        }

        private static int FindFourCc(byte[] buffer, string value, int start, int limit)
        {
            if (value == null || value.Length != 4) throw new ArgumentException("FOURCC must contain four characters.", nameof(value));
            int finalStart = Math.Min(buffer.Length, limit) - 4;
            for (int index = Math.Max(0, start); index <= finalStart; index++)
            {
                if (buffer[index] == (byte)value[0] &&
                    buffer[index + 1] == (byte)value[1] &&
                    buffer[index + 2] == (byte)value[2] &&
                    buffer[index + 3] == (byte)value[3])
                    return index;
            }
            return -1;
        }

    }
}
