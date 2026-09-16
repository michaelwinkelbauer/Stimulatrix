# Release workspace

This directory contains version-controlled release tooling. Generated packages are written to the ignored `artifacts/` directory so binaries are attached to a GitHub Release rather than committed to the source tree.

A frozen release consists of all four items:

1. a reviewed Git commit;
2. an annotated Git tag such as `v1.0.0`;
3. the generated Windows ZIP and its SHA-256 checksum;
4. a GitHub Release created from the same tag, with the ZIP and checksum attached.

The Windows ZIP also contains the matching Arduino Uno stimulation-controller
firmware. Upload that bundled sketch before using handshake-enabled builds.

Run from PowerShell after building `Release|x86`:

```powershell
.\release\Build-ReleasePackage.ps1 -Version 1.0.0 -SkipBuild
```

Omit `-SkipBuild` on a machine where MSBuild is available on `PATH` and NuGet packages have already been restored.
