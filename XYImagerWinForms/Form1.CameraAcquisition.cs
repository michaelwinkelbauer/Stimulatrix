using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AForge.Video.DirectShow;

namespace XYImagerWinForms
{
    public partial class Form1
    {
        private readonly List<CameraModeChoice> availableCameraModes = new List<CameraModeChoice>();
        private CameraModeChoice selectedCameraMode;
        private string selectedCameraModeMoniker;
        private bool lockExposureForRecording = true;
        private int stageSettleMilliseconds = 500;
        private Button buttonCameraAcquisitionSettings;
        private Stopwatch runTimingClock;

        private void InitializeScientificCameraControls()
        {
            buttonCameraAcquisitionSettings = new Button
            {
                Name = "buttonCameraAcquisitionSettings",
                Location = new Point(462, 102),
                Size = new Size(90, 34),
                Text = "Mode...",
                UseVisualStyleBackColor = true
            };
            buttonCameraAcquisitionSettings.Click += ButtonCameraAcquisitionSettings_Click;
            tabPageSystem.Controls.Add(buttonCameraAcquisitionSettings);
            buttonCameraAcquisitionSettings.BringToFront();
        }

        private void RefreshCameraModesForSelectedCamera()
        {
            CameraModeChoice previousMode = selectedCameraMode;
            string previousMoniker = selectedCameraModeMoniker;
            availableCameraModes.Clear();
            selectedCameraMode = null;

            int cameraIndex = comboBoxCamera != null ? comboBoxCamera.SelectedIndex : -1;
            if (videoDevices == null || cameraIndex < 0 || cameraIndex >= videoDevices.Count)
            {
                UpdateCameraSettingsButton();
                return;
            }

            try
            {
                string currentMoniker = videoDevices[cameraIndex].MonikerString;
                var probe = new VideoCaptureDevice(currentMoniker);
                IEnumerable<CameraModeChoice> modes = probe.VideoCapabilities
                    .Select(capability => new CameraModeChoice(capability))
                    .GroupBy(mode => new { mode.Width, mode.Height, mode.AverageFrameRate, mode.MaximumFrameRate, mode.BitCount })
                    .Select(group => group.First())
                    .OrderByDescending(mode => mode.Width * mode.Height)
                    .ThenByDescending(mode => mode.AverageFrameRate);

                availableCameraModes.AddRange(modes);
                if (previousMode != null && string.Equals(previousMoniker, currentMoniker, StringComparison.Ordinal))
                {
                    selectedCameraMode = availableCameraModes.FirstOrDefault(mode =>
                        mode.Width == previousMode.Width &&
                        mode.Height == previousMode.Height &&
                        mode.AverageFrameRate == previousMode.AverageFrameRate &&
                        mode.MaximumFrameRate == previousMode.MaximumFrameRate &&
                        mode.BitCount == previousMode.BitCount);
                }
                if (selectedCameraMode == null)
                    selectedCameraMode = PickDefaultCameraMode(availableCameraModes);
                selectedCameraModeMoniker = currentMoniker;
            }
            catch (Exception ex)
            {
                toolStripStatusLabel1.Text = "Could not read camera modes: " + ex.Message;
            }

            UpdateCameraSettingsButton();
        }

        private static CameraModeChoice PickDefaultCameraMode(IList<CameraModeChoice> modes)
        {
            if (modes == null || modes.Count == 0) return null;

            double maximumArea = modes.Max(mode => (double)mode.Width * mode.Height);
            double targetArea = maximumArea / 2.0;
            return modes
                .OrderBy(mode => Math.Abs((mode.Width * (double)mode.Height) - targetArea))
                .ThenByDescending(mode => mode.AverageFrameRate)
                .First();
        }

        private void UpdateCameraSettingsButton()
        {
            if (buttonCameraAcquisitionSettings == null) return;
            buttonCameraAcquisitionSettings.Enabled = selectedCameraMode != null;
            buttonCameraAcquisitionSettings.Text = selectedCameraMode == null ? "No modes" : "Mode...";
            buttonCameraAcquisitionSettings.AccessibleDescription = selectedCameraMode == null
                ? "No camera mode available"
                : string.Format("Current mode {0} by {1} at {2} frames per second",
                    selectedCameraMode.Width, selectedCameraMode.Height, selectedCameraMode.AverageFrameRate);
        }

        private void ButtonCameraAcquisitionSettings_Click(object sender, EventArgs e)
        {
            if (availableCameraModes.Count == 0)
            {
                MessageBox.Show("No modes are available for the selected well camera.", "Camera mode",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dialog = new Form())
            using (var modeLabel = new Label())
            using (var modeBox = new ComboBox())
            using (var exposureBox = new CheckBox())
            using (var settleLabel = new Label())
            using (var settleBox = new NumericUpDown())
            using (var explanation = new Label())
            using (var okButton = new Button())
            using (var cancelButton = new Button())
            {
                dialog.Text = "Scientific camera acquisition settings";
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                dialog.ClientSize = new Size(610, 280);

                modeLabel.AutoSize = true;
                modeLabel.Location = new Point(18, 18);
                modeLabel.Text = "Camera-advertised resolution and frame rate:";

                modeBox.DropDownStyle = ComboBoxStyle.DropDownList;
                modeBox.Location = new Point(18, 45);
                modeBox.Size = new Size(570, 28);
                foreach (CameraModeChoice mode in availableCameraModes) modeBox.Items.Add(mode);
                int selectedIndex = availableCameraModes.IndexOf(selectedCameraMode);
                modeBox.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;

                exposureBox.AutoSize = true;
                exposureBox.Location = new Point(18, 88);
                exposureBox.Text = "Lock the camera's current exposure in manual mode while recording";
                exposureBox.Checked = lockExposureForRecording;

                settleLabel.AutoSize = true;
                settleLabel.Location = new Point(18, 122);
                settleLabel.Text = "Wait after stage idle before imaging (ms):";

                settleBox.Location = new Point(455, 118);
                settleBox.Size = new Size(133, 28);
                settleBox.Minimum = 0;
                settleBox.Maximum = 10000;
                settleBox.Increment = 100;
                settleBox.Value = stageSettleMilliseconds;

                explanation.AutoSize = false;
                explanation.Location = new Point(18, 158);
                explanation.Size = new Size(570, 48);
                explanation.Text = "The selected FPS is requested from the camera. Frames are timestamped and encoded concurrently through a bounded RAM queue. The AVI rate is finalized from the measured capture FPS; exact timing gaps remain in the CSV.";

                okButton.Text = "OK";
                okButton.DialogResult = DialogResult.OK;
                okButton.Location = new Point(408, 229);
                okButton.Size = new Size(85, 32);

                cancelButton.Text = "Cancel";
                cancelButton.DialogResult = DialogResult.Cancel;
                cancelButton.Location = new Point(503, 229);
                cancelButton.Size = new Size(85, 32);

                dialog.Controls.Add(modeLabel);
                dialog.Controls.Add(modeBox);
                dialog.Controls.Add(exposureBox);
                dialog.Controls.Add(settleLabel);
                dialog.Controls.Add(settleBox);
                dialog.Controls.Add(explanation);
                dialog.Controls.Add(okButton);
                dialog.Controls.Add(cancelButton);
                dialog.AcceptButton = okButton;
                dialog.CancelButton = cancelButton;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    selectedCameraMode = modeBox.SelectedItem as CameraModeChoice;
                    stageSettleMilliseconds = Decimal.ToInt32(settleBox.Value);
                    int cameraIndex = comboBoxCamera == null ? -1 : comboBoxCamera.SelectedIndex;
                    selectedCameraModeMoniker = videoDevices != null && cameraIndex >= 0 && cameraIndex < videoDevices.Count
                        ? videoDevices[cameraIndex].MonikerString
                        : null;
                    lockExposureForRecording = exposureBox.Checked;
                    UpdateCameraSettingsButton();
                    ComboBoxCamera_SelectedIndexChanged(comboBoxCamera, EventArgs.Empty);
                    SettingsValueChanged(buttonCameraAcquisitionSettings, EventArgs.Empty);
                }
            }
        }

        private VideoCapabilities GetSelectedVideoCapability(VideoCapabilities[] capabilities)
        {
            if (capabilities == null || capabilities.Length == 0) return null;
            if (selectedCameraMode != null)
            {
                VideoCapabilities exact = capabilities.FirstOrDefault(selectedCameraMode.Matches);
                if (exact != null) return exact;
            }
            return PickHalfResolution(capabilities);
        }

        private async Task<VideoRecordingResult> RecordScientificVideoAsync(
            string fileName,
            int seconds,
            int selectedCamera,
            CancellationToken cancellationToken,
            bool deferAssembly = false)
        {
            if (videoDevices == null || selectedCamera < 0 || selectedCamera >= videoDevices.Count)
                throw new InvalidOperationException("No well camera is selected.");
            if (selectedCameraMode == null)
                throw new InvalidOperationException("No camera recording mode is selected.");

            return await ScientificVideoRecorder.RecordAsync(
                videoDevices[selectedCamera].MonikerString,
                selectedCameraMode,
                fileName,
                seconds,
                lockExposureForRecording,
                cancellationToken,
                deferAssembly);
        }

        private void BeginAcquisitionTiming(string folder)
        {
            EndAcquisitionTiming();
            runTimingClock = Stopwatch.StartNew();
            using (var writer = new StreamWriter(Path.Combine(folder, "acquisition_timing.csv"), false))
            {
                writer.WriteLine("well,video_file,recording_start_elapsed_ms,video_frame_index,source_frame_index,utc_timestamp,recording_elapsed_ms,interval_ms,estimated_missing_before,acquisition_elapsed_ms,actual_fps");
            }
        }

        private void EndAcquisitionTiming()
        {
            if (runTimingClock != null) runTimingClock.Stop();
            runTimingClock = null;
        }

        private static void AppendRecordingTimingToAcquisitionCsv(
            string runFolder,
            string wellName,
            string videoFileName,
            double recordingStartElapsedMs,
            VideoRecordingResult result)
        {
            if (result == null || result.FrameTimings == null || result.FrameTimings.Count == 0) return;

            string combinedPath = Path.Combine(runFolder, "acquisition_timing.csv");
            using (var writer = new StreamWriter(combinedPath, true))
            {
                foreach (VideoFrameTiming frame in result.FrameTimings)
                {
                    writer.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{0},{1},{2:F3},{3},{4},{5},{6},{7},{8},{9:F3},{10:F6}",
                        CsvCell(wellName),
                        CsvCell(videoFileName),
                        recordingStartElapsedMs,
                        frame.VideoFrameIndex,
                        frame.SourceFrameIndex,
                        frame.UtcTimestamp.ToString("O", CultureInfo.InvariantCulture),
                        frame.ElapsedMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                        frame.IntervalMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                        frame.EstimatedMissingBefore,
                        recordingStartElapsedMs + frame.ElapsedMilliseconds,
                        result.ActualFps));
                }
            }
        }

        private static void AppendStimulationRestartMetadata(
            string runFolder,
            DateTime restartStartedUtc,
            DateTime restartCompletedUtc,
            double restartCompletedElapsedMs)
        {
            string path = Path.Combine(runFolder, "imaging_parameters.txt");
            using (var writer = new StreamWriter(path, true))
            {
                writer.WriteLine("stimulation_restart_started_utc=" + restartStartedUtc.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteLine("stimulation_restart_completed_utc=" + restartCompletedUtc.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteLine("stimulation_restart_completed_elapsed_ms=" + restartCompletedElapsedMs.ToString("F3", CultureInfo.InvariantCulture));
            }
        }

        private static string CsvCell(string value)
        {
            value = value ?? string.Empty;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static string UiText(TextBox box)
        {
            return box == null ? string.Empty : box.Text.Trim();
        }

        private void WriteImagingParameters(
            string folder,
            int recordingDurationSeconds,
            IEnumerable<string> acquisitionOrder)
        {
            using (var metadata = new StreamWriter(Path.Combine(folder, "imaging_parameters.txt"), false))
            {
                metadata.WriteLine("software=XYImagerWinForms");
                metadata.WriteLine("software_version=" + Assembly.GetExecutingAssembly().GetName().Version);
                metadata.WriteLine("created_utc=" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                metadata.WriteLine("camera=" + (comboBoxCamera == null ? string.Empty : comboBoxCamera.Text));
                metadata.WriteLine("camera_mode=" + (selectedCameraMode == null ? string.Empty : selectedCameraMode.ToString()));
                metadata.WriteLine("exposure_lock_requested=" + lockExposureForRecording);
                metadata.WriteLine("snapshot_mode=" + (checkBoxSnapshot != null && checkBoxSnapshot.Checked));
                metadata.WriteLine("recording_duration_seconds=" + recordingDurationSeconds.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine("repeat_mode=" + (checkBoxRepeat != null && checkBoxRepeat.Checked));
                metadata.WriteLine("repeat_interval_hours=" + UiText(textBoxFrequency));
                metadata.WriteLine("single_plate_mode=" + IsSinglePlateMode());
                metadata.WriteLine("synchronize_shaker_with_imaging=" + IsSynchronizeWithImagingEnabled());
                metadata.WriteLine("stage_settle_ms=" + stageSettleMilliseconds.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine("shaker_steps=" + GetShakerAmplitudeSteps().ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine("shaker_feed=" + GetShakerFeed().ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine("shaker_pause_ms=" + GetShakerPauseMs().ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine("grbl_z_steps_per_mm=250");
                metadata.WriteLine("plate_offset_x_mm=" + string.Join(",", plateOffsetX.Select(v => v.ToString(CultureInfo.InvariantCulture))));
                metadata.WriteLine("plate_offset_y_mm=" + string.Join(",", plateOffsetY.Select(v => v.ToString(CultureInfo.InvariantCulture))));
                metadata.WriteLine("acquisition_order=" + string.Join(",", acquisitionOrder));
                metadata.WriteLine("stimulation_state_policy=restart_all_channels_from_current_ui_settings_before_each_acquisition_round");
            }
        }

        private static void AppendRecordingParameters(
            string folder,
            string wellName,
            string videoFileName,
            VideoRecordingResult result,
            string error)
        {
            string prefix = "recording_" + wellName.Replace('-', '_') + "_";
            using (var metadata = new StreamWriter(Path.Combine(folder, "imaging_parameters.txt"), true))
            {
                metadata.WriteLine(prefix + "video_file=" + videoFileName);
                metadata.WriteLine(prefix + "status=" + (result == null || !result.Success ? "failed" : "success"));
                if (result == null)
                {
                    metadata.WriteLine(prefix + "error=" + SanitizeLogValue(error));
                    return;
                }

                if (!result.Success)
                    metadata.WriteLine(prefix + "error=" + SanitizeLogValue(error ?? result.ErrorMessage));

                metadata.WriteLine(prefix + "actual_recorded_fps=" + result.ActualFps.ToString("F6", CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "encoded_video_fps=" +
                    result.EncodedFpsNumerator.ToString(CultureInfo.InvariantCulture) + "/" +
                    result.EncodedFpsDenominator.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "actual_capture_span_seconds=" + result.ActualCaptureSpanSeconds.ToString("F6", CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "camera_delivered_frames=" + result.DeliveredFrames.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "video_written_frames=" + result.WrittenFrames.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "estimated_camera_missing_frames=" + result.EstimatedCameraDrops.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "software_queue_overflow_drops=" + result.QueueOverflowDrops.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "software_frame_copy_failures=" + result.FrameCopyFailures.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "peak_ram_buffered_frames=" + result.PeakBufferedFrames.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "video_file_size_bytes=" + result.VideoFileSizeBytes.ToString(CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "actual_data_rate_bits_per_second=" + result.ActualDataRateBitsPerSecond.ToString("F3", CultureInfo.InvariantCulture));
                metadata.WriteLine(prefix + "exposure_lock_requested=" + result.ExposureLockRequested);
                metadata.WriteLine(prefix + "exposure_locked_manual=" + result.ExposureLocked);
                metadata.WriteLine(prefix + "exposure_value=" + result.ExposureValue.ToString(CultureInfo.InvariantCulture));
            }
        }

    }
}
