using System;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Linq;
using System.Drawing.Imaging;
using System.Globalization;
using AForge.Video;
using AForge.Video.DirectShow;

namespace XYImagerWinForms
{
    public partial class Form1 : Form
    {
        // ===== Serial for XY stage (GRBL) =====
        SerialPort serialPort;

        // Serial for stimulation controller (Plates 1–3, Rows A & B)
        SerialPort stimSerialPort;

        // One shared lock so XY stage + shaker can't interleave GRBL commands
        private readonly SemaphoreSlim grblLock = new SemaphoreSlim(1, 1);

        // Serialize stimulation writes so commands for channels A through F cannot interleave.
        private readonly object stimWriteLock = new object();
        private string lastStimWriteError = string.Empty;

        // ===== Main camera / video =====
        FilterInfoCollection videoDevices;
        VideoCaptureDevice videoSource;
        Bitmap latestFrame;
        private readonly object frameLock = new object();

        // ===== Incubator camera (live-only) =====
        VideoCaptureDevice videoSource2;
        private DateTime _lastIncubatorUi = DateTime.MinValue;
        private DateTime _lastMainCameraUi = DateTime.MinValue;
        private long mainFrameSequence = 0;
        private bool refreshingCameras = false;

        // ===== Well plate setup =====
        string[] rowLabels = { "A", "B", "C" };
        string[] colLabels = { "1", "2", "3", "4" };
        double[] rowY = { 0, 67, 134 };
        double[] colX = { 0, 33, 66, 99 };

        // Plate offsets (mm) for 3 plates: P1, P2, P3
        double[] plateOffsetX = { 0.0, 256.0, 512.0 };
        double[] plateOffsetY = { 0.0, 0.0, 0.0 };

        // ===== File/folder =====
        string saveFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "XYImager recordings") + Path.DirectorySeparatorChar;
        string runSubfolder = "";

        // ===== Acquisition/repeat management =====
        private CancellationTokenSource repeatCts = null;
        private CancellationTokenSource acquisitionCts = null;
        private readonly SemaphoreSlim acquisitionGate = new SemaphoreSlim(1, 1);
        private Task activeAcquisitionTask = null;
        private CancellationTokenSource manualStageCts = null;
        private Task activeManualStageTask = null;
        private bool shutdownStarted = false;
        private bool shutdownComplete = false;

        // Jog clicks are queued so rapid X/Y clicks are executed in order instead
        // of being rejected while the previous GRBL move is still in progress.
        private sealed class JogRequest
        {
            public string Axis;
            public double Distance;
        }
        private readonly Queue<JogRequest> jogQueue = new Queue<JogRequest>();
        private readonly object jogQueueLock = new object();
        private bool jogQueuePumpActive = false;

        private enum AcquisitionState
        {
            Idle,
            Preparing,
            Acquiring,
            RepeatWaiting,
            ManualStage,
            Stopping,
            ShuttingDown
        }
        private int acquisitionStateCode = (int)AcquisitionState.Idle;
        private AcquisitionState CurrentAcquisitionState =>
            (AcquisitionState)Volatile.Read(ref acquisitionStateCode);
        private void SetAcquisitionState(AcquisitionState state) =>
            Interlocked.Exchange(ref acquisitionStateCode, (int)state);

        // ===== Local blink indicators for stim (3 plates x 2 rows) =====
        private CancellationTokenSource stimP1ACts = null;
        private CancellationTokenSource stimP1BCts = null;
        private CancellationTokenSource stimP2ACts = null;
        private CancellationTokenSource stimP2BCts = null;
        private CancellationTokenSource stimP3ACts = null;
        private CancellationTokenSource stimP3BCts = null;

        // ===== PC-side pulse-train scheduling CTS (only used when PulseTrain checkbox is enabled) =====
        private CancellationTokenSource stimSchedP1ACts = null;
        private CancellationTokenSource stimSchedP1BCts = null;
        private CancellationTokenSource stimSchedP2ACts = null;
        private CancellationTokenSource stimSchedP2BCts = null;
        private CancellationTokenSource stimSchedP3ACts = null;
        private CancellationTokenSource stimSchedP3BCts = null;

        // ==========================================================
        // ====================== SHAKER (Z) ========================
        // ==========================================================
        private CancellationTokenSource shakerRunCts = null;
        private Task shakerTask = null;
        private volatile bool shakerOwnsController = false;

        // User ON/OFF state
        private volatile bool shakerUserEnabled = false;

        // For "resume only if it was ON before the run"
        private volatile bool shakerWasOnBeforeRun = false;

        // Smoothness: segments per half-stroke (more = smoother)
        private const int ShakerSegmentsPerHalfStroke = 20;

        // ======= IMPORTANT: GRBL Z calibration =======
        // You measured: $102 = 250.000 steps/mm (Z axis)
        private const double GRBL_Z_STEPS_PER_MM = 250.0;
        private static double StepsToMm(double steps) => steps / GRBL_Z_STEPS_PER_MM;

        public Form1()
        {
            InitializeComponent();
            ApplyApplicationIcon();
            this.FormClosing += Form1_FormClosing;

            Application.ThreadException += (s, ex) =>
            {
                try { SaveSettingsImmediately(); } catch { }
                try { EmergencyStopHardwareBestEffort(); } catch { }
                try { toolStripStatusLabel1.Text = "UI error caught."; } catch { }
                MessageBox.Show("A UI error occurred:\n\n" + ex.Exception.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
            {
                try { FlushCachedSettingsToDisk(); } catch { }
                try { EmergencyStopHardwareBestEffort(); } catch { }
                var msg = (ex.ExceptionObject as Exception)?.Message ?? ex.ExceptionObject?.ToString() ?? "Unknown";
                try { toolStripStatusLabel1.Text = "Background error caught."; } catch { }
                MessageBox.Show("A background error occurred:\n\n" + msg, "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
        }

        // Keep the taskbar/EXE icon and the form title-bar icon visibly consistent.
        private void ApplyApplicationIcon()
        {
            try
            {
                string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Stimulatrix logo.ico");
                if (File.Exists(iconPath)) Icon = new Icon(iconPath);
            }
            catch
            {
                // The compiled EXE still carries the application icon if the optional
                // copied icon file is unavailable.
            }
        }

        private async void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (shutdownComplete) return;
            e.Cancel = true;
            if (shutdownStarted) return;

            shutdownStarted = true;
            SetAcquisitionState(AcquisitionState.ShuttingDown);
            SaveSettingsImmediately();
            Enabled = false;
            try { toolStripStatusLabel1.Text = "Stopping acquisition and hardware safely..."; } catch { }

            try { await ShutdownHardwareAsync(); }
            finally
            {
                shutdownComplete = true;
                BeginInvoke(new Action(Close));
            }
        }

        private async Task ShutdownHardwareAsync()
        {
            try { acquisitionCts?.Cancel(); } catch { }
            try { repeatCts?.Cancel(); } catch { }
            try { manualStageCts?.Cancel(); } catch { }
            try { shakerRunCts?.Cancel(); } catch { }
            lock (jogQueueLock)
            {
                jogQueue.Clear();
                jogQueuePumpActive = false;
            }
            shakerUserEnabled = false;

            // Stop stimulation immediately using the existing command strings/protocol.
            try { StopAllStimulation(setIndicatorsGray: true); } catch { }
            TryFeedHoldGrbl();

            try { if (activeAcquisitionTask != null) await activeAcquisitionTask; }
            catch (OperationCanceledException) { }
            catch { }
            try { if (activeManualStageTask != null) await activeManualStageTask; }
            catch (OperationCanceledException) { }
            catch { }
            try { await StopShakerTaskOnlyAsync(); } catch { }

            // Repeat after awaits so a command already in flight cannot leave a channel on.
            try { StopAllStimulation(setIndicatorsGray: true); } catch { }
            try { EndAcquisitionTiming(); } catch { }

            try { StopVideoDeviceSafe(videoSource, VideoSource_NewFrame); videoSource = null; } catch { }
            try { StopVideoDeviceSafe(videoSource2, VideoSource2_NewFrame); videoSource2 = null; } catch { }
            lock (frameLock)
            {
                try { latestFrame?.Dispose(); } catch { }
                latestFrame = null;
            }

            try
            {
                if (serialPort != null)
                {
                    if (serialPort.IsOpen) serialPort.Close();
                    serialPort.Dispose();
                    serialPort = null;
                }
            }
            catch { }

            try
            {
                if (stimSerialPort != null)
                {
                    if (stimSerialPort.IsOpen) stimSerialPort.Close();
                    stimSerialPort.Dispose();
                    stimSerialPort = null;
                }
            }
            catch { }
        }

        private void EmergencyStopHardwareBestEffort()
        {
            try { acquisitionCts?.Cancel(); } catch { }
            try { repeatCts?.Cancel(); } catch { }
            try { manualStageCts?.Cancel(); } catch { }
            try { shakerRunCts?.Cancel(); } catch { }
            TryFeedHoldGrbl();
            try { StopAllStimulation(setIndicatorsGray: false); } catch { }
        }

        private void Form1_Load(object sender, EventArgs e)
        {
            this.WindowState = FormWindowState.Normal;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Size = new Size(1730, 850);

            if (pictureBoxIncubator != null) pictureBoxIncubator.SizeMode = PictureBoxSizeMode.Zoom;

            InitializeScientificCameraControls();
            RefreshAllPorts();
            RefreshCameras();
            textBoxSaveFolder.Text = saveFolder;

            textBoxDuration.Text = "10";
            textBoxJog.Text = "1";
            textBoxFrequency.Text = "8";
            if (checkBoxSnapshot != null) checkBoxSnapshot.Checked = false;
            if (checkBoxRepeat != null) checkBoxRepeat.Checked = false;
            buttonStop.Enabled = false;
            buttonCancelRepeat.Enabled = false;

            // ===== Default stimulation values =====
            textBoxFreqP1A.Text = textBoxFreqP1B.Text = "1";
            textBoxDurP1A.Text = textBoxDurP1B.Text = "0.1";
            textBoxIntP1A.Text = textBoxIntP1B.Text = "1";
            textBoxPulseP1A.Text = textBoxPulseP1B.Text = "2";

            textBoxFreqP2A.Text = textBoxFreqP2B.Text = "1";
            textBoxDurP2A.Text = textBoxDurP2B.Text = "0.1";
            textBoxIntP2A.Text = textBoxIntP2B.Text = "1";
            textBoxPulseP2A.Text = textBoxPulseP2B.Text = "2";

            textBoxFreqP3A.Text = textBoxFreqP3B.Text = "1";
            textBoxDurP3A.Text = textBoxDurP3B.Text = "0.1";
            textBoxIntP3A.Text = textBoxIntP3B.Text = "1";
            textBoxPulseP3A.Text = textBoxPulseP3B.Text = "2";

            // ===== Pulse-train UI defaults =====
            SetPulseTrainDefaultsIfPresent();

            // Indicators: default Gray until stimulation starts
            SafeSetIndicator(panelStimP1AIndicator, IndicatorColor.IdleGray);
            SafeSetIndicator(panelStimP1BIndicator, IndicatorColor.IdleGray);
            SafeSetIndicator(panelStimP2AIndicator, IndicatorColor.IdleGray);
            SafeSetIndicator(panelStimP2BIndicator, IndicatorColor.IdleGray);
            SafeSetIndicator(panelStimP3AIndicator, IndicatorColor.IdleGray);
            SafeSetIndicator(panelStimP3BIndicator, IndicatorColor.IdleGray);

            comboBoxCamera.SelectedIndexChanged += ComboBoxCamera_SelectedIndexChanged;
            if (comboBoxCamera.Items.Count > 0)
                ComboBoxCamera_SelectedIndexChanged(comboBoxCamera, EventArgs.Empty);

            if (comboBoxCamera2 != null)
            {
                comboBoxCamera2.SelectedIndexChanged += ComboBoxCamera2_SelectedIndexChanged;
                if (comboBoxCamera2.Items.Count > 0)
                    ComboBoxCamera2_SelectedIndexChanged(comboBoxCamera2, EventArgs.Empty);
            }

            WireWellButtons();
            InitializePlateSelectionControls();

            if (buttonSpecificWell != null)
            {
                buttonSpecificWell.Click -= buttonSpecificWell_Click;
                buttonSpecificWell.Click += buttonSpecificWell_Click;
            }

            WireShakerControlsByName();

            // Default state: SynchronizeWithImagingSequence = TRUE
            var cbSync = FindControlRecursive<CheckBox>("SynchronizeWithImagingSequence");
            if (cbSync != null) cbSync.Checked = true;

            InitializeSettingsPersistenceAndRestore();
        }

        // ==========================================================
        // =================== SHAKER UI WIRING =====================
        // ==========================================================
        private T FindControlRecursive<T>(string name) where T : Control
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var found = this.Controls.Find(name, true);
            if (found != null && found.Length > 0)
                return found[0] as T;
            return null;
        }

        private void WireShakerControlsByName()
        {
            var btnOn = FindControlRecursive<Button>("buttonShakerOn");
            var btnOff = FindControlRecursive<Button>("buttonShakerOff");
            var btnZero = FindControlRecursive<Button>("buttonShakerZero");
            var btnJogP = FindControlRecursive<Button>("buttonShakerJogPlus");
            var btnJogM = FindControlRecursive<Button>("buttonShakerJogMinus");

            if (btnOn != null) { btnOn.Click -= buttonShakerOn_Click; btnOn.Click += buttonShakerOn_Click; }
            if (btnOff != null) { btnOff.Click -= buttonShakerOff_Click; btnOff.Click += buttonShakerOff_Click; }
            if (btnZero != null) { btnZero.Click -= buttonShakerZero_Click; btnZero.Click += buttonShakerZero_Click; }
            if (btnJogP != null) { btnJogP.Click -= buttonShakerJogPlus_Click; btnJogP.Click += buttonShakerJogPlus_Click; }
            if (btnJogM != null) { btnJogM.Click -= buttonShakerJogMinus_Click; btnJogM.Click += buttonShakerJogMinus_Click; }

            // Defaults (displayed if blank):
            var tbFeed = FindControlRecursive<TextBox>("textBoxShakerFeedRate");
            if (tbFeed != null && string.IsNullOrWhiteSpace(tbFeed.Text)) tbFeed.Text = "500";

            var tbStep = FindControlRecursive<TextBox>("textBoxShakerStepSize");
            if (tbStep != null && string.IsNullOrWhiteSpace(tbStep.Text)) tbStep.Text = "750";

            // pause between direction reversals (ms)
            var tbPause = FindControlRecursive<TextBox>("textBoxPauseShaker");
            if (tbPause != null && string.IsNullOrWhiteSpace(tbPause.Text)) tbPause.Text = "100";
        }

        private bool IsSynchronizeWithImagingEnabled()
        {
            var cb = FindControlRecursive<CheckBox>("SynchronizeWithImagingSequence");
            return cb != null && cb.Checked;
        }

        private int GetShakerFeed()
        {
            int f = 500;
            var tb = FindControlRecursive<TextBox>("textBoxShakerFeedRate");
            try
            {
                if (tb != null && int.TryParse(tb.Text.Trim(), out int tmp) && tmp > 0)
                    f = tmp;
            }
            catch { }
            return f;
        }

        // The textbox value is in ACTUAL STEPPER STEPS (not degrees).
        private double GetShakerAmplitudeSteps()
        {
            double steps = 20.0;
            var tb = FindControlRecursive<TextBox>("textBoxShakerStepSize");
            try
            {
                if (tb != null && double.TryParse(tb.Text.Trim(), out double tmp) && tmp > 0)
                    steps = tmp;
            }
            catch { }
            return steps;
        }

        // pause between back/forth (ms)
        private int GetShakerPauseMs()
        {
            int ms = 1000;
            var tb = FindControlRecursive<TextBox>("textBoxPauseShaker");
            try
            {
                if (tb != null && int.TryParse(tb.Text.Trim(), out int tmp) && tmp >= 0)
                    ms = tmp;
            }
            catch { }
            if (ms < 0) ms = 0;
            if (ms > 600000) ms = 600000; // 10 minutes
            return ms;
        }

        // ==========================================================
        // =================== GRBL SAFE SEND =======================
        // ==========================================================
        // Caller must hold grblLock. Keeping this core lock-free lets a complete
        // G90/G91 modal transaction remain indivisible.
        private async Task<bool> SendGrblLineAndWaitOkCoreAsync(string line, int timeoutMs, CancellationToken ct)
        {
            if (serialPort == null || !serialPort.IsOpen) return false;
            ct.ThrowIfCancellationRequested();
            serialPort.WriteLine(line);

            return await Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    ct.ThrowIfCancellationRequested();
                    string resp = null;
                    try { resp = serialPort.ReadLine(); }
                    catch (TimeoutException) { continue; }
                    catch { return false; }

                    if (resp == null) continue;
                    string r = resp.Trim().ToLowerInvariant();
                    if (r == "ok") return true;
                    if (r.StartsWith("error")) return false;
                }
                return false;
            }, ct);
        }

        private async Task<bool> SendGrblLineAndWaitOkAsync(string line, int timeoutMs, CancellationToken ct)
        {
            if (serialPort == null || !serialPort.IsOpen) return false;
            await grblLock.WaitAsync(ct);
            try { return await SendGrblLineAndWaitOkCoreAsync(line, timeoutMs, ct); }
            finally { grblLock.Release(); }
        }

        // Caller must hold grblLock.
        private async Task<bool> WaitForGrblIdleCoreAsync(int timeoutMs, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                serialPort.DiscardInBuffer();
                serialPort.WriteLine("?");

                await Task.Delay(120, ct);

                try
                {
                    string line = await Task.Run(() => serialPort.ReadLine(), ct);
                    if (!string.IsNullOrWhiteSpace(line) && line.ToLowerInvariant().Contains("idle"))
                        return true;
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        private void TryFeedHoldGrbl()
        {
            try
            {
                if (serialPort != null && serialPort.IsOpen)
                    serialPort.Write("!"); // GRBL real-time feed hold; deliberately has no line ending.
            }
            catch { }
        }

        // ==========================================================
        // ============== SHAKER: SMOOTH OSCILLATION =================
        // ==========================================================
        private async Task StopShakerTaskOnlyAsync()
        {
            var cts = shakerRunCts;
            var t = shakerTask;
            try { cts?.Cancel(); } catch { }

            if (t != null)
            {
                try { await t; }
                catch (OperationCanceledException) { }
                catch { }
            }

            if (ReferenceEquals(shakerTask, t)) shakerTask = null;
            if (ReferenceEquals(shakerRunCts, cts)) shakerRunCts = null;
            try { cts?.Dispose(); } catch { }
        }

        private async Task PauseShakerForImagingAsync(CancellationToken cancellationToken)
        {
            await StopShakerAndReturnZeroAsync(cancellationToken);
        }

        private double SpeedFactorSin(double t01, double minFactor)
        {
            double s = Math.Sin(Math.PI * t01); // 0->1->0
            return minFactor + (1.0 - minFactor) * s;
        }

        // totalZmm is in mm (GRBL units), relative move
        private async Task<bool> SendSmoothRelativeMoveZAsync(double totalZmm, int baseFeed, CancellationToken ct)
        {
            int seg = Math.Max(6, ShakerSegmentsPerHalfStroke);
            double dz = totalZmm / seg;
            double minFactor = 0.30;

            await grblLock.WaitAsync(ct);
            bool relativeModeEntered = false;
            try
            {
                if (!await SendGrblLineAndWaitOkCoreAsync("G91", 2000, ct)) return false;
                relativeModeEntered = true;

                for (int i = 0; i < seg; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    double t01 = (i + 0.5) / seg;
                    double factor = SpeedFactorSin(t01, minFactor);
                    int f = Math.Max(1, (int)Math.Round(baseFeed * factor));
                    string command = string.Format(CultureInfo.InvariantCulture, "G1 Z{0:F4} F{1}", dz, f);
                    if (!await SendGrblLineAndWaitOkCoreAsync(command, 4000, ct)) return false;
                }

                if (!await SendGrblLineAndWaitOkCoreAsync("G90", 2000, ct)) return false;
                relativeModeEntered = false;

                // "ok" only means the move entered the planner. Wait for physical idle.
                return await WaitForGrblIdleCoreAsync(30000, ct);
            }
            finally
            {
                if (relativeModeEntered)
                {
                    try { serialPort?.WriteLine("G90"); } catch { }
                }
                grblLock.Release();
            }
        }

        private async Task StartShakerOscillationAsync()
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            if (!shakerUserEnabled)
            {
                toolStripStatusLabel1.Text = "Shaker is OFF (user disabled).";
                return;
            }

            bool synchronizeWithImaging = IsSynchronizeWithImagingEnabled();
            if (CurrentAcquisitionState == AcquisitionState.Acquiring && synchronizeWithImaging)
            {
                toolStripStatusLabel1.Text = "Imaging running: shaker stays stopped.";
                return;
            }

            await StopShakerTaskOnlyAsync();
            shakerRunCts = new CancellationTokenSource();
            var ct = shakerRunCts.Token;

            // Snapshot controls on the UI thread. The background loop never touches controls.
            int feed = Math.Max(1, GetShakerFeed());
            int pauseMs = GetShakerPauseMs();
            double amplitudeSteps = GetShakerAmplitudeSteps();
            double amplitudeMm = StepsToMm(amplitudeSteps);

            toolStripStatusLabel1.Text = $"Shaker ON (target ±{amplitudeSteps} steps ≈ ±{amplitudeMm:F4} mm).";
            shakerOwnsController = true;
            shakerTask = RunShakerLoopAsync(feed, pauseMs, amplitudeMm, synchronizeWithImaging, ct);
        }

        private async Task RunShakerLoopAsync(int feed, int pauseMs, double amplitudeMm,
            bool synchronizeWithImaging, CancellationToken ct)
        {
            double currentZmm = 0.0;
            bool targetPositive = true;

            try
            {
                await grblLock.WaitAsync(ct);
                try
                {
                    if (!await SendGrblLineAndWaitOkCoreAsync("G90", 2000, ct)) return;
                    if (!await SendGrblLineAndWaitOkCoreAsync("G92 Z0", 2000, ct)) return;
                }
                finally { grblLock.Release(); }

                while (!ct.IsCancellationRequested && shakerUserEnabled &&
                       !(CurrentAcquisitionState == AcquisitionState.Acquiring && synchronizeWithImaging))
                {
                    double targetZmm = targetPositive ? +amplitudeMm : -amplitudeMm;
                    if (!await SendSmoothRelativeMoveZAsync(targetZmm - currentZmm, feed, ct)) break;
                    currentZmm = targetZmm;

                    if (pauseMs > 0) await Task.Delay(pauseMs, ct);
                    targetPositive = !targetPositive;
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                shakerOwnsController = false;
                try { await SendGrblLineAndWaitOkAsync("G90", 2000, CancellationToken.None); } catch { }
            }
        }

        private async Task StopShakerAndReturnZeroAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            await StopShakerTaskOnlyAsync();

            if (serialPort == null || !serialPort.IsOpen) return;

            int feed = Math.Max(1, GetShakerFeed());

            using (var timeoutCts = new CancellationTokenSource(12000))
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
            {
                try
                {
                    await grblLock.WaitAsync(cts.Token);
                    try
                    {
                        await SendGrblLineAndWaitOkCoreAsync("G90", 2000, cts.Token);
                        await SendGrblLineAndWaitOkCoreAsync($"G1 Z0 F{feed}", 8000, cts.Token);
                        await WaitForGrblIdleCoreAsync(8000, cts.Token);
                    }
                    finally { grblLock.Release(); }
                }
                catch (OperationCanceledException)
                {
                    TryFeedHoldGrbl();
                    throw;
                }
            }

            toolStripStatusLabel1.Text = "Shaker stopped and at Zero.";
        }

        // =================== SHAKER BUTTONS =======================
        private async void buttonShakerOn_Click(object sender, EventArgs e)
        {
            AcquisitionState state = CurrentAcquisitionState;
            if (state != AcquisitionState.Idle && state != AcquisitionState.RepeatWaiting)
            {
                toolStripStatusLabel1.Text = "Shaker start is blocked during an acquisition or a stage operation.";
                return;
            }
            shakerUserEnabled = true;
            await StartShakerOscillationAsync();
        }

        private async void buttonShakerOff_Click(object sender, EventArgs e)
        {
            shakerUserEnabled = false;
            await StopShakerAndReturnZeroAsync();
        }

        private async void buttonShakerZero_Click(object sender, EventArgs e)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            await StopShakerTaskOnlyAsync();

            await RunManualStageOperationAsync(async ct =>
            {
                if (await SendGrblLineAndWaitOkAsync("G92 Z0", 2000, ct))
                    toolStripStatusLabel1.Text = "Shaker Z zero set (G92 Z0).";
            });
        }

        private async void buttonShakerJogPlus_Click(object sender, EventArgs e)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            await StopShakerTaskOnlyAsync();

            double steps = GetShakerAmplitudeSteps();
            double dzMm = StepsToMm(steps);
            int feed = Math.Max(1, GetShakerFeed());

            await RunManualStageOperationAsync(async ct =>
            {
                await JogShakerZAsync(dzMm, feed, ct);
            });
        }

        private async void buttonShakerJogMinus_Click(object sender, EventArgs e)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            await StopShakerTaskOnlyAsync();

            double steps = GetShakerAmplitudeSteps();
            double dzMm = -StepsToMm(steps);
            int feed = Math.Max(1, GetShakerFeed());

            await RunManualStageOperationAsync(async ct =>
            {
                await JogShakerZAsync(dzMm, feed, ct);
            });
        }

        private async Task JogShakerZAsync(double dzMm, int feed, CancellationToken ct)
        {
            await grblLock.WaitAsync(ct);
            bool relativeModeEntered = false;
            try
            {
                if (!await SendGrblLineAndWaitOkCoreAsync("G91", 2000, ct)) return;
                relativeModeEntered = true;
                string command = string.Format(CultureInfo.InvariantCulture, "G1 Z{0:F4} F{1}", dzMm, feed);
                if (!await SendGrblLineAndWaitOkCoreAsync(command, 6000, ct)) return;
                if (!await SendGrblLineAndWaitOkCoreAsync("G90", 2000, ct)) return;
                relativeModeEntered = false;
                await WaitForGrblIdleCoreAsync(8000, ct);
            }
            catch (OperationCanceledException)
            {
                TryFeedHoldGrbl();
                throw;
            }
            finally
            {
                if (relativeModeEntered)
                {
                    try { serialPort?.WriteLine("G90"); } catch { }
                }
                grblLock.Release();
            }
        }

        // ======= STABILITY + CAMERA RES HELPERS =======
        private void SafeSwapPictureBoxImage(PictureBox pb, Bitmap newBmp)
        {
            if (pb == null || pb.IsDisposed || newBmp == null) return;
            if (newBmp.Width <= 0 || newBmp.Height <= 0) { try { newBmp.Dispose(); } catch { } return; }
            if (!pb.IsHandleCreated) { try { newBmp.Dispose(); } catch { } return; }

            pb.BeginInvoke(new Action(() =>
            {
                if (pb.IsDisposed) { try { newBmp.Dispose(); } catch { } return; }
                try
                {
                    var old = pb.Image as Image;
                    pb.Image = newBmp;
                    if (old != null) { try { old.Dispose(); } catch { } }
                }
                catch { try { newBmp.Dispose(); } catch { } }
            }));
        }

        private static Bitmap To24bpp(Bitmap src)
        {
            var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
                g.DrawImageUnscaled(src, 0, 0);
            return bmp;
        }

        private static Bitmap Resize24bpp(Bitmap src, int w, int h)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(src, new Rectangle(0, 0, w, h));
            }
            return bmp;
        }

        private VideoCapabilities PickHalfResolution(VideoCapabilities[] caps)
        {
            if (caps == null || caps.Length == 0) return null;

            var maxCap = caps.OrderByDescending(c => c.FrameSize.Width * c.FrameSize.Height).First();
            double maxArea = maxCap.FrameSize.Width * maxCap.FrameSize.Height;
            double targetArea = maxArea / 2.0;

            var best = caps
                .OrderBy(c =>
                {
                    double area = c.FrameSize.Width * c.FrameSize.Height;
                    return Math.Abs(area - targetArea);
                })
                .First();

            return best;
        }

        private void StopVideoDeviceSafe(VideoCaptureDevice dev, AForge.Video.NewFrameEventHandler handler = null)
        {
            if (dev == null) return;
            try { if (handler != null) dev.NewFrame -= handler; } catch { }

            try
            {
                if (dev.IsRunning)
                {
                    dev.SignalToStop();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (dev.IsRunning && sw.ElapsedMilliseconds < 3000)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                }
            }
            catch { }

            try { if (dev.IsRunning) dev.Stop(); } catch { }
        }

        // ======= UI + PORTS =======
        private void buttonRefreshPorts_Click(object sender, EventArgs e) => RefreshAllPorts();
        private void RefreshAllPorts()
        {
            RefreshSerialPorts();
            RefreshStimSerialPorts();
        }

        private void RefreshSerialPorts()
        {
            comboBoxSerial.Items.Clear();
            comboBoxSerial.Items.AddRange(SerialPort.GetPortNames());
            if (comboBoxSerial.Items.Count > 0) comboBoxSerial.SelectedIndex = 0;
        }

        private void RefreshStimSerialPorts()
        {
            comboBoxStimSerial.Items.Clear();
            comboBoxStimSerial.Items.AddRange(SerialPort.GetPortNames());
            if (comboBoxStimSerial.Items.Count > 0) comboBoxStimSerial.SelectedIndex = 0;
        }

        private void buttonRefreshCameras_Click(object sender, EventArgs e)
        {
            refreshingCameras = true;
            try { RefreshCameras(); }
            finally { refreshingCameras = false; }
            if (comboBoxCamera.Items.Count > 0)
                ComboBoxCamera_SelectedIndexChanged(comboBoxCamera, EventArgs.Empty);

            if (comboBoxCamera2 != null && comboBoxCamera2.Items.Count > 0)
                ComboBoxCamera2_SelectedIndexChanged(comboBoxCamera2, EventArgs.Empty);
        }

        private void RefreshCameras()
        {
            try
            {
                videoDevices = new FilterInfoCollection(FilterCategory.VideoInputDevice);

                comboBoxCamera.Items.Clear();
                if (videoDevices.Count == 0)
                {
                    comboBoxCamera.Items.Add("No camera found");
                    comboBoxCamera.SelectedIndex = 0;
                    toolStripStatusLabel1.Text = "No camera found!";
                }
                else
                {
                    foreach (FilterInfo device in videoDevices)
                        comboBoxCamera.Items.Add(device.Name);
                    comboBoxCamera.SelectedIndex = 0;
                    toolStripStatusLabel1.Text = "Camera(s) refreshed.";
                }

                if (comboBoxCamera2 != null)
                {
                    comboBoxCamera2.Items.Clear();
                    if (videoDevices.Count == 0)
                    {
                        comboBoxCamera2.Items.Add("No camera found");
                        comboBoxCamera2.SelectedIndex = 0;
                    }
                    else
                    {
                        foreach (FilterInfo device in videoDevices)
                            comboBoxCamera2.Items.Add(device.Name);

                        int suggested = (videoDevices.Count > 1) ? 1 : 0;
                        comboBoxCamera2.SelectedIndex = Math.Min(suggested, videoDevices.Count - 1);
                    }
                }
            }
            catch (Exception ex)
            {
                toolStripStatusLabel1.Text = $"Camera error: {ex.Message}";
                comboBoxCamera.Items.Clear();
                comboBoxCamera.Items.Add("Camera error");
                comboBoxCamera.SelectedIndex = 0;

                if (comboBoxCamera2 != null)
                {
                    comboBoxCamera2.Items.Clear();
                    comboBoxCamera2.Items.Add("Camera error");
                    comboBoxCamera2.SelectedIndex = 0;
                }
            }
        }

        private void buttonChooseFolder_Click(object sender, EventArgs e)
        {
            using (var fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Select folder to save video recordings:";
                if (!string.IsNullOrWhiteSpace(saveFolder))
                {
                    try { fbd.SelectedPath = saveFolder; } catch { }
                }
                if (fbd.ShowDialog() == DialogResult.OK)
                {
                    saveFolder = fbd.SelectedPath;
                    if (!saveFolder.EndsWith("\\")) saveFolder += "\\";
                    textBoxSaveFolder.Text = saveFolder;
                    toolStripStatusLabel1.Text = "Save folder changed.";
                }
            }
        }

        // ======= SERIAL / STAGE =======
        private void buttonConnect_Click(object sender, EventArgs e)
        {
            if (comboBoxSerial.SelectedItem == null)
            {
                toolStripStatusLabel1.Text = "No serial port selected!";
                return;
            }

            if (serialPort == null || !serialPort.IsOpen)
            {
                serialPort = new SerialPort(comboBoxSerial.Text, 115200);
                serialPort.NewLine = "\n";
                serialPort.DtrEnable = false;
                serialPort.RtsEnable = false;

                // IMPORTANT: prevents ReadLine() blocking forever
                serialPort.ReadTimeout = 250;

                try
                {
                    serialPort.Open();

                    Thread.Sleep(1500);

                    serialPort.DiscardInBuffer();
                    serialPort.Write("\r\n\r\n");
                    Thread.Sleep(200);

                    serialPort.WriteLine("$X");
                    Thread.Sleep(100);

                    serialPort.WriteLine("G90");
                    Thread.Sleep(50);

                    toolStripStatusLabel1.Text = "Connected to motor controller on " + comboBoxSerial.Text;
                }
                catch (Exception ex)
                {
                    toolStripStatusLabel1.Text = "Serial error: " + ex.Message;
                }
            }
        }

        private void buttonStimConnect_Click(object sender, EventArgs e)
        {
            if (comboBoxStimSerial.SelectedItem == null)
            {
                toolStripStatusLabel1.Text = "No stimulation port selected!";
                return;
            }
            if (stimSerialPort == null || !stimSerialPort.IsOpen)
            {
                buttonStimConnect.Enabled = false;
                try
                {
                    stimSerialPort = new SerialPort(comboBoxStimSerial.Text, 115200);
                    stimSerialPort.NewLine = "\n";
                    stimSerialPort.WriteTimeout = 500;
                    stimSerialPort.DtrEnable = false;
                    stimSerialPort.RtsEnable = false;
                    stimSerialPort.Open();
                    // Original controller protocol: opening the port is the only
                    // connection step. Commands are sent without ACK/STATUS queries.
                    SetAllStimIndicators(IndicatorColor.IdleGray);
                    toolStripStatusLabel1.Text = "Stimulation controller connected on " + comboBoxStimSerial.Text;
                }
                catch (Exception ex)
                {
                    toolStripStatusLabel1.Text = "Stimulation serial error: " + ex.Message;
                }
                finally
                {
                    buttonStimConnect.Enabled = true;
                }
            }
        }

        // ==========================================================
        // =================== STIMULATION HELPERS ===================
        // ==========================================================
        private bool StimWriteLineSafe(string lineNoNewline)
        {
            if (string.IsNullOrWhiteSpace(lineNoNewline)) return false;
            lock (stimWriteLock)
            {
                if (stimSerialPort == null || !stimSerialPort.IsOpen)
                {
                    lastStimWriteError = "serial port is not open";
                    return false;
                }
                try
                {
                    // Do not read from the controller here. The original firmware
                    // protocol is write-only and does not require acknowledgements.
                    stimSerialPort.WriteLine(lineNoNewline.Trim());
                    try { stimSerialPort.BaseStream.Flush(); } catch { }
                    return true;
                }
                catch (Exception ex)
                {
                    lastStimWriteError = ex.Message;
                    return false;
                }
            }
        }

        private void SetAllStimIndicators(IndicatorColor color)
        {
            foreach (StimChannel channel in Enum.GetValues(typeof(StimChannel)))
                SafeSetIndicator(GetStimPanel(channel), color);
        }

        private void SetStimStatusTextSafe(string text)
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => toolStripStatusLabel1.Text = text)); } catch { }
            }
            else toolStripStatusLabel1.Text = text;
        }

        // ==========================================================
        // =================== STIMULATION (UPDATED) =================
        // ==========================================================
        private enum StimChannel { P1A, P1B, P2A, P2B, P3A, P3B }

        private (CheckBox cb, TextBox width, TextBox gap) GetPulseTrainControls(StimChannel ch)
        {
            string suffix =
                (ch == StimChannel.P1A) ? "P1A" :
                (ch == StimChannel.P1B) ? "P1B" :
                (ch == StimChannel.P2A) ? "P2A" :
                (ch == StimChannel.P2B) ? "P2B" :
                (ch == StimChannel.P3A) ? "P3A" :
                "P3B";

            var cb = FindControlRecursive<CheckBox>($"checkBoxPulseTrain{suffix}");
            var w = FindControlRecursive<TextBox>($"PulseTrainWidth{suffix}");
            var g = FindControlRecursive<TextBox>($"PulseTrainGap{suffix}");
            return (cb, w, g);
        }

        private bool TryGetPulseTrainSettings(StimChannel ch, out bool enabled,
            out double widthSeconds, out double gapSeconds, out string error)
        {
            var controls = GetPulseTrainControls(ch);
            enabled = controls.cb != null && controls.cb.Checked;
            widthSeconds = 1.0;
            gapSeconds = 9.0;
            error = null;
            if (!enabled) return true;

            string widthText = controls.width?.Text?.Trim() ?? string.Empty;
            string gapText = controls.gap?.Text?.Trim() ?? string.Empty;
            if (!double.TryParse(widthText, NumberStyles.Float, CultureInfo.InvariantCulture, out widthSeconds) ||
                double.IsNaN(widthSeconds) || double.IsInfinity(widthSeconds) || widthSeconds <= 0)
            {
                error = ch + ": pulse-train width must be a positive number of seconds using '.' as decimal separator.";
                return false;
            }
            if (!double.TryParse(gapText, NumberStyles.Float, CultureInfo.InvariantCulture, out gapSeconds) ||
                double.IsNaN(gapSeconds) || double.IsInfinity(gapSeconds) || gapSeconds < 0)
            {
                error = ch + ": pulse-train gap must be zero or positive seconds using '.' as decimal separator.";
                return false;
            }
            return true;
        }

        private void SetPulseTrainDefaultsIfPresent()
        {
            foreach (var s in new[] { "P1A", "P1B", "P2A", "P2B", "P3A", "P3B" })
            {
                var cb = FindControlRecursive<CheckBox>($"checkBoxPulseTrain{s}");
                if (cb != null) cb.Checked = false;

                var w = FindControlRecursive<TextBox>($"PulseTrainWidth{s}");
                if (w != null && string.IsNullOrWhiteSpace(w.Text)) w.Text = "1";

                var g = FindControlRecursive<TextBox>($"PulseTrainGap{s}");
                if (g != null && string.IsNullOrWhiteSpace(g.Text)) g.Text = "9";
            }
        }

        private CancellationTokenSource GetStimScheduleCts(StimChannel ch)
        {
            switch (ch)
            {
                case StimChannel.P1A: return stimSchedP1ACts;
                case StimChannel.P1B: return stimSchedP1BCts;
                case StimChannel.P2A: return stimSchedP2ACts;
                case StimChannel.P2B: return stimSchedP2BCts;
                case StimChannel.P3A: return stimSchedP3ACts;
                case StimChannel.P3B: return stimSchedP3BCts;
                default: return null;
            }
        }

        private void SetStimScheduleCts(StimChannel ch, CancellationTokenSource value)
        {
            switch (ch)
            {
                case StimChannel.P1A: stimSchedP1ACts = value; break;
                case StimChannel.P1B: stimSchedP1BCts = value; break;
                case StimChannel.P2A: stimSchedP2ACts = value; break;
                case StimChannel.P2B: stimSchedP2BCts = value; break;
                case StimChannel.P3A: stimSchedP3ACts = value; break;
                case StimChannel.P3B: stimSchedP3BCts = value; break;
            }
        }

        private void CancelStimScheduleIfAny(StimChannel ch)
        {
            var c = GetStimScheduleCts(ch);
            if (c != null) { try { c.Cancel(); } catch { } }
            SetStimScheduleCts(ch, null);
        }

        private void StartStim(
            StimChannel ch,
            TextBox freqBox,
            TextBox pulseBox,
            TextBox durBox,
            TextBox intBox,
            char arduinoChannelLetter,
            string stopCommand)
        {
            if (stimSerialPort == null || !stimSerialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Stimulation port not open!";
                return;
            }

            string freq = (freqBox != null ? freqBox.Text.Trim() : "");
            string pulse = (pulseBox != null ? pulseBox.Text.Trim() : "");
            string dur = (durBox != null ? durBox.Text.Trim() : "");
            string interval = (intBox != null ? intBox.Text.Trim() : "");

            if (string.IsNullOrEmpty(freq)) freq = "1";
            if (string.IsNullOrEmpty(pulse)) pulse = "2";
            if (string.IsNullOrEmpty(dur)) dur = "0.1";
            if (string.IsNullOrEmpty(interval)) interval = "1";

            bool pulseTrainEnabled;
            double trainWidthSec, trainGapSec;
            string pulseTrainError;
            if (!TryGetPulseTrainSettings(ch, out pulseTrainEnabled, out trainWidthSec,
                out trainGapSec, out pulseTrainError))
            {
                toolStripStatusLabel1.Text = pulseTrainError;
                return;
            }

            StartStimInternal(
                ch,
                freq, pulse, dur, interval,
                arduinoChannelLetter, stopCommand,
                pulseTrainEnabled, trainWidthSec, trainGapSec,
                showStatus: true);
        }

        private async Task StartAllStimulationFromUiAsync(CancellationToken token)
        {
            if (stimSerialPort == null || !stimSerialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Stimulation port not open; proceeding with imaging only.";
                return;
            }

            // Restart each channel from its current UI settings in a fixed order.
            // A short spacing keeps the Arduino line parser reliable for channel F.
            const int commandSpacingMs = 60;
            var channels = new[]
            {
                Tuple.Create(StimChannel.P1A, textBoxFreqP1A, textBoxPulseP1A, textBoxDurP1A, textBoxIntP1A, 'A', "STOPA"),
                Tuple.Create(StimChannel.P1B, textBoxFreqP1B, textBoxPulseP1B, textBoxDurP1B, textBoxIntP1B, 'B', "STOPB"),
                Tuple.Create(StimChannel.P2A, textBoxFreqP2A, textBoxPulseP2A, textBoxDurP2A, textBoxIntP2A, 'C', "STOPC"),
                Tuple.Create(StimChannel.P2B, textBoxFreqP2B, textBoxPulseP2B, textBoxDurP2B, textBoxIntP2B, 'D', "STOPD"),
                Tuple.Create(StimChannel.P3A, textBoxFreqP3A, textBoxPulseP3A, textBoxDurP3A, textBoxIntP3A, 'E', "STOPE"),
                Tuple.Create(StimChannel.P3B, textBoxFreqP3B, textBoxPulseP3B, textBoxDurP3B, textBoxIntP3B, 'F', "STOPF")
            };

            foreach (var channel in channels)
            {
                token.ThrowIfCancellationRequested();
                StartStim(channel.Item1, channel.Item2, channel.Item3, channel.Item4,
                    channel.Item5, channel.Item6, channel.Item7);
                await Task.Delay(commandSpacingMs, token);
            }
        }

        private void StartStimInternal(
            StimChannel ch,
            string freq,
            string pulse,
            string dur,
            string interval,
            char arduinoChannelLetter,
            string stopCommand,
            bool pulseTrainEnabled,
            double trainWidthSec,
            double trainGapSec,
            bool showStatus)
        {
            if (stimSerialPort == null || !stimSerialPort.IsOpen) return;

            StimProtocolSettings protocol;
            string validationError;
            if (!StimProtocolSettings.TryCreate(freq, pulse, dur, interval, out protocol, out validationError))
            {
                if (showStatus) toolStripStatusLabel1.Text = ch + ": " + validationError;
                return;
            }

            // Stop any existing PC-side schedule on this channel before starting new
            CancelStimScheduleIfAny(ch);
            TryStopBlinkRegimen(ch);
            SafeSetIndicator(GetStimPanel(ch), IndicatorColor.IdleGray);

            if (!pulseTrainEnabled)
            {
                // Send once; Arduino handles its own cycle/interval
                string cmd = protocol.ToWireLine(arduinoChannelLetter, zeroInterval: false);
                bool sent = StimWriteLineSafe(cmd);
                if (sent)
                {
                    TryStartBlinkRegimen(ch, protocol.FrequencyText, protocol.PulseText,
                        protocol.DurationText, protocol.IntervalText, false, trainWidthSec, trainGapSec);
                    if (showStatus) toolStripStatusLabel1.Text = "Sent: " + cmd;
                }
                else
                {
                    TryStopBlinkRegimen(ch);
                    SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                    if (showStatus) toolStripStatusLabel1.Text = ch + " command failed: " + lastStimWriteError;
                }
                return;
            }

            // PC-side pulse-train scheduling (on/off bursts within cycle duration, then cycle interval)
            double cycleHr = protocol.DurationHours;
            double intervalHr = protocol.IntervalHours;

            var newCts = new CancellationTokenSource();
            SetStimScheduleCts(ch, newCts);
            var ct = newCts.Token;

            Task.Run(async () =>
            {
                bool indicatorStarted = false;
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        double cycleDurationMs = Math.Max(0, cycleHr) * 3600000.0;
                        var cycleClock = System.Diagnostics.Stopwatch.StartNew();

                        while (!ct.IsCancellationRequested && cycleClock.Elapsed.TotalMilliseconds < cycleDurationMs)
                        {
                            // ON segment
                            double msLeftCycle = cycleDurationMs - cycleClock.Elapsed.TotalMilliseconds;
                            double onMs = Math.Min(trainWidthSec * 1000.0, msLeftCycle);
                            if (onMs <= 0) break;

                            // interval forced to 0 inside Arduino during train; PC manages off gaps
                            string cmdOn = protocol.ToWireLine(arduinoChannelLetter, zeroInterval: true);
                            if (!StimWriteLineSafe(cmdOn))
                            {
                                TryStopBlinkRegimen(ch);
                                SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                                SetStimStatusTextSafe(ch + " pulse train start failed: " + lastStimWriteError);
                                return;
                            }
                            if (!indicatorStarted)
                            {
                                TryStartBlinkRegimen(ch, protocol.FrequencyText, protocol.PulseText,
                                    protocol.DurationText, protocol.IntervalText, true, trainWidthSec, trainGapSec);
                                indicatorStarted = true;
                                SetStimStatusTextSafe(ch + " pulse train started.");
                            }

                            try { await Task.Delay((int)Math.Round(onMs), ct); } catch (TaskCanceledException) { break; }

                            if (!ct.IsCancellationRequested && !StimWriteLineSafe(stopCommand))
                            {
                                TryStopBlinkRegimen(ch);
                                SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                                SetStimStatusTextSafe(ch + " pulse train stop failed: " + lastStimWriteError);
                                return;
                            }

                            // GAP segment
                            msLeftCycle = cycleDurationMs - cycleClock.Elapsed.TotalMilliseconds;
                            double gapMs = Math.Min(trainGapSec * 1000.0, msLeftCycle);
                            if (gapMs > 0)
                            {
                                try { await Task.Delay((int)Math.Round(gapMs), ct); } catch (TaskCanceledException) { break; }
                            }
                        }

                        // Ensure stopped at end of cycle
                        if (!ct.IsCancellationRequested && !StimWriteLineSafe(stopCommand))
                        {
                            TryStopBlinkRegimen(ch);
                            SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                            SetStimStatusTextSafe(ch + " cycle stop failed: " + lastStimWriteError);
                            return;
                        }

                        if (ct.IsCancellationRequested) break;

                        // Interval (rest)
                        double intervalMs = Math.Max(0, intervalHr) * 3600000.0;
                        if (intervalMs > 0)
                        {
                            try { await Task.Delay((int)Math.Round(intervalMs), ct); }
                            catch (TaskCanceledException) { break; }
                        }
                        else
                        {
                            await Task.Delay(10, ct).ContinueWith(_ => { });
                        }
                    }
                }
                catch (Exception ex)
                {
                    TryStopBlinkRegimen(ch);
                    SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                    SetStimStatusTextSafe(ch + " pulse train error: " + ex.Message);
                }
            }, ct);

            if (showStatus) toolStripStatusLabel1.Text = $"Pulse train scheduled for {ch}.";
        }

        private void StopStim(StimChannel ch, string stopCommand)
        {
            // Stop any PC-side pulse-train scheduling
            CancelStimScheduleIfAny(ch);

            bool sent = StimWriteLineSafe(stopCommand);
            TryStopBlinkRegimen(ch);
            if (sent)
                toolStripStatusLabel1.Text = "Sent: " + stopCommand;
            else
            {
                SafeSetIndicator(GetStimPanel(ch), IndicatorColor.ActiveRed);
                toolStripStatusLabel1.Text = ch + " stop command failed: " + lastStimWriteError;
            }
        }

        // ===== stop *all* stimulation channels (A..F) =====
        private void StopAllStimulation(bool setIndicatorsGray = true)
        {
            // Cancel all PC schedules
            foreach (StimChannel ch in Enum.GetValues(typeof(StimChannel)))
                CancelStimScheduleIfAny(ch);

            // Cancel all blink loops
            foreach (StimChannel ch in Enum.GetValues(typeof(StimChannel)))
            {
                var old = GetBlinkCts(ch);
                if (old != null) { try { old.Cancel(); } catch { } }
                SetBlinkCts(ch, null);
            }

            bool sent = StimWriteLineSafe("STOP");

            if (setIndicatorsGray && sent)
            {
                SetAllStimIndicators(IndicatorColor.IdleGray);
            }
            else if (!sent) SetAllStimIndicators(IndicatorColor.ActiveRed);
        }

        private void buttonStartStimA_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P1A, textBoxFreqP1A, textBoxPulseP1A, textBoxDurP1A, textBoxIntP1A, 'A', "STOPA");
        private void buttonStopStimA_Click(object sender, EventArgs e) => StopStim(StimChannel.P1A, "STOPA");

        private void buttonStartStimB_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P1B, textBoxFreqP1B, textBoxPulseP1B, textBoxDurP1B, textBoxIntP1B, 'B', "STOPB");
        private void buttonStopStimB_Click(object sender, EventArgs e) => StopStim(StimChannel.P1B, "STOPB");

        private void buttonStartStimP2A_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P2A, textBoxFreqP2A, textBoxPulseP2A, textBoxDurP2A, textBoxIntP2A, 'C', "STOPC");
        private void buttonStopStimP2A_Click(object sender, EventArgs e) => StopStim(StimChannel.P2A, "STOPC");

        private void buttonStartStimP2B_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P2B, textBoxFreqP2B, textBoxPulseP2B, textBoxDurP2B, textBoxIntP2B, 'D', "STOPD");
        private void buttonStopStimP2B_Click(object sender, EventArgs e) => StopStim(StimChannel.P2B, "STOPD");

        private void buttonStartStimP3A_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P3A, textBoxFreqP3A, textBoxPulseP3A, textBoxDurP3A, textBoxIntP3A, 'E', "STOPE");
        private void buttonStopStimP3A_Click(object sender, EventArgs e) => StopStim(StimChannel.P3A, "STOPE");

        private void buttonStartStimP3B_Click(object sender, EventArgs e) =>
            StartStim(StimChannel.P3B, textBoxFreqP3B, textBoxPulseP3B, textBoxDurP3B, textBoxIntP3B, 'F', "STOPF");
        private void buttonStopStimP3B_Click(object sender, EventArgs e) => StopStim(StimChannel.P3B, "STOPF");

        // ======= STAGE MOVE / JOG =======
        private async void buttonMoveToPark_Click(object sender, EventArgs e)
        {
            if (serialPort != null && serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Moving to park position ...";
                await RunManualStageOperationAsync(async ct =>
                {
                    if (await MoveToPositionAsync(700, -35, ct))
                        toolStripStatusLabel1.Text = "Park position reached.";
                });
            }
            else toolStripStatusLabel1.Text = "Serial port not open!";
        }

        private async void buttonSetZero_Click(object sender, EventArgs e)
        {
            if (serialPort != null && serialPort.IsOpen)
            {
                await RunManualStageOperationAsync(async ct =>
                {
                    if (await SendGrblLineAndWaitOkAsync("G92 X0 Y0", 3000, ct))
                        toolStripStatusLabel1.Text = "Zero position set (G92 X0 Y0 acknowledged).";
                    else
                        toolStripStatusLabel1.Text = "GRBL did not acknowledge setting XY zero.";
                });
            }
            else toolStripStatusLabel1.Text = "Serial port not open!";
        }

        private async void buttonHome_Click(object sender, EventArgs e)
        {
            if (serialPort != null && serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Moving to home position (0,0)...";
                await RunManualStageOperationAsync(async ct =>
                {
                    if (await MoveToPositionAsync(0, 0, ct))
                        toolStripStatusLabel1.Text = "Homing complete!";
                });
            }
            else toolStripStatusLabel1.Text = "Serial port not open!";
        }

        private async void buttonStop_Click(object sender, EventArgs e)
        {
            if (!shutdownStarted) SetAcquisitionState(AcquisitionState.Stopping);
            try { acquisitionCts?.Cancel(); } catch { }
            try { repeatCts?.Cancel(); } catch { }
            try { manualStageCts?.Cancel(); } catch { }
            toolStripStatusLabel1.Text = "Acquisition and repeat stopping...";

            Task acquisition = activeAcquisitionTask;
            Task stage = activeManualStageTask;
            try
            {
                if (acquisition != null) await acquisition;
                if (stage != null) await stage;
            }
            catch (OperationCanceledException) { }
        }

        private void buttonCancelRepeat_Click(object sender, EventArgs e)
        {
            try { repeatCts?.Cancel(); } catch { }
            toolStripStatusLabel1.Text = "Repeat imaging cancelled by user.";
            buttonCancelRepeat.Enabled = false;
        }

        private double GetJogDistance()
        {
            double jog = 1.0;
            if (!double.TryParse(textBoxJog.Text.Trim(), out jog) || jog <= 0) jog = 1.0;
            return jog;
        }

        private void buttonLeft_Click(object sender, EventArgs e) => QueueJog("X", -GetJogDistance());
        private void buttonRight_Click(object sender, EventArgs e) => QueueJog("X", GetJogDistance());
        private void buttonUp_Click(object sender, EventArgs e) => QueueJog("Y", GetJogDistance());
        private void buttonDown_Click(object sender, EventArgs e) => QueueJog("Y", -GetJogDistance());

        private void QueueJog(string axis, double distance)
        {
            if (shutdownStarted) return;

            bool startPump = false;
            lock (jogQueueLock)
            {
                if (shutdownStarted) return;
                jogQueue.Enqueue(new JogRequest { Axis = axis, Distance = distance });
                if (!jogQueuePumpActive)
                {
                    jogQueuePumpActive = true;
                    startPump = true;
                }
            }

            if (startPump)
                _ = DrainJogQueueAsync();
        }

        private async Task DrainJogQueueAsync()
        {
            while (true)
            {
                JogRequest request;
                lock (jogQueueLock)
                {
                    if (shutdownStarted || jogQueue.Count == 0)
                    {
                        jogQueue.Clear();
                        jogQueuePumpActive = false;
                        return;
                    }
                    request = jogQueue.Dequeue();
                }

                try
                {
                    await JogAxisAsync(request.Axis, request.Distance);
                }
                catch (OperationCanceledException)
                {
                    if (shutdownStarted) return;
                    toolStripStatusLabel1.Text = "Jog move cancelled.";
                }
                catch (Exception ex)
                {
                    toolStripStatusLabel1.Text = "Jog move failed: " + ex.Message;
                }
            }
        }

        private async Task JogAxisAsync(string axis, double value)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            await RunManualStageOperationAsync(async ct =>
            {
                await grblLock.WaitAsync(ct);
                bool relativeModeEntered = false;
                try
                {
                    if (!await SendGrblLineAndWaitOkCoreAsync("G91", 2000, ct)) return;
                    relativeModeEntered = true;
                    string command = string.Format(CultureInfo.InvariantCulture,
                        axis == "X" ? "G1 X{0:F3} F2000" : "G1 Y{0:F3} F2000", value);
                    if (!await SendGrblLineAndWaitOkCoreAsync(command, 6000, ct)) return;
                    if (!await SendGrblLineAndWaitOkCoreAsync("G90", 2000, ct)) return;
                    relativeModeEntered = false;
                    await WaitForGrblIdleCoreAsync(60000, ct);
                }
                finally
                {
                    if (relativeModeEntered)
                    {
                        try { serialPort?.WriteLine("G90"); } catch { }
                    }
                    grblLock.Release();
                }
            });
        }

        private async Task<bool> MoveToPositionAsync(double x, double y, CancellationToken ct)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return false;
            }
            if (shakerOwnsController)
                throw new InvalidOperationException("XY movement is blocked while the shaker owns the stage controller.");

            await grblLock.WaitAsync(ct);
            try
            {
                if (shakerOwnsController)
                    throw new InvalidOperationException("XY movement is blocked while the shaker owns the stage controller.");

                serialPort.DiscardInBuffer();
                if (!await SendGrblLineAndWaitOkCoreAsync("G90", 3000, ct))
                {
                    toolStripStatusLabel1.Text = "GRBL did not acknowledge absolute mode.";
                    return false;
                }

                string cmd = string.Format(CultureInfo.InvariantCulture, "G1 X{0:F3} Y{1:F3} F2000", x, y);
                if (!await SendGrblLineAndWaitOkCoreAsync(cmd, 60000, ct))
                {
                    toolStripStatusLabel1.Text = "Timeout or error waiting for GRBL move acknowledgement.";
                    return false;
                }

                bool idle = await WaitForGrblIdleCoreAsync(60000, ct);
                if (!idle) toolStripStatusLabel1.Text = "Timeout waiting for GRBL Idle!";
                return idle;
            }
            catch (OperationCanceledException)
            {
                TryFeedHoldGrbl();
                throw;
            }
            finally { grblLock.Release(); }
        }

        private async Task RunManualStageOperationAsync(Func<CancellationToken, Task> operation)
        {
            if (!await acquisitionGate.WaitAsync(0))
            {
                toolStripStatusLabel1.Text = "Another acquisition or stage operation is already running.";
                return;
            }
            if (shakerOwnsController)
            {
                toolStripStatusLabel1.Text = "Stage operation blocked while the shaker owns the controller.";
                acquisitionGate.Release();
                return;
            }

            var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            SetAcquisitionState(AcquisitionState.ManualStage);
            manualStageCts = cts;
            buttonStartSequence.Enabled = false;
            buttonStop.Enabled = true;
            try
            {
                activeManualStageTask = operation(cts.Token);
                await activeManualStageTask;
            }
            catch (OperationCanceledException)
            {
                toolStripStatusLabel1.Text = "Stage operation cancelled.";
            }
            catch (Exception ex)
            {
                toolStripStatusLabel1.Text = "Stage operation failed: " + ex.Message;
            }
            finally
            {
                activeManualStageTask = null;
                manualStageCts = null;
                cts.Dispose();
                buttonStartSequence.Enabled = true;
                buttonStop.Enabled = false;
                if (!shutdownStarted) SetAcquisitionState(AcquisitionState.Idle);
                acquisitionGate.Release();
            }
        }

        // ======= IMAGING WORKFLOW =======
        private bool IsSinglePlateMode() => checkBoxSinglePlateMode != null && checkBoxSinglePlateMode.Checked;

        private async void buttonStartSequence_Click(object sender, EventArgs e)
        {
            if (!await acquisitionGate.WaitAsync(0))
            {
                toolStripStatusLabel1.Text = "An acquisition or stage operation is already running.";
                return;
            }

            shakerWasOnBeforeRun = shakerUserEnabled;
            SetAcquisitionState(AcquisitionState.Preparing);
            buttonStartSequence.Enabled = false;
            buttonStop.Enabled = true;
            acquisitionCts = new CancellationTokenSource();

            try
            {
                activeAcquisitionTask = RunAcquisitionSessionAsync(acquisitionCts.Token);
                await activeAcquisitionTask;
            }
            catch (OperationCanceledException)
            {
                toolStripStatusLabel1.Text = "Acquisition stopped by user.";
            }
            catch (Exception ex)
            {
                toolStripStatusLabel1.Text = "Acquisition failed.";
                MessageBox.Show("Acquisition failed:\n\n" + ex.Message, "Acquisition",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                activeAcquisitionTask = null;
                repeatCts?.Dispose();
                repeatCts = null;
                acquisitionCts?.Dispose();
                acquisitionCts = null;
                buttonCancelRepeat.Enabled = false;
                buttonStop.Enabled = false;
                buttonStartSequence.Enabled = true;
                if (!shutdownStarted) SetAcquisitionState(AcquisitionState.Idle);
                acquisitionGate.Release();
            }
        }

        private async Task RunAcquisitionSessionAsync(CancellationToken acquisitionToken)
        {
            bool repeat = checkBoxRepeat != null && checkBoxRepeat.Checked;
            if (shakerOwnsController && !IsSynchronizeWithImagingEnabled())
                throw new InvalidOperationException(
                    "Stop the shaker or enable 'Synchronize with imaging sequence' before moving XY.");

            if (repeat)
            {
                buttonCancelRepeat.Enabled = true;
                repeatCts = CancellationTokenSource.CreateLinkedTokenSource(acquisitionToken);
                await RunRepeatedSequenceAsync(repeatCts.Token, acquisitionToken);
                return;
            }

            if (IsSynchronizeWithImagingEnabled())
            {
                toolStripStatusLabel1.Text = "Synchronize enabled: stopping shaker for imaging...";
                await PauseShakerForImagingAsync(acquisitionToken);
            }

            SetAcquisitionState(AcquisitionState.Acquiring);
            await DoFullImagingRun(acquisitionToken);

            SetAcquisitionState(AcquisitionState.Preparing);

            if (IsSynchronizeWithImagingEnabled() && shakerWasOnBeforeRun && shakerUserEnabled &&
                !acquisitionToken.IsCancellationRequested)
                await StartShakerOscillationAsync();
        }

        private async Task RunRepeatedSequenceAsync(CancellationToken repeatToken, CancellationToken acquisitionToken)
        {
            double intervalHours = 8;
            if (!double.TryParse(textBoxFrequency.Text.Trim(), out intervalHours) || intervalHours <= 0)
                intervalHours = 8;

            toolStripStatusLabel1.Text = string.Format("Starting repeated imaging every {0} hour(s)...", intervalHours);

            while (!repeatToken.IsCancellationRequested && !acquisitionToken.IsCancellationRequested)
            {
                if (IsSynchronizeWithImagingEnabled())
                {
                    toolStripStatusLabel1.Text = "Synchronize enabled: stopping shaker for imaging...";
                    await PauseShakerForImagingAsync(acquisitionToken);
                }

                var runClock = System.Diagnostics.Stopwatch.StartNew();

                SetAcquisitionState(AcquisitionState.Acquiring);
                await DoFullImagingRun(acquisitionToken);

                if (repeatToken.IsCancellationRequested || acquisitionToken.IsCancellationRequested)
                {
                    toolStripStatusLabel1.Text = "Repeat imaging cancelled.";
                    break;
                }

                SetAcquisitionState(AcquisitionState.RepeatWaiting);

                if (IsSynchronizeWithImagingEnabled() && shakerWasOnBeforeRun && shakerUserEnabled)
                {
                    await StartShakerOscillationAsync();
                }

                TimeSpan elapsed = runClock.Elapsed;
                TimeSpan interval = TimeSpan.FromHours(intervalHours);

                if (elapsed < interval)
                {
                    TimeSpan wait = interval - elapsed;
                    SetAcquisitionState(AcquisitionState.RepeatWaiting);
                    toolStripStatusLabel1.Text = string.Format("Waiting {0:hh\\:mm\\:ss} for next run...", wait);
                    try { await Task.Delay(wait, repeatToken); }
                    catch (TaskCanceledException)
                    {
                        toolStripStatusLabel1.Text = "Repeat imaging cancelled.";
                        break;
                    }
                }
            }
        }

        private async Task DoFullImagingRun(CancellationToken token)
        {
            // Validate the complete acquisition without changing stimulation state.
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }
            if (videoDevices == null || videoDevices.Count == 0)
            {
                toolStripStatusLabel1.Text = "No camera available!";
                return;
            }

            int selectedCamera = comboBoxCamera.SelectedIndex;
            if (selectedCamera < 0 || selectedCamera >= videoDevices.Count || selectedCameraMode == null)
            {
                toolStripStatusLabel1.Text = "Select a valid well camera and camera mode.";
                return;
            }

            if (!int.TryParse(textBoxDuration.Text.Trim(), out int recordingDuration) || recordingDuration < 1)
            {
                MessageBox.Show("Please enter a valid recording duration (in seconds, positive integer).", "Invalid Duration",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                textBoxDuration.Text = "10";
                return;
            }

            var selectedWells = SortWellsForAcquisition(GetSelectedWellsForCurrentMode());
            if (selectedWells.Count == 0)
            {
                toolStripStatusLabel1.Text = "No wells selected for imaging!";
                MessageBox.Show("Please select at least one well to image.", "No Well Selected",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string folder = saveFolder;
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
            runSubfolder = Path.Combine(folder, timestamp);
            if (Directory.Exists(runSubfolder) && Directory.EnumerateFileSystemEntries(runSubfolder).Any())
            {
                DialogResult overwrite = MessageBox.Show(
                    "This run folder already contains data. Continuing can permanently replace " +
                    "recordings and acquisition metadata with matching names.\n\n" +
                    "Do you approve overwriting files in this run?",
                    "Approve run overwrite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (overwrite != DialogResult.Yes)
                {
                    toolStripStatusLabel1.Text = "Acquisition cancelled; existing run was not changed.";
                    return;
                }
            }
            Directory.CreateDirectory(runSubfolder);

            BeginAcquisitionTiming(runSubfolder);
            WriteImagingParameters(runSubfolder, recordingDuration, selectedWells.Select(w => w.name));

            var recordingFailures = new List<string>();
            var pendingAssemblies = new List<Tuple<string, string, double, VideoRecordingResult>>();
            try
            {
                bool restartStimulation = stimSerialPort != null && stimSerialPort.IsOpen;
                if (restartStimulation)
                {
                    toolStripStatusLabel1.Text = "Resetting stimulation timing for acquisition...";
                    StopAllStimulation(setIndicatorsGray: true);
                    await Task.Delay(120, token);
                }

                toolStripStatusLabel1.Text = "Moving to home position (0,0) before acquisition...";
                if (!await MoveToPositionAsync(0, 0, token))
                    throw new IOException("Stage failed to reach software zero.");
                token.ThrowIfCancellationRequested();

                if (restartStimulation && stimSerialPort != null && stimSerialPort.IsOpen)
                {
                    DateTime stimulationRestartUtc = DateTime.UtcNow;
                    toolStripStatusLabel1.Text = "Restarting stimulation from current settings...";
                    await StartAllStimulationFromUiAsync(token);
                    AppendStimulationRestartMetadata(
                        runSubfolder,
                        stimulationRestartUtc,
                        DateTime.UtcNow,
                        runTimingClock == null ? double.NaN : runTimingClock.Elapsed.TotalMilliseconds);
                }

                toolStripStatusLabel1.Text = "Starting acquisition...";
                foreach (var item in selectedWells)
                {
                    token.ThrowIfCancellationRequested();

                    int plate = item.plate;
                    int row = item.row;
                    int col = item.col;
                    string wellName = item.name;
                    double x = rowY[row] + GetPlateOffsetX(plate);
                    double y = colX[col] + GetPlateOffsetY(plate);
                    toolStripStatusLabel1.Text = $"Moving to Plate {plate}, well {wellName} ...";
                    if (!await MoveToPositionAsync(x, y, token))
                        throw new IOException("Stage failed to reach " + wellName + ".");
                    token.ThrowIfCancellationRequested();

                    if (stageSettleMilliseconds > 0)
                    {
                        await Task.Delay(stageSettleMilliseconds, token);
                    }

                    if (checkBoxSnapshot.Checked)
                    {
                        toolStripStatusLabel1.Text = $"Taking snapshot for Plate {plate}, well {wellName} ...";
                        string fileName = Path.Combine(runSubfolder, wellName + ".jpg");
                        try
                        {
                            await TakeSnapshot(fileName, selectedCamera, token);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            recordingFailures.Add(wellName + ": " + ex.Message);
                        }
                    }
                    else
                    {
                        toolStripStatusLabel1.Text = $"Recording video for Plate {plate}, well {wellName} ...";
                        string fileName = Path.Combine(runSubfolder, wellName + ".avi");
                        double recordingStartElapsedMs = runTimingClock == null ? 0.0 : runTimingClock.Elapsed.TotalMilliseconds;
                        try
                        {
                            VideoRecordingResult result = await RecordVideoWithPreviewFreeze(
                                fileName, recordingDuration, selectedCamera, token, true);
                            if (!result.CaptureComplete && !result.Success)
                                throw new InvalidOperationException(result.ErrorMessage ?? "Capture did not complete.");
                            pendingAssemblies.Add(Tuple.Create(wellName, Path.GetFileName(fileName), recordingStartElapsedMs, result));
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            recordingFailures.Add(wellName + ": " + ex.Message);
                            AppendRecordingParameters(
                                runSubfolder, wellName, Path.GetFileName(fileName), null, ex.Message);
                        }
                    }

                    await Task.Delay(1000, token);
                }

                toolStripStatusLabel1.Text = "Moving to parking position...";
                if (!await MoveToPositionAsync(700, -35, token))
                    throw new IOException("Stage failed to reach the parking position.");

                foreach (Tuple<string, string, double, VideoRecordingResult> pending in pendingAssemblies)
                {
                    VideoRecordingResult result = pending.Item4.FinalizationTask != null
                        ? await pending.Item4.FinalizationTask
                        : pending.Item4;
                    if (!result.Success)
                    {
                        recordingFailures.Add(pending.Item1 + ": " + (result.ErrorMessage ?? "AVI assembly failed."));
                        AppendRecordingParameters(runSubfolder, pending.Item1, pending.Item2, result, result.ErrorMessage);
                        continue;
                    }
                    AppendRecordingTimingToAcquisitionCsv(runSubfolder, pending.Item1, pending.Item2, pending.Item3, result);
                    AppendRecordingParameters(runSubfolder, pending.Item1, pending.Item2, result, null);
                }

                toolStripStatusLabel1.Text = "Sequence complete! (Parked)";

                if (recordingFailures.Count > 0)
                {
                    MessageBox.Show(
                        "All remaining wells were attempted, but these recordings failed:\n\n" +
                        string.Join("\n", recordingFailures) +
                        "\n\nPartial files, if any, must not be treated as valid recordings.",
                        "Recording failures", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (OperationCanceledException)
            {
                toolStripStatusLabel1.Text = "Acquisition stopped by user.";
            }
            finally
            {
                EndAcquisitionTiming();
            }
        }

        private static string SanitizeLogValue(string value)
        {
            return (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace(";", ",");
        }

        // ======= CAMERA PREVIEWS =======
        private void ComboBoxCamera_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (refreshingCameras || shutdownStarted) return;
            if (videoSource != null)
            {
                StopVideoDeviceSafe(videoSource, VideoSource_NewFrame);
                videoSource = null;
            }

            RefreshCameraModesForSelectedCamera();

            int selectedCamera = comboBoxCamera.SelectedIndex;
            if (videoDevices == null || selectedCamera < 0 || selectedCamera >= videoDevices.Count)
            {
                if (pictureBoxPreview.Image != null)
                {
                    pictureBoxPreview.Image.Dispose();
                    pictureBoxPreview.Image = null;
                }
                toolStripStatusLabel1.Text = "No camera selected for preview.";
                return;
            }

            videoSource = new VideoCaptureDevice(videoDevices[selectedCamera].MonikerString);

            try
            {
                var caps = videoSource.VideoCapabilities;
                var pick = GetSelectedVideoCapability(caps);
                if (pick != null)
                {
                    videoSource.VideoResolution = pick;
                }
            }
            catch { }

            videoSource.NewFrame += VideoSource_NewFrame;
            videoSource.Start();
            toolStripStatusLabel1.Text = "Live preview started (reduced resolution).";
        }

        private void ComboBoxCamera2_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (refreshingCameras || shutdownStarted) return;
            if (videoSource2 != null)
            {
                StopVideoDeviceSafe(videoSource2, VideoSource2_NewFrame);
                videoSource2 = null;
            }

            int idx2 = (comboBoxCamera2 != null) ? comboBoxCamera2.SelectedIndex : -1;
            if (videoDevices == null || idx2 < 0 || idx2 >= videoDevices.Count)
            {
                if (pictureBoxIncubator != null && pictureBoxIncubator.Image != null)
                {
                    pictureBoxIncubator.Image.Dispose();
                    pictureBoxIncubator.Image = null;
                }
                toolStripStatusLabel1.Text = "No incubator camera selected.";
                return;
            }

            int mainIndex = comboBoxCamera != null ? comboBoxCamera.SelectedIndex : -1;
            if (idx2 == mainIndex)
            {
                toolStripStatusLabel1.Text = "Choose a different incubator camera; one device cannot be opened twice.";
                return;
            }

            videoSource2 = new VideoCaptureDevice(videoDevices[idx2].MonikerString);

            try
            {
                var caps = videoSource2.VideoCapabilities;
                var pick = PickHalfResolution(caps);
                if (pick != null)
                {
                    videoSource2.VideoResolution = pick;
                }
            }
            catch { }

            videoSource2.NewFrame += VideoSource2_NewFrame;
            videoSource2.Start();
            toolStripStatusLabel1.Text = "Incubator live view started (reduced resolution).";
        }

        private void VideoSource2_NewFrame(object sender, NewFrameEventArgs eventArgs)
        {
            Bitmap src;
            try { src = (Bitmap)eventArgs.Frame.Clone(); }
            catch { return; }

            if (src == null || src.Width <= 0 || src.Height <= 0) { try { src?.Dispose(); } catch { } return; }

            var now = DateTime.UtcNow;
            if (_lastIncubatorUi != DateTime.MinValue && (now - _lastIncubatorUi).TotalMilliseconds < 100)
            {
                try { src.Dispose(); } catch { }
                return;
            }
            _lastIncubatorUi = now;

            Bitmap safe24 = null;
            Bitmap scaled = null;
            try
            {
                safe24 = To24bpp(src);
                scaled = Resize24bpp(safe24, 960, 540);
            }
            catch
            {
                try { src.Dispose(); } catch { }
                try { safe24?.Dispose(); } catch { }
                try { scaled?.Dispose(); } catch { }
                return;
            }
            finally
            {
                try { src.Dispose(); } catch { }
                try { safe24?.Dispose(); } catch { }
            }

            SafeSwapPictureBoxImage(pictureBoxIncubator, scaled);
        }

        private void VideoSource_NewFrame(object sender, NewFrameEventArgs eventArgs)
        {
            Bitmap captured;
            try { captured = (Bitmap)eventArgs.Frame.Clone(); }
            catch { return; }
            if (captured == null || captured.Width <= 0 || captured.Height <= 0)
            {
                try { captured.Dispose(); } catch { }
                return;
            }

            try
            {
                lock (frameLock)
                {
                    if (latestFrame != null) latestFrame.Dispose();
                    latestFrame = captured;
                    captured = null;
                }
                Interlocked.Increment(ref mainFrameSequence);
            }
            catch { }
            finally { try { captured?.Dispose(); } catch { } }

            // The camera path remains unthrottled; only UI rendering is limited so
            // BeginInvoke calls cannot accumulate and steal time from acquisition.
            DateTime now = DateTime.UtcNow;
            if ((now - _lastMainCameraUi).TotalMilliseconds < 67) return;
            _lastMainCameraUi = now;

            Bitmap uiBmp = null;
            try { uiBmp = To24bpp(eventArgs.Frame); }
            catch { try { uiBmp?.Dispose(); } catch { } return; }
            SafeSwapPictureBoxImage(pictureBoxPreview, uiBmp);
        }

        // ======= SNAPSHOT / RECORD =======
        private async Task TakeSnapshot(string fileName, int selectedCamera, CancellationToken cancellationToken)
        {
            long startingSequence = Interlocked.Read(ref mainFrameSequence);
            var freshFrameTimeout = System.Diagnostics.Stopwatch.StartNew();
            while (Interlocked.Read(ref mainFrameSequence) <= startingSequence && freshFrameTimeout.ElapsedMilliseconds < 2000)
                await Task.Delay(15, cancellationToken);
            if (videoSource != null && videoSource.IsRunning && Interlocked.Read(ref mainFrameSequence) <= startingSequence)
                throw new TimeoutException("The well camera did not deliver a fresh frame within 2 seconds.");

            Bitmap safeFrame = null;
            lock (frameLock)
            {
                if (latestFrame != null)
                    safeFrame = (Bitmap)latestFrame.Clone();
            }
            if (safeFrame != null)
            {
                safeFrame.Save(fileName, ImageFormat.Jpeg);
                safeFrame.Dispose();
                return;
            }

            if (videoDevices == null || selectedCamera < 0 || selectedCamera >= videoDevices.Count)
            {
                toolStripStatusLabel1.Text = "No camera available!";
                return;
            }

            VideoCaptureDevice tempSource = new VideoCaptureDevice(videoDevices[selectedCamera].MonikerString);

            try
            {
                var caps = tempSource.VideoCapabilities;
                var pick = GetSelectedVideoCapability(caps);
                if (pick != null)
                {
                    tempSource.VideoResolution = pick;
                }
            }
            catch { }

            Bitmap tempFrame = null;
            TaskCompletionSource<bool> frameReceived = new TaskCompletionSource<bool>();

            AForge.Video.NewFrameEventHandler handler = (s, ev) =>
            {
                Bitmap candidate = null;
                try
                {
                    candidate = (Bitmap)ev.Frame.Clone();
                    if (Interlocked.CompareExchange(ref tempFrame, candidate, null) == null)
                    {
                        candidate = null;
                        frameReceived.TrySetResult(true);
                    }
                }
                finally { try { candidate?.Dispose(); } catch { } }
            };

            tempSource.NewFrame += handler;
            try
            {
                tempSource.Start();
                var completedTask = await Task.WhenAny(frameReceived.Task, Task.Delay(2000, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                if (completedTask != frameReceived.Task || tempFrame == null)
                    throw new TimeoutException("No snapshot frame was received within 2 seconds.");
                tempFrame.Save(fileName, ImageFormat.Jpeg);
            }
            finally
            {
                try { tempSource.SignalToStop(); } catch { }
                try { tempSource.NewFrame -= handler; } catch { }
                try { tempSource.WaitForStop(); } catch { }
                try { tempFrame?.Dispose(); } catch { }
            }
        }

        private async Task<VideoRecordingResult> RecordVideoWithPreviewFreeze(
            string fileName,
            int seconds,
            int selectedCamera,
            CancellationToken cancellationToken = default(CancellationToken),
            bool deferAssembly = false)
        {
            bool resumeIncubatorPreview = videoSource2 != null && videoSource2.IsRunning;
            if (videoSource != null)
            {
                StopVideoDeviceSafe(videoSource, VideoSource_NewFrame);
                videoSource = null;
            }
            if (resumeIncubatorPreview)
            {
                StopVideoDeviceSafe(videoSource2, VideoSource2_NewFrame);
                videoSource2 = null;
            }

            try
            {
                VideoRecordingResult result = await RecordScientificVideoAsync(
                    fileName, seconds, selectedCamera, cancellationToken, deferAssembly);

                toolStripStatusLabel1.Text = string.Format(
                    "Recorded {0} frames; actual {1:F2} fps; estimated missing {2}; buffer drops {3}; copy failures {4}.",
                    result.WrittenFrames,
                    result.ActualFps,
                    result.EstimatedCameraDrops,
                    result.QueueOverflowDrops,
                    result.FrameCopyFailures);
                return result;
            }
            finally
            {
                if (!shutdownStarted)
                {
                    ComboBoxCamera_SelectedIndexChanged(comboBoxCamera, EventArgs.Empty);
                    if (resumeIncubatorPreview)
                        ComboBoxCamera2_SelectedIndexChanged(comboBoxCamera2, EventArgs.Empty);
                }
            }
        }

        // ==========================================================
        // =================== BLINK INDICATORS ======================
        // ==========================================================
        private CancellationTokenSource GetBlinkCts(StimChannel ch)
        {
            switch (ch)
            {
                case StimChannel.P1A: return stimP1ACts;
                case StimChannel.P1B: return stimP1BCts;
                case StimChannel.P2A: return stimP2ACts;
                case StimChannel.P2B: return stimP2BCts;
                case StimChannel.P3A: return stimP3ACts;
                case StimChannel.P3B: return stimP3BCts;
                default: return null;
            }
        }

        private void SetBlinkCts(StimChannel ch, CancellationTokenSource value)
        {
            switch (ch)
            {
                case StimChannel.P1A: stimP1ACts = value; break;
                case StimChannel.P1B: stimP1BCts = value; break;
                case StimChannel.P2A: stimP2ACts = value; break;
                case StimChannel.P2B: stimP2BCts = value; break;
                case StimChannel.P3A: stimP3ACts = value; break;
                case StimChannel.P3B: stimP3BCts = value; break;
            }
        }

        private Panel GetStimPanel(StimChannel ch)
        {
            switch (ch)
            {
                case StimChannel.P1A: return panelStimP1AIndicator;
                case StimChannel.P1B: return panelStimP1BIndicator;
                case StimChannel.P2A: return panelStimP2AIndicator;
                case StimChannel.P2B: return panelStimP2BIndicator;
                case StimChannel.P3A: return panelStimP3AIndicator;
                case StimChannel.P3B: return panelStimP3BIndicator;
                default: return null;
            }
        }

        private void TryStartBlinkRegimen(
            StimChannel ch,
            string freqText,
            string pulseText,
            string durText,
            string intervalText,
            bool pulseTrainEnabled,
            double trainWidthSec,
            double trainGapSec)
        {
            double freqHz = 1;
            double pulseVal = 2;
            double cycleHr = 0.1;
            double intervalHr = 1;

            if (double.TryParse(freqText, out double tmp)) freqHz = tmp;
            if (double.TryParse(pulseText, out tmp)) pulseVal = tmp;
            if (double.TryParse(durText, out tmp)) cycleHr = tmp;
            if (double.TryParse(intervalText, out tmp)) intervalHr = tmp;

            if (freqHz <= 0) freqHz = 1;
            if (pulseVal <= 0) pulseVal = 2;
            if (cycleHr < 0) cycleHr = 0;
            if (intervalHr < 0) intervalHr = 0;

            double periodMs = 1000.0 / freqHz;
            double onMs = Math.Max(1.0, 50.0 * pulseVal);
            if (onMs > periodMs) onMs = periodMs;

            var oldCts = GetBlinkCts(ch);
            if (oldCts != null) { try { oldCts.Cancel(); } catch { } }

            var newCts = new CancellationTokenSource();
            SetBlinkCts(ch, newCts);
            StartBlinkLoop(ch, onMs, periodMs, cycleHr, intervalHr, pulseTrainEnabled, trainWidthSec, trainGapSec, newCts.Token);
        }

        private void TryStopBlinkRegimen(StimChannel ch)
        {
            var cts = GetBlinkCts(ch);
            if (cts != null) { try { cts.Cancel(); } catch { } }
            SetBlinkCts(ch, null);

            Panel p = GetStimPanel(ch);
            SafeSetIndicator(p, IndicatorColor.IdleGray);
        }

        private async void StartBlinkLoop(
            StimChannel ch,
            double onMs,
            double periodMs,
            double cycleHr,
            double intervalHr,
            bool pulseTrainEnabled,
            double trainWidthSec,
            double trainGapSec,
            CancellationToken ct)
        {
            Panel indicator = GetStimPanel(ch);
            if (indicator == null) return;

            try
            {
                double cycleMs = cycleHr * 3600000.0;
                double intervalMs = intervalHr * 3600000.0;

                if (cycleMs < 0) cycleMs = 0;
                if (intervalMs < 0) intervalMs = 0;

                while (!ct.IsCancellationRequested)
                {
                    if (cycleMs <= 0)
                    {
                        SafeSetIndicator(indicator, IndicatorColor.IdleGray);
                        await Task.Delay(200, ct);
                        continue;
                    }

                    DateTime cycleStart = DateTime.Now;
                    DateTime cycleEnd = cycleStart.AddMilliseconds(cycleMs);

                    if (!pulseTrainEnabled)
                    {
                        while (!ct.IsCancellationRequested && DateTime.Now < cycleEnd)
                        {
                            SafeSetIndicator(indicator, IndicatorColor.ActiveGreen);
                            try { await Task.Delay((int)Math.Round(onMs), ct); }
                            catch (TaskCanceledException) { break; }

                            SafeSetIndicator(indicator, IndicatorColor.ActiveRed);
                            int offMs = (int)Math.Max(0, Math.Round(periodMs - onMs));
                            if (offMs > 0)
                            {
                                try { await Task.Delay(offMs, ct); }
                                catch (TaskCanceledException) { break; }
                            }
                        }
                    }
                    else
                    {
                        double widthMs = Math.Max(1, trainWidthSec * 1000.0);
                        double gapMs = Math.Max(0, trainGapSec * 1000.0);

                        while (!ct.IsCancellationRequested && DateTime.Now < cycleEnd)
                        {
                            DateTime widthEnd = DateTime.Now.AddMilliseconds(widthMs);
                            if (widthEnd > cycleEnd) widthEnd = cycleEnd;

                            while (!ct.IsCancellationRequested && DateTime.Now < widthEnd)
                            {
                                SafeSetIndicator(indicator, IndicatorColor.ActiveGreen);
                                try { await Task.Delay((int)Math.Round(onMs), ct); }
                                catch (TaskCanceledException) { break; }

                                SafeSetIndicator(indicator, IndicatorColor.ActiveRed);
                                int offMs = (int)Math.Max(0, Math.Round(periodMs - onMs));
                                if (offMs > 0)
                                {
                                    try { await Task.Delay(offMs, ct); }
                                    catch (TaskCanceledException) { break; }
                                }
                            }

                            if (ct.IsCancellationRequested || DateTime.Now >= cycleEnd) break;

                            if (gapMs > 0)
                            {
                                SafeSetIndicator(indicator, IndicatorColor.ActiveRed);
                                DateTime gapEnd = DateTime.Now.AddMilliseconds(gapMs);
                                if (gapEnd > cycleEnd) gapEnd = cycleEnd;

                                int waitMs = (int)Math.Max(1, (gapEnd - DateTime.Now).TotalMilliseconds);
                                try { await Task.Delay(waitMs, ct); }
                                catch (TaskCanceledException) { break; }
                            }
                        }
                    }

                    if (ct.IsCancellationRequested) break;

                    // Keep RED on during cycle interval stage
                    if (intervalMs > 0)
                    {
                        SafeSetIndicator(indicator, IndicatorColor.ActiveRed);
                        try { await Task.Delay((int)Math.Round(intervalMs), ct); }
                        catch (TaskCanceledException) { break; }
                    }
                    else
                    {
                        SafeSetIndicator(indicator, IndicatorColor.ActiveRed);
                        try { await Task.Delay(10, ct); } catch { }
                    }
                }
            }
            catch (TaskCanceledException) { }
            finally
            {
                var current = GetBlinkCts(ch);
                if (current != null && current.Token == ct)
                    SafeSetIndicator(indicator, IndicatorColor.IdleGray);
            }
        }

        private enum IndicatorColor { IdleGray, ActiveGreen, ActiveRed }

        private void SafeSetIndicator(Panel p, IndicatorColor color)
        {
            if (p == null) return;

            Color target =
                (color == IndicatorColor.ActiveGreen) ? Color.LimeGreen :
                (color == IndicatorColor.ActiveRed) ? Color.Red :
                Color.DimGray;

            if (p.InvokeRequired)
            {
                try { p.BeginInvoke(new Action(() => p.BackColor = target)); } catch { }
            }
            else p.BackColor = target;
        }

        // ======= WELL BUTTONS =======
        private void WireWellButtons()
        {
            string[] rows = { "A", "B", "C" };
            string[] cols = { "1", "2", "3", "4" };

            for (int plate = 1; plate <= 3; plate++)
            {
                string prefix = (plate == 1) ? "" : string.Format("P{0}", plate);

                foreach (string r in rows)
                {
                    foreach (string c in cols)
                    {
                        string btnName = (plate == 1)
                            ? string.Format("button{0}{1}", r, c)
                            : string.Format("button{0}{1}{2}", prefix, r, c);

                        Control[] found = this.Controls.Find(btnName, true);
                        if (found != null && found.Length > 0 && found[0] is Button b)
                        {
                            b.Tag = string.Format("{0}:{1}-{2}", plate, r, c);
                            b.Click -= ButtonWell_Click;
                            b.Click += ButtonWell_Click;
                        }
                    }
                }
            }
        }

        private bool TryParseWellTag(object tagObj, out int plateIndex, out int rowIdx, out int colIdx, out string friendly)
        {
            plateIndex = 0;
            rowIdx = -1;
            colIdx = -1;
            friendly = null;

            if (tagObj == null) return false;
            string s = tagObj.ToString();
            if (string.IsNullOrWhiteSpace(s)) return false;

            string[] parts = s.Split(':');
            if (parts.Length != 2) return false;

            if (!int.TryParse(parts[0], out plateIndex)) return false;

            string rc = parts[1].Replace("-", "").ToUpperInvariant();
            if (rc.Length < 2) return false;

            string r = rc.Substring(0, 1);
            string c = rc.Substring(1);

            rowIdx = Array.IndexOf(rowLabels, r);
            colIdx = Array.IndexOf(colLabels, c);

            if (rowIdx < 0 || colIdx < 0) return false;

            friendly = string.Format("{0}-{1}", r, c);
            return true;
        }

        private async void ButtonWell_Click(object sender, EventArgs e)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                toolStripStatusLabel1.Text = "Serial port not open!";
                return;
            }

            if (!(sender is Button btn))
            {
                toolStripStatusLabel1.Text = "Sender is not a button.";
                return;
            }

            if (!TryParseWellTag(btn.Tag, out int plateIndex, out int rowIdx, out int colIdx, out string friendly))
            {
                toolStripStatusLabel1.Text = "Could not parse well from button.";
                return;
            }

            double x = rowY[rowIdx] + GetPlateOffsetX(plateIndex);
            double y = colX[colIdx] + GetPlateOffsetY(plateIndex);

            bool wasEnabled = btn.Enabled;
            btn.Enabled = false;

            toolStripStatusLabel1.Text = $"Moving to Plate {plateIndex}, {friendly} (X={x}, Y={y}) ...";
            bool reached = false;
            await RunManualStageOperationAsync(async ct =>
            {
                reached = await MoveToPositionAsync(x, y, ct);
                if (!reached) throw new IOException("Stage failed to reach the selected well.");
            });
            if (reached) toolStripStatusLabel1.Text = $"At Plate {plateIndex}, {friendly}.";

            btn.Enabled = wasEnabled;
        }

        // ======= "Record here" =======
        private async void buttonSpecificWell_Click(object sender, EventArgs e)
        {
            if (!await acquisitionGate.WaitAsync(0))
            {
                toolStripStatusLabel1.Text = "Another acquisition or stage operation is already running.";
                return;
            }

            Button recordButton = sender as Button;
            bool reEnable = recordButton != null && recordButton.Enabled;
            if (recordButton != null) recordButton.Enabled = false;
            buttonStartSequence.Enabled = false;
            buttonStop.Enabled = true;
            SetAcquisitionState(AcquisitionState.Acquiring);
            acquisitionCts = new CancellationTokenSource();
            try
            {
                if (videoDevices == null || videoDevices.Count == 0)
                {
                    toolStripStatusLabel1.Text = "No camera available!";
                    MessageBox.Show("No camera available.", "Camera", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                int selectedCamera = (comboBoxCamera != null) ? comboBoxCamera.SelectedIndex : -1;
                if (selectedCamera < 0 || selectedCamera >= videoDevices.Count)
                {
                    toolStripStatusLabel1.Text = "Select a main camera first.";
                    MessageBox.Show("Please select a main camera first.", "Camera", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                if (!int.TryParse(textBoxDuration.Text.Trim(), out int recordingDuration) || recordingDuration < 1)
                {
                    MessageBox.Show("Please enter a valid recording duration (in seconds, positive integer).", "Invalid Duration",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    textBoxDuration.Text = "10";
                    return;
                }

                if (string.IsNullOrWhiteSpace(saveFolder))
                {
                    MessageBox.Show("Please choose a Save folder first.", "Save Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!Directory.Exists(saveFolder))
                {
                    try { Directory.CreateDirectory(saveFolder); }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Cannot create save folder:\n" + ex.Message, "Save Folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                }

                string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
                string filePath = Path.Combine(saveFolder, "Specific_" + timestamp + ".avi");
                if (File.Exists(filePath))
                {
                    DialogResult overwrite = MessageBox.Show(
                        "A recording with this name already exists. Approving overwrite permanently replaces " +
                        "the AVI file.\n\nOverwrite it?",
                        "Approve recording overwrite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    if (overwrite != DialogResult.Yes) return;
                }

                toolStripStatusLabel1.Text = $"Recording here for {recordingDuration} s...";
                acquisitionCts.Token.ThrowIfCancellationRequested();
                Task<VideoRecordingResult> recordingTask = RecordVideoWithPreviewFreeze(
                    filePath, recordingDuration, selectedCamera, acquisitionCts.Token);
                activeAcquisitionTask = recordingTask;
                VideoRecordingResult result = await recordingTask;

                toolStripStatusLabel1.Text = string.Format(
                    "Saved {0}; actual {1:F2} fps; estimated missing {2}; buffer drops {3}; copy failures {4}.",
                    Path.GetFileName(filePath), result.ActualFps,
                    result.EstimatedCameraDrops, result.QueueOverflowDrops, result.FrameCopyFailures);
            }
            catch (OperationCanceledException)
            {
                toolStripStatusLabel1.Text = "Recording cancelled.";
            }
            catch (Exception ex)
            {
                toolStripStatusLabel1.Text = "Error during specific recording.";
                MessageBox.Show("Recording failed:\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                activeAcquisitionTask = null;
                acquisitionCts?.Dispose();
                acquisitionCts = null;
                buttonStop.Enabled = false;
                buttonStartSequence.Enabled = true;
                if (!shutdownStarted) SetAcquisitionState(AcquisitionState.Idle);
                if (recordButton != null && reEnable) recordButton.Enabled = true;
                acquisitionGate.Release();
            }
        }
    }
}
