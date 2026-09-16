# Dependency provenance

The application uses the NuGet packages declared in `XYImagerWinForms/packages.config`. These SHA-256 values were calculated from the locally restored `.nupkg` files used for the 1.0.0 preparation on 2026-09-14.

| Package archive | Bytes | SHA-256 |
|---|---:|---|
| `Accord.3.8.0.nupkg` | 1,027,320 | `9bfe7d078c6feeee2727ebb0c4de6e03f9c44885d47624caa3bc3e5acb6fc6cf` |
| `Accord.Video.3.8.0.nupkg` | 230,470 | `c550a080d19931aa2dd04693f900c016132231bbc2d1ad4b4f63c814cc16fb6e` |
| `Accord.Video.FFMPEG.3.8.0.nupkg` | 15,846,876 | `d21c3e39b97205d522554b717977e2d6e4bd73528c37c5305302c042247a0313` |
| `AForge.2.2.5.nupkg` | 27,665 | `0795462abcfff94e1347cc8500a82edfaa6e0367a8fc11d1a854949764b47861` |
| `AForge.Video.2.2.5.nupkg` | 28,624 | `d6adfef653e8469b0fdb4eed54501185b11788bd2e952ee3c1223b18d95a7c5e` |
| `AForge.Video.DirectShow.2.2.5.nupkg` | 69,259 | `0049bcf3e448689c238ae60522fa13956a58ad67a086a18af414b2d36939acec` |

These hashes establish the identity of the restored package archives. The generated
release manifest separately records the exact managed and native DLLs included in
each Windows package.
