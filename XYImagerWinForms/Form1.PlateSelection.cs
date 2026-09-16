using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace XYImagerWinForms
{
    public partial class Form1
    {
        private static readonly string[] PlateRows = { "A", "B", "C" };
        private static readonly string[] PlateColumns = { "1", "2", "3", "4" };

        private void InitializePlateSelectionControls()
        {
            CompactPlateLayoutsForSelectionButtons();
            InitializePlateSelectionControls(1, groupBoxPlate1);
            InitializePlateSelectionControls(2, groupBoxPlate2);
            InitializePlateSelectionControls(3, groupBoxPlate3);
        }

        private void CompactPlateLayoutsForSelectionButtons()
        {
            foreach (GroupBox groupBox in new[] { groupBoxPlate1, groupBoxPlate2, groupBoxPlate3 })
            {
                if (groupBox == null || groupBox.Tag as string == "compact-plate-layout") continue;

                int oldClientHeight = Math.Max(1, groupBox.ClientSize.Height);
                groupBox.Height = Math.Max(1, groupBox.Height - 38);
                double verticalScale = groupBox.ClientSize.Height / (double)oldClientHeight;

                foreach (Control control in groupBox.Controls)
                {
                    if (!(control is CheckBox) && !(control is Button)) continue;
                    control.Top = (int)Math.Round(control.Top * verticalScale);
                }

                groupBox.Tag = "compact-plate-layout";
            }
        }

        private void InitializePlateSelectionControls(int plate, GroupBox groupBox)
        {
            if (groupBox == null || tabPageWells.Controls[SelectionButtonName(plate, null)] != null) return;

            foreach (string row in PlateRows) AddPlateSelectionButton(groupBox, plate, row);
            AddPlateSelectionButton(groupBox, plate, null);

            foreach (CheckBox checkBox in GetPlateCheckBoxes(plate, groupBox))
                checkBox.CheckedChanged += (sender, args) => UpdatePlateSelectionButtons(plate, groupBox);

            UpdatePlateSelectionButtons(plate, groupBox);
        }

        private void AddPlateSelectionButton(GroupBox groupBox, int plate, string row)
        {
            bool isWholePlate = string.IsNullOrEmpty(row);
            CheckBox rowAnchor = isWholePlate
                ? null
                : GetPlateCheckBoxes(plate, groupBox)
                    .FirstOrDefault(checkBox => checkBox.Name.EndsWith(row + "1", StringComparison.Ordinal));

            int buttonLeft = isWholePlate
                ? groupBox.Right - 100
                : groupBox.Left + rowAnchor.Left - 2;

            var button = new Button
            {
                Name = SelectionButtonName(plate, row),
                Tag = row ?? string.Empty,
                Location = new Point(buttonLeft, groupBox.Bottom + 4),
                Size = new Size(isWholePlate ? 94 : 46, 26),
                Font = new Font("Microsoft Sans Serif", 8F, FontStyle.Bold),
                BackColor = Color.FromArgb(255, 128, 128),
                ForeColor = Color.FromArgb(30, 30, 30),
                FlatStyle = FlatStyle.Standard,
                UseVisualStyleBackColor = false,
                AccessibleName = isWholePlate
                    ? "Toggle every well on this plate"
                    : "Toggle row " + row + " on this plate"
            };

            button.Click += (sender, args) => TogglePlateSelection(plate, groupBox, (sender as Button)?.Tag as string);
            tabPageWells.Controls.Add(button);
            button.BringToFront();
        }

        private void TogglePlateSelection(int plate, GroupBox groupBox, string requestedRow)
        {
            CheckBox[] checkBoxes = string.IsNullOrEmpty(requestedRow)
                ? GetPlateCheckBoxes(plate, groupBox).ToArray()
                : GetPlateCheckBoxes(plate, groupBox)
                    .Where(checkBox => IsCheckBoxInRow(checkBox, requestedRow))
                    .ToArray();

            bool select = checkBoxes.Any(checkBox => !checkBox.Checked);
            foreach (CheckBox checkBox in checkBoxes) checkBox.Checked = select;
            UpdatePlateSelectionButtons(plate, groupBox);
        }

        private IEnumerable<CheckBox> GetPlateCheckBoxes(int plate, GroupBox groupBox)
        {
            string prefix = plate == 1 ? "checkBox" : "checkBoxP" + plate;
            foreach (string row in PlateRows)
            {
                foreach (string column in PlateColumns)
                {
                    Control[] found = groupBox.Controls.Find(prefix + row + column, true);
                    if (found.Length > 0 && found[0] is CheckBox checkBox) yield return checkBox;
                }
            }
        }

        private static bool IsCheckBoxInRow(CheckBox checkBox, string row)
        {
            return PlateColumns.Any(column => checkBox.Name.EndsWith(row + column, StringComparison.Ordinal));
        }

        private static bool IsPlateRowSelected(IEnumerable<CheckBox> checkBoxes, string row)
        {
            return checkBoxes.Where(checkBox => IsCheckBoxInRow(checkBox, row)).All(checkBox => checkBox.Checked);
        }

        private void UpdatePlateSelectionButtons(int plate, GroupBox groupBox)
        {
            CheckBox[] checkBoxes = GetPlateCheckBoxes(plate, groupBox).ToArray();
            foreach (string row in PlateRows)
            {
                Button button = tabPageWells.Controls[SelectionButtonName(plate, row)] as Button;
                if (button == null) continue;

                bool selected = IsPlateRowSelected(checkBoxes, row);
                button.Text = (selected ? "✓ " : "× ") + row;
                StylePlateSelectionButton(button, selected);
            }

            Button allButton = tabPageWells.Controls[SelectionButtonName(plate, null)] as Button;
            if (allButton == null) return;

            bool wholePlateSelected = checkBoxes.All(checkBox => checkBox.Checked);
            allButton.Text = (wholePlateSelected ? "✓ " : "× ") + "Full plate";
            StylePlateSelectionButton(allButton, wholePlateSelected);
        }

        private static string SelectionButtonName(int plate, string row)
        {
            return "buttonSelectPlate" + plate + (row ?? "All");
        }

        private static void StylePlateSelectionButton(Button button, bool selected)
        {
            button.FlatStyle = FlatStyle.Standard;
            button.UseVisualStyleBackColor = false;
            button.BackColor = selected ? Color.FromArgb(128, 255, 128) : Color.FromArgb(255, 128, 128);
        }

        private List<(int plate, int row, int col, string name)> GetSelectedWellsForCurrentMode()
        {
            List<(int plate, int row, int col, string name)> all = GetSelectedWellsAllPlates();
            return IsSinglePlateMode() ? all.Where(well => well.plate == 1).ToList() : all;
        }

        private List<(int plate, int row, int col, string name)> GetSelectedWellsAllPlates()
        {
            var selected = new List<(int plate, int row, int col, string name)>();
            AddSelectedWellsFromPlate(1, groupBoxPlate1, selected);
            AddSelectedWellsFromPlate(2, groupBoxPlate2, selected);
            AddSelectedWellsFromPlate(3, groupBoxPlate3, selected);
            return selected;
        }

        private void AddSelectedWellsFromPlate(
            int plateIndex,
            GroupBox plateGroup,
            ICollection<(int plate, int row, int col, string name)> selected)
        {
            if (plateGroup == null) return;

            for (int row = 0; row < rowLabels.Length; row++)
            {
                for (int col = 0; col < colLabels.Length; col++)
                {
                    string prefix = plateIndex == 1 ? "checkBox" : "checkBoxP" + plateIndex;
                    string checkBoxName = prefix + rowLabels[row] + colLabels[col];
                    Control[] found = plateGroup.Controls.Find(checkBoxName, true);
                    if (found.Length == 0 || !(found[0] is CheckBox checkBox) || !checkBox.Checked) continue;

                    string wellName = string.Format("P{0}_{1}-{2}", plateIndex, rowLabels[row], colLabels[col]);
                    selected.Add((plateIndex, row, col, wellName));
                }
            }
        }

        private double GetPlateOffsetX(int plateIndex)
        {
            return plateIndex >= 1 && plateIndex <= plateOffsetX.Length ? plateOffsetX[plateIndex - 1] : 0.0;
        }

        private double GetPlateOffsetY(int plateIndex)
        {
            return plateIndex >= 1 && plateIndex <= plateOffsetY.Length ? plateOffsetY[plateIndex - 1] : 0.0;
        }

        private static List<(int plate, int row, int col, string name)> SortWellsForAcquisition(
            IEnumerable<(int plate, int row, int col, string name)> wells)
        {
            return wells.OrderBy(well => well.plate).ThenBy(well => well.row).ThenBy(well => well.col).ToList();
        }
    }
}
