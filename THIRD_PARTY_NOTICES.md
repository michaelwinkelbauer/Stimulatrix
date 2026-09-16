# Third-party notices

Stimulatrix depends on the packages below. They remain governed by their own licences; the Stimulatrix licence does not replace those terms.

| Component | Version | Licence indicated by upstream/package metadata | Use in Stimulatrix |
|---|---:|---|---|
| Accord | 3.8.0 | LGPL-2.1-or-later | Rational frame-rate support |
| Accord.Video | 3.8.0 | LGPL-2.1-or-later | Video abstractions |
| Accord.Video.FFMPEG | 3.8.0 | GPL | MPEG-4 AVI encoding and FFmpeg interop |
| AForge | 2.2.5 | LGPL-3.0 | Base video types |
| AForge.Video | 2.2.5 | LGPL-3.0 | Camera frame events |
| AForge.Video.DirectShow | 2.2.5 | LGPL-3.0 | Windows DirectShow camera access |
| FFmpeg native libraries supplied with Accord.Video.FFMPEG | Accord package build | GPL-enabled FFmpeg build | Native video encoding runtime |

The package versions are fixed in `XYImagerWinForms/packages.config`. The GNU GPL v3 text is provided in the root `LICENSE`; LGPL texts are preserved under `THIRD_PARTY_LICENSES`.

## Binary distributions

A downloadable Windows package includes third-party DLLs. Their copyright and
licence notices remain applicable, including the GPL/LGPL source and relinking
requirements associated with the distributed build.

Upstream references:

- Accord.NET: https://github.com/accord-net/framework
- AForge.NET: https://github.com/andrewkirillov/AForge.NET
- FFmpeg licensing: https://ffmpeg.org/legal.html
- GNU licences: https://www.gnu.org/licenses/

This inventory describes the dependencies distributed with Stimulatrix and is not
legal advice.
