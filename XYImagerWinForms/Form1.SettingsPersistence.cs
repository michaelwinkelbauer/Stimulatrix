using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Xml.Linq;

namespace XYImagerWinForms
{
    public partial class Form1
    {
        private readonly object settingsFileLock = new object();
        private Dictionary<string, string> cachedSettings = new Dictionary<string, string>();
        private Timer settingsSaveTimer;
        private bool restoringSettings;

        private string SettingsFilePath
        {
            get
            {
                string directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ETH Zuerich", "XYImagerWinForms");
                return Path.Combine(directory, "settings-v1.xml");
            }
        }

        private void InitializeSettingsPersistenceAndRestore()
        {
            restoringSettings = true;
            try
            {
                Dictionary<string, string> loaded = LoadSettingsFromDisk();
                RestoreControls(this, loaded);

                string value;
                if (loaded.TryGetValue("saveFolder", out value) && !string.IsNullOrWhiteSpace(value))
                {
                    saveFolder = value;
                    textBoxSaveFolder.Text = value;
                }

                RestoreComboText(comboBoxSerial, GetValue(loaded, "stagePort"));
                RestoreComboText(comboBoxStimSerial, GetValue(loaded, "stimPort"));
                RestoreCameraSelections(loaded);

                int settle;
                if (int.TryParse(GetValue(loaded, "stageSettleMs"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out settle))
                    stageSettleMilliseconds = Math.Max(0, Math.Min(10000, settle));

                bool exposure;
                if (bool.TryParse(GetValue(loaded, "lockExposure"), out exposure))
                    lockExposureForRecording = exposure;

                RestoreCameraMode(loaded);
                UpdateCameraSettingsButton();
            }
            finally { restoringSettings = false; }

            settingsSaveTimer = new Timer { Interval = 400 };
            settingsSaveTimer.Tick += (s, e) =>
            {
                settingsSaveTimer.Stop();
                FlushCachedSettingsToDisk();
            };
            WireSettingsChangeEvents(this);
            CaptureSettingsSnapshot();
            FlushCachedSettingsToDisk();
        }

        private void RestoreCameraSelections(Dictionary<string, string> loaded)
        {
            if (videoDevices == null) return;

            string mainMoniker = GetValue(loaded, "mainCameraMoniker");
            string overviewMoniker = GetValue(loaded, "overviewCameraMoniker");
            for (int i = 0; i < videoDevices.Count; i++)
            {
                if (string.Equals(videoDevices[i].MonikerString, mainMoniker, StringComparison.Ordinal))
                    comboBoxCamera.SelectedIndex = i;
                if (comboBoxCamera2 != null &&
                    string.Equals(videoDevices[i].MonikerString, overviewMoniker, StringComparison.Ordinal))
                    comboBoxCamera2.SelectedIndex = i;
            }
        }

        private void RestoreCameraMode(Dictionary<string, string> loaded)
        {
            int width, height, average, maximum, bits;
            if (!int.TryParse(GetValue(loaded, "cameraModeWidth"), out width) ||
                !int.TryParse(GetValue(loaded, "cameraModeHeight"), out height) ||
                !int.TryParse(GetValue(loaded, "cameraModeAverageFps"), out average) ||
                !int.TryParse(GetValue(loaded, "cameraModeMaximumFps"), out maximum) ||
                !int.TryParse(GetValue(loaded, "cameraModeBitCount"), out bits)) return;

            CameraModeChoice restored = availableCameraModes.FirstOrDefault(mode =>
                mode.Width == width && mode.Height == height &&
                mode.AverageFrameRate == average && mode.MaximumFrameRate == maximum &&
                mode.BitCount == bits);
            if (restored != null)
            {
                selectedCameraMode = restored;
                int index = comboBoxCamera == null ? -1 : comboBoxCamera.SelectedIndex;
                if (videoDevices != null && index >= 0 && index < videoDevices.Count)
                    selectedCameraModeMoniker = videoDevices[index].MonikerString;
                ComboBoxCamera_SelectedIndexChanged(comboBoxCamera, EventArgs.Empty);
            }
        }

        private static string GetValue(Dictionary<string, string> values, string key)
        {
            string value;
            return values.TryGetValue(key, out value) ? value : null;
        }

        private static void RestoreComboText(ComboBox combo, string value)
        {
            if (combo == null || string.IsNullOrWhiteSpace(value)) return;
            int index = combo.FindStringExact(value);
            if (index >= 0) combo.SelectedIndex = index;
        }

        private void RestoreControls(Control root, Dictionary<string, string> loaded)
        {
            foreach (Control control in root.Controls)
            {
                string value;
                if (control is TextBox && loaded.TryGetValue("text:" + control.Name, out value))
                    control.Text = value;
                else if (control is CheckBox && loaded.TryGetValue("check:" + control.Name, out value))
                {
                    bool isChecked;
                    if (bool.TryParse(value, out isChecked)) ((CheckBox)control).Checked = isChecked;
                }

                if (control.HasChildren) RestoreControls(control, loaded);
            }
        }

        private void WireSettingsChangeEvents(Control root)
        {
            foreach (Control control in root.Controls)
            {
                TextBox text = control as TextBox;
                CheckBox check = control as CheckBox;
                if (text != null) text.TextChanged += SettingsValueChanged;
                if (check != null) check.CheckedChanged += SettingsValueChanged;
                if (control.HasChildren) WireSettingsChangeEvents(control);
            }
            if (ReferenceEquals(root, this))
            {
                comboBoxSerial.SelectedIndexChanged += SettingsValueChanged;
                comboBoxStimSerial.SelectedIndexChanged += SettingsValueChanged;
                comboBoxCamera.SelectedIndexChanged += SettingsValueChanged;
                if (comboBoxCamera2 != null) comboBoxCamera2.SelectedIndexChanged += SettingsValueChanged;
            }
        }

        private void SettingsValueChanged(object sender, EventArgs e)
        {
            if (restoringSettings || shutdownStarted) return;
            CaptureSettingsSnapshot();
            settingsSaveTimer?.Stop();
            settingsSaveTimer?.Start();
        }

        private void CaptureSettingsSnapshot()
        {
            if (InvokeRequired || IsDisposed) return;
            var snapshot = new Dictionary<string, string>();
            CaptureControls(this, snapshot);
            snapshot["saveFolder"] = saveFolder ?? string.Empty;
            snapshot["stagePort"] = comboBoxSerial?.Text ?? string.Empty;
            snapshot["stimPort"] = comboBoxStimSerial?.Text ?? string.Empty;
            snapshot["stageSettleMs"] = stageSettleMilliseconds.ToString(CultureInfo.InvariantCulture);
            snapshot["lockExposure"] = lockExposureForRecording.ToString();

            int mainIndex = comboBoxCamera == null ? -1 : comboBoxCamera.SelectedIndex;
            int overviewIndex = comboBoxCamera2 == null ? -1 : comboBoxCamera2.SelectedIndex;
            if (videoDevices != null && mainIndex >= 0 && mainIndex < videoDevices.Count)
                snapshot["mainCameraMoniker"] = videoDevices[mainIndex].MonikerString;
            if (videoDevices != null && overviewIndex >= 0 && overviewIndex < videoDevices.Count)
                snapshot["overviewCameraMoniker"] = videoDevices[overviewIndex].MonikerString;

            if (selectedCameraMode != null)
            {
                snapshot["cameraModeWidth"] = selectedCameraMode.Width.ToString(CultureInfo.InvariantCulture);
                snapshot["cameraModeHeight"] = selectedCameraMode.Height.ToString(CultureInfo.InvariantCulture);
                snapshot["cameraModeAverageFps"] = selectedCameraMode.AverageFrameRate.ToString(CultureInfo.InvariantCulture);
                snapshot["cameraModeMaximumFps"] = selectedCameraMode.MaximumFrameRate.ToString(CultureInfo.InvariantCulture);
                snapshot["cameraModeBitCount"] = selectedCameraMode.BitCount.ToString(CultureInfo.InvariantCulture);
            }

            lock (settingsFileLock) cachedSettings = snapshot;
        }

        private static void CaptureControls(Control root, Dictionary<string, string> snapshot)
        {
            foreach (Control control in root.Controls)
            {
                if (control is TextBox) snapshot["text:" + control.Name] = control.Text ?? string.Empty;
                else if (control is CheckBox) snapshot["check:" + control.Name] = ((CheckBox)control).Checked.ToString();
                if (control.HasChildren) CaptureControls(control, snapshot);
            }
        }

        private void SaveSettingsImmediately()
        {
            try
            {
                if (!InvokeRequired) CaptureSettingsSnapshot();
                FlushCachedSettingsToDisk();
            }
            catch { }
        }

        private void FlushCachedSettingsToDisk()
        {
            Dictionary<string, string> snapshot;
            lock (settingsFileLock) snapshot = new Dictionary<string, string>(cachedSettings);
            if (snapshot.Count == 0) return;

            lock (settingsFileLock)
            {
                string path = SettingsFilePath;
                string directory = Path.GetDirectoryName(path);
                Directory.CreateDirectory(directory);
                string temporary = path + ".tmp";
                var document = new XDocument(new XElement("settings",
                    snapshot.OrderBy(pair => pair.Key).Select(pair =>
                        new XElement("setting", new XAttribute("key", pair.Key), pair.Value ?? string.Empty))));
                document.Save(temporary);

                if (File.Exists(path))
                {
                    try { File.Replace(temporary, path, null, true); }
                    catch
                    {
                        File.Copy(temporary, path, true);
                        File.Delete(temporary);
                    }
                }
                else File.Move(temporary, path);
            }
        }

        private Dictionary<string, string> LoadSettingsFromDisk()
        {
            try
            {
                string path = SettingsFilePath;
                if (!File.Exists(path)) return new Dictionary<string, string>();
                return XDocument.Load(path).Root.Elements("setting")
                    .Where(element => element.Attribute("key") != null)
                    .GroupBy(element => (string)element.Attribute("key"))
                    .ToDictionary(group => group.Key, group => group.Last().Value);
            }
            catch { return new Dictionary<string, string>(); }
        }
    }
}
