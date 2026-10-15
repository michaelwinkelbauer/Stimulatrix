using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AForge.Video;
using AForge.Video.DirectShow;
using Accord.Video.FFMPEG;

namespace XYImagerWinForms
{
    internal static class ScientificVideoRecorder
    {
        private const string Magic = "STIMRAW1";
        private static readonly SemaphoreSlim AssemblyGate = new SemaphoreSlim(1, 1);

        private sealed class Frame : IDisposable
        {
            public Bitmap Bitmap; public long SourceIndex; public long Tick; public DateTime Utc;
            public void Dispose() { if (Bitmap != null) { Bitmap.Dispose(); Bitmap = null; } }
        }

        public static async Task<VideoRecordingResult> RecordAsync(string moniker, CameraModeChoice mode, string videoPath,
            int seconds, bool lockExposure, CancellationToken cancellationToken, bool deferAssembly = false)
        {
            if (string.IsNullOrWhiteSpace(moniker)) throw new ArgumentException("Camera is required.", nameof(moniker));
            if (mode == null) throw new ArgumentNullException(nameof(mode));
            if (seconds < 1) throw new ArgumentOutOfRangeException(nameof(seconds));
            int targetFps = Math.Max(1, mode.AverageFrameRate);
            var result = new VideoRecordingResult { ExposureLockRequested = lockExposure, VideoPath = videoPath };
            var frames = new List<Frame>(); var framesLock = new object();
            var queue = new BlockingCollection<Frame>(new ConcurrentQueue<Frame>(), Math.Max(50, targetFps * 4));
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var spoolFailure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new VideoCaptureDevice(moniker); VideoCapabilities capability = null;
            foreach (VideoCapabilities item in source.VideoCapabilities) if (mode.Matches(item)) { capability = item; break; }
            if (capability == null) throw new InvalidOperationException("The selected camera mode is no longer advertised by the camera.");
            source.VideoResolution = capability;
            if (lockExposure)
            {
                try { int value; CameraControlFlags flags; if (source.GetCameraProperty(CameraControlProperty.Exposure, out value, out flags)) { result.ExposureValue = value; result.ExposureLocked = source.SetCameraProperty(CameraControlProperty.Exposure, value, CameraControlFlags.Manual); } }
                catch { result.ExposureLocked = false; }
            }

            string rawPath = videoPath + ".raw.partial"; Exception spoolError = null; long callbacks = 0, copyFailures = 0, cameraDrops = 0, queueDrops = 0, lastTick = 0; int peak = 0, spoolFailed = 0;
            Task spoolTask = Task.Run(() =>
            {
                BinaryWriter raw = null; StreamWriter timing = null; int width = 0, height = 0, stride = 0; long seq = 0, previous = 0;
                try
                {
                    raw = new BinaryWriter(new FileStream(rawPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan), System.Text.Encoding.ASCII);
                    timing = new StreamWriter(rawPath + ".timing.csv", false, new System.Text.UTF8Encoding(false)); raw.Write(System.Text.Encoding.ASCII.GetBytes(Magic));
                    timing.WriteLine("capture_sequence,source_frame_index,utc_timestamp,elapsed_ms,interval_ms,estimated_missing_before,width,height");
                    foreach (Frame frame in queue.GetConsumingEnumerable())
                    {
                        try
                        {
                            Bitmap bitmap = frame.Bitmap, normalized = null;
                            try
                            {
                                if (bitmap.PixelFormat != PixelFormat.Format24bppRgb) { normalized = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format24bppRgb); using (Graphics g = Graphics.FromImage(normalized)) g.DrawImageUnscaled(bitmap, 0, 0); bitmap = normalized; }
                                BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                                try
                                {
                                    int currentStride = Math.Abs(data.Stride); if (width == 0) { width = bitmap.Width; height = bitmap.Height; stride = currentStride; raw.Write(width); raw.Write(height); raw.Write(stride); }
                                    if (width != bitmap.Width || height != bitmap.Height || stride != currentStride) throw new InvalidDataException("Camera delivered changing frame dimensions.");
                                    byte[] bytes = new byte[stride * height]; Marshal.Copy(data.Scan0, bytes, 0, bytes.Length); raw.Write(bytes);
                                }
                                finally { bitmap.UnlockBits(data); }
                            }
                            finally { normalized?.Dispose(); }
                            double elapsed = frame.Tick * 1000.0 / Stopwatch.Frequency, interval = previous == 0 ? 0 : (frame.Tick - previous) * 1000.0 / Stopwatch.Frequency;
                            long missing = previous == 0 ? 0 : Math.Max(0L, (long)Math.Round(interval * targetFps / 1000.0) - 1L);
                            timing.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3:F3},{4:F3},{5},{6},{7}", seq++, frame.SourceIndex, frame.Utc.ToString("O", CultureInfo.InvariantCulture), elapsed, interval, missing, frame.Bitmap.Width, frame.Bitmap.Height)); previous = frame.Tick;
                        }
                        finally { frame.Dispose(); }
                    }
                }
                catch (Exception ex) { spoolError = ex; Interlocked.Exchange(ref spoolFailed, 1); spoolFailure.TrySetResult(true); }
                finally { try { timing?.Flush(); timing?.Dispose(); } catch { } try { raw?.Flush(); raw?.Dispose(); } catch { } Frame pending; while (queue.TryTake(out pending)) pending.Dispose(); }
            });

            NewFrameEventHandler handler = (sender, args) =>
            {
                long now = Stopwatch.GetTimestamp(), sourceIndex = Interlocked.Increment(ref callbacks) - 1; DateTime utc = DateTime.UtcNow; long previous = Interlocked.Exchange(ref lastTick, now);
                if (previous > 0) { long missing = Math.Max(0L, (long)Math.Round(((now - previous) / (double)Stopwatch.Frequency) * targetFps) - 1L); if (missing > 0) Interlocked.Add(ref cameraDrops, missing); }
                Bitmap clone = null; Frame frame = null;
                try
                {
                    clone = (Bitmap)args.Frame.Clone(); frame = new Frame { Bitmap = clone, SourceIndex = sourceIndex, Tick = now, Utc = utc }; clone = null;
                    if (Volatile.Read(ref spoolFailed) != 0 || !queue.TryAdd(frame)) { Interlocked.Increment(ref queueDrops); frame.Dispose(); frame = null; return; }
                    lock (framesLock) frames.Add(frame); UpdateMaximum(ref peak, queue.Count); first.TrySetResult(true);
                }
                catch { Interlocked.Increment(ref copyFailures); clone?.Dispose(); frame?.Dispose(); }
            };
            bool cancelled = false; Exception captureError = null; source.NewFrame += handler;
            try
            {
                source.Start(); Task firstDone = await Task.WhenAny(first.Task, spoolFailure.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
                if (firstDone == spoolFailure.Task) throw new IOException("Raw acquisition spool failed.", spoolError);
                if (firstDone != first.Task) { cancellationToken.ThrowIfCancellationRequested(); throw new TimeoutException("No frame was received from the camera within 10 seconds."); }
                try { Task duration = Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken); Task done = await Task.WhenAny(duration, spoolFailure.Task); if (done == spoolFailure.Task) throw new IOException("Raw acquisition spool failed.", spoolError); await duration; }
                catch (OperationCanceledException) { cancelled = true; }
            }
            catch (Exception ex) { captureError = ex; }
            finally { source.NewFrame -= handler; try { if (source.IsRunning) { source.SignalToStop(); source.WaitForStop(); } } catch { try { source.Stop(); } catch { } } }
            queue.CompleteAdding(); await spoolTask;
            Frame[] captured; lock (framesLock) captured = frames.ToArray();
            result.DeliveredFrames = callbacks; result.WrittenFrames = captured.Length; result.QueueOverflowDrops = queueDrops; result.FrameCopyFailures = copyFailures; result.EstimatedCameraDrops = cameraDrops; result.PeakBufferedFrames = peak; result.RawSpoolPath = rawPath; result.CaptureTimingPath = rawPath + ".timing.csv";
            if (captureError != null) throw captureError; if (spoolError != null) throw new IOException("Raw acquisition spool failed.", spoolError);
            if (captured.Length < 2 || captured[captured.Length - 1].Tick <= captured[0].Tick) throw new InvalidOperationException("The camera delivered fewer than two timed frames.");
            result.ActualCaptureSpanSeconds = (captured[captured.Length - 1].Tick - captured[0].Tick) / (double)Stopwatch.Frequency;
            if (!cancelled && result.ActualCaptureSpanSeconds < seconds * 0.9) throw new InvalidOperationException("Camera frames did not cover the requested duration.");
            result.ActualFps = (captured.Length - 1) * Stopwatch.Frequency / (double)(captured[captured.Length - 1].Tick - captured[0].Tick); var rate = CreateRate(result.ActualFps); result.EncodedFpsNumerator = rate.Numerator; result.EncodedFpsDenominator = rate.Denominator; PopulateTiming(result.FrameTimings, captured, targetFps); result.CaptureComplete = true;
            if (deferAssembly) { result.FinalizationTask = Task.Run(() => FinalizeAsync(result, rate)); return result; }
            return await FinalizeAsync(result, rate);
        }

        private static async Task<VideoRecordingResult> FinalizeAsync(VideoRecordingResult result, Accord.Math.Rational rate)
        {
            await AssemblyGate.WaitAsync(); string partial = result.VideoPath + ".partial.avi";
            try { await Task.Run(() => Assemble(result, rate, partial)); if (File.Exists(result.VideoPath)) TryDelete(partial); else File.Move(partial, result.VideoPath); result.VideoFileSizeBytes = new FileInfo(result.VideoPath).Length; result.ActualDataRateBitsPerSecond = result.WrittenFrames * result.ActualFps > 0 ? result.VideoFileSizeBytes * 8.0 / (result.WrittenFrames / result.ActualFps) : 0; result.Success = true; TryDelete(result.RawSpoolPath); TryDelete(result.CaptureTimingPath); }
            catch (Exception ex) { result.ErrorMessage = ex.Message; result.Success = false; if (File.Exists(result.VideoPath)) TryDelete(partial); }
            finally { AssemblyGate.Release(); }
            return result;
        }

        private static void Assemble(VideoRecordingResult result, Accord.Math.Rational rate, string partial)
        {
            if (File.Exists(partial)) File.Delete(partial);
            using (var input = new BinaryReader(new FileStream(result.RawSpoolPath, FileMode.Open, FileAccess.Read, FileShare.Read), System.Text.Encoding.ASCII))
            using (var writer = new VideoFileWriter())
            {
                if (new string(input.ReadChars(8)) != Magic) throw new InvalidDataException("Invalid raw capture spool header."); int width = input.ReadInt32(), height = input.ReadInt32(), stride = input.ReadInt32(); int frameBytes = checked(stride * height); if (width <= 0 || height <= 0 || stride < width * 3) throw new InvalidDataException("Invalid raw capture dimensions."); writer.Open(partial, width, height, rate, VideoCodec.FFV1, 20 * 1024 * 1024);
                for (int i = 0; i < result.WrittenFrames; i++) { byte[] bytes = input.ReadBytes(frameBytes); if (bytes.Length != frameBytes) throw new EndOfStreamException("Raw capture spool ended early."); using (var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb)) { BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb); try { if (Math.Abs(data.Stride) != stride) throw new InvalidDataException("Raw capture stride mismatch."); Marshal.Copy(bytes, 0, data.Scan0, bytes.Length); } finally { bitmap.UnlockBits(data); } writer.WriteVideoFrame(bitmap); } } writer.Flush();
            }
        }

        private static Accord.Math.Rational CreateRate(double fps) { int denominator = Math.Min(1000, Math.Max(1, (int)Math.Floor(60000 / fps))); int numerator = checked((int)Math.Round(fps * denominator)); if (numerator < 1 || numerator > 60000) throw new InvalidOperationException("Measured frame rate is outside the supported range."); return new Accord.Math.Rational(numerator, denominator); }
        private static void PopulateTiming(ICollection<VideoFrameTiming> output, Frame[] frames, int targetFps) { long first = frames[0].Tick, previous = 0; for (int i = 0; i < frames.Length; i++) { Frame f = frames[i]; double elapsed = (f.Tick - first) * 1000.0 / Stopwatch.Frequency, interval = previous == 0 ? 0 : (f.Tick - previous) * 1000.0 / Stopwatch.Frequency; output.Add(new VideoFrameTiming { VideoFrameIndex = i, SourceFrameIndex = f.SourceIndex, UtcTimestamp = f.Utc, ElapsedMilliseconds = elapsed, IntervalMilliseconds = interval, EstimatedMissingBefore = previous == 0 ? 0 : Math.Max(0L, (long)Math.Round(interval * targetFps / 1000.0) - 1L) }); previous = f.Tick; } }
        private static void UpdateMaximum(ref int max, int value) { int current = Volatile.Read(ref max); while (value > current) { int old = Interlocked.CompareExchange(ref max, value, current); if (old == current) return; current = old; } }
        private static void TryDelete(string path) { try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { } }
    }
}
