# Stimulatrix

Stimulatrix is a Windows Forms application for automated multiwell-plate imaging, electrical stimulation, XY positioning, and synchronized shaker control. It supports three 12-well plate layouts, selectable rows and wells, repeat acquisitions, two camera views, and per-frame scientific timing output.

## Main features

- Select individual wells, complete rows, or complete plates for acquisition.
- Control a GRBL-based XY stage and Z-axis shaker over serial connections.
- Configure six electrical-stimulation channels (two rows on each of three plates), including optional pulse trains.
- Send stimulation commands to the Arduino Uno using the original write-only serial protocol; local indicators show the software's requested schedule and do not represent controller acknowledgements.
- Select a DirectShow camera mode by its advertised resolution and frame rate.
- Preserve every captured frame without duplication and calculate the AVI frame rate from the measured capture interval.
- Record exact UTC and monotonic timestamps for downstream analysis.
- Save and restore the most recent application settings.

## Recording and timing

During video acquisition, the camera callback timestamps each frame and places it in a bounded RAM queue. A spool worker writes the accepted raw frames to a temporary sequential file while capture continues. After capture, one FFV1 encoder assembles the AVI; for plate runs, assembly of a completed well can overlap capture of the next well. Successful finalization removes temporary spool files. The AVI frame rate is calculated from measured capture timing. Because a constant-rate AVI cannot represent irregular frame intervals, `acquisition_timing.csv` remains authoritative for scientific timing.

In addition to the image or AVI files, each full acquisition produces exactly two metadata files:

- `imaging_parameters.txt` — requested imaging, stage, shaker, acquisition settings, plus the measured result and quality counters for every recording.
- `acquisition_timing.csv` — exact frame index, source index, UTC timestamp, elapsed time, interval, estimated missing-frame count, and measured FPS for every recorded well in one table.

At the start of each acquisition round, the application sends a stimulation stop command, moves the stage home, then restarts all six stimulation channels in order using their current UI settings before imaging. The restart timestamps are recorded in `imaging_parameters.txt`; frame UTC timestamps are recorded in `acquisition_timing.csv`. This is software-level synchronization over serial commands, not a hardware camera trigger.

## Licence, attribution, and citation

Stimulatrix is licensed under the [GNU General Public License v3.0 only](LICENSE).
© 2026 ETH Zurich. See [NOTICE.md](NOTICE.md), [AUTHORS.md](AUTHORS.md), [CITATION.cff](CITATION.cff), [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), and [DEPENDENCY_PROVENANCE.md](DEPENDENCY_PROVENANCE.md).

If you use Stimulatrix in research, please cite the software using the repository's GitHub **Cite this repository** entry and the manuscript *Stimulatrix: An open-source automated platform for high-throughput functional characterization of engineered contractile tissues*. The acknowledgement/citation request complements, but does not replace, the legal licence terms.

## Requirements

- Windows with .NET Framework 4.7.2
- Visual Studio 2022 with .NET desktop development tools, or compatible MSBuild tooling
- x86 build target (required by the bundled Accord FFmpeg native libraries)
- DirectShow-compatible cameras
- GRBL-compatible motion controller
- Compatible serial stimulation controller

The matching Arduino Uno sketch and serial protocol are documented in [`firmware/`](firmware/README.md). The application sends newline-terminated stimulation commands and does not query status or wait for acknowledgements.

NuGet dependencies are declared in `XYImagerWinForms/packages.config` and are restored during development; the `packages/` directory is intentionally not committed.

## Build

1. Clone the repository.
2. Open `XYImagerWinForms.sln` in Visual Studio.
3. Restore NuGet packages.
4. Select `Release` and `x86`.
5. Build the solution.

The executable and required runtime libraries will be placed in:

```text
XYImagerWinForms/bin/x86/Release/
```

For distribution, package the complete Release directory rather than the EXE alone because the Accord, AForge, and FFmpeg DLLs are required at runtime.

Release tooling is in [`release/`](release/README.md). Generated ZIP files are placed under ignored `artifacts/`; freeze a publication release with a reviewed commit, annotated version tag, ZIP checksum, and GitHub Release.

See [CONTRIBUTING.md](CONTRIBUTING.md) before submitting changes.

## Initial setup

1. Select and connect the motor-controller serial port.
2. Select and connect the stimulation-controller serial port.
3. Select distinct well and overview cameras.
4. Open **Mode...** and choose the required well-camera mode.
5. Choose a recording folder and acquisition duration.
6. Verify stage coordinates, stimulation outputs, exposure, frame delivery, and timing with the actual laboratory hardware before collecting experimental data.

Settings are stored locally under `%LOCALAPPDATA%\ETH Zuerich\XYImagerWinForms` and are not committed to this repository.

## Safety and scientific use

This software controls laboratory hardware. Validate stage limits, zero positions, emergency-stop behavior, stimulation outputs, camera timing, and shaker motion before unattended operation. Software timestamps describe PC-side events; they are not a substitute for independent electrical, optical, or mechanical measurements when those tolerances matter.
