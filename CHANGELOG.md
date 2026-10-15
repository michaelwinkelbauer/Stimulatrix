# Changelog

## Unreleased — 2026-10-14

- Restart all six stimulation channels from their current UI settings at the start of every acquisition round, and record the restart timestamps with the acquisition metadata.
- Queue every XY jog click and execute the moves in order.
- Capture and timestamp frames into a bounded RAM queue and sequential raw spool, then assemble lossless FFV1 AVIs with one encoder. Later well acquisition can overlap assembly of a completed recording.
- Report actual encoded file size and data rate, preserve per-frame timing in one acquisition-level CSV, and remove temporary spool files after successful assembly.
- Restore write-only stimulation-controller communication: connection opens the port, commands are sent without ACK or STATUS handshakes, and indicators do not claim controller confirmation.
