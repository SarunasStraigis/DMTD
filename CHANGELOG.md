# Changelog

All notable changes to PhaseLab are documented here. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [1.1.0] - 2026-12-11

### Added

- **UI:** Theme selector (`System`, `Light`, `Dark`) in the shell toolbar with persistence in `%AppData%\PhaseLab\settings.json` (`theme`) and native Windows 10/11 title bar color syncing via DWM.
- **Jitter:** Manually editable calibration constants (`Vpp (FS)` and `Kpd (FS/rad)` kept synchronized via $K_{\text{pd}} = V_{\text{pp}} / 2$) with `Measured` / `Manual` / `Not set` badge and `Clear` button.
- **Jitter:** FFT & phase-noise analysis suite — selectable `Magnitude (dBFS)` / `Phase Noise L(f) (dBc/Hz)` display mode, toggleable `X: Linear` / `X: Log` frequency axis with decade ticks and minor gridlines, selectable window functions (`Hann`, `Blackman-Harris`, `Flat-Top`), power-domain spectral averaging (`1×`–`64×`), `Max Hold` envelope, `Reference` / noise-floor capture with optional power subtraction, `50 Hz` / `60 Hz` mains harmonic markers, per-decade jitter budget breakdown, top discrete spur finder, live mouse-hover frequency/level/cumulative-jitter readout, and invariant-culture CSV + PNG chart export.
- **DMTD:** Continuous `Auto: On/Off` autoscale toggle above the phase plot and `refFrequencyHz` field in REST API snapshots.
- **Testing & CI:** Added `PhaseLab.Api.Tests` and expanded unit test coverage to 62 tests across `Dmtd.Core.Tests`, `JitterMeasurement.Core.Tests`, and `PhaseLab.Api.Tests`; CI and release workflows now build and run tests on `.NET 10`.

### Changed

- **Platform:** Upgraded all projects and CI/release workflows from `.NET 8` to `.NET 10` (`net10.0` / `net10.0-windows10.0.19041.0`) and `Microsoft.Data.Sqlite` `10.0.16`.
- **UI:** Unified the top shell bar to host module capture controls inline beside the mode selector, moved the app version to the window title bar, and organized Jitter FFT controls into a single-row toolbar with themed `Ref`, `Options`, and `Export` menus.
- **DMTD:** Upgraded differential phase estimation to complex differential IQ ($Z_A Z_B^*$) with zero-allocation demodulation, Hann-windowed log-parabolic FFT peak estimation, circular phase statistics, 16/24/32-bit PCM & `WAVEFORMATEXTENSIBLE` decoding, and streaming background CSV export.
- **Jitter:** Aligned unit labels to normalized full-scale (`FS`, `mFS`, `dBFS`), moved FFT/Welch DSP onto a single-flight background task, and dynamically sized Welch segments (`16..65,536`) for low-frequency resolution.
- **API:** Added cross-module capture exclusivity (`409 Conflict` when another module is capturing), structured JSON error middleware (`499`/`500`), timeout-protected UI marshaling, and typed OpenAPI `oneOf` snapshot schemas.

### Fixed

- **API:** Fixed DMTD `POST /capture/start` returning `409` due to async startup race (`StartCaptureAsync`) and handled API port conflicts gracefully with a toolbar warning instead of failing startup.
- **Jitter:** Fixed $K_{\text{pd}}$ degree conversion (`vpk * Math.PI / 180`), clipped calibration rejection with robust outlier-trimmed `Vpp`, Hann coherent gain in magnitude spectrum, Welch PSD Nyquist bin, `IntegrationBand.Clamp` when `lowHz > Nyquist`, thread-safe `AudioRingBuffer.Resize`, and crossed-out `"Integrated jitter (fs)"` right-axis label in ScottPlot 5.
- **Persistence & Concurrency:** Fixed locale-dependent CSV decimal formatting across DMTD & Jitter exports, aligned JSON settings casing to camelCase (case-insensitive read) with atomic temp-file writes, enabled SQLite WAL mode with drain-on-dispose, disposed WASAPI COM handles, and fixed WPF theme subscription leaks and unvalidated numeric inputs.

## [1.0.9] - 2026-06-05

### Changed

- **DMTD:** New **Logging** side tab with disk logging settings and CSV export (session, retention period, or custom date range).
- **DMTD:** Configuration **Apply** button beside the section header; restarts capture when applied while capturing.

### Fixed

- **DMTD:** Log session now starts on Start, Apply restart, and Reset; export row count refreshes on a background thread with flush-before-read.
- **DMTD:** Thread-safe phase history database, integrity check on export/repair, and **Repair log database** action in the Logging tab.
- **DMTD:** Capture stop/start drains the block queue and waits for the DSP worker to exit (fixes intermittent NullReference on Apply/Start and UI freeze on Start).
- **API:** DMTD action URLs use single-segment ids (`phase-zero-set`, `phase-zero-clear`, `session-reset`); slash ids such as `phase-zero/set` returned 404.

### Added

- **DMTD:** `PhaseHistoryStore` unit tests.

## [1.0.6] - 2026-06-04

### Fixed

- **DMTD:** DSP and block sizing now use the actual WASAPI capture sample rate when it differs from the rate selected in the app.
- **Jitter:** On capture rate mismatch, settings sync to the actual rate for analysis.

### Changed

- **Capture:** Sample rate combo reflects a request to the device; an orange warning appears when it differs from the Windows mix format. Status shows effective capture rate. Selecting a device defaults the combo to the device mix rate when listed.

## [1.0.5] - 2026-06-04

### Fixed

- **UI:** ComboBox closed-state text invisible in dark mode; custom template now applies theme foreground correctly.
- **UI:** ComboBox click target and text clipping (full control opens dropdown; selection no longer hidden beside arrow).

### Changed

- **DMTD:** Single main view with phase plot and live channel waveform; channel metrics (beat, RMS, phase) under phase chart. Right panel uses Session / Configuration tabs. Removed Live checkbox and top-level Channels tab; channel plot always updates while capturing.
- **DMTD:** Compact Session action buttons (2×2 grid).
- **UI:** Side panel tab headers styled as segmented control; selected tab uses accent highlight for clearer state.

## [1.0.4] - 2026-06-04

### Fixed

- **Jitter:** Welch PSD normalization for integrated jitter was ~100× too low versus time-domain RMS on wideband noise. Scaling now matches scipy `welch(..., scaling='density')` with Hann window energy correction and proper one-sided density factors.

### Added

- **Jitter:** `JitterMeasurement.Core.Tests` — Parseval checks (white noise, single tone) and `IntegrationBand` Nyquist clamp tests.
- **Jitter:** Integration limits capped at Nyquist during analysis; hero title and FFT markers use the effective band.
- **Jitter:** Tooltips on integration fields and metrics explaining integrated (√∫ PSD over band) vs full-window RMS.

### Changed

- **DMTD:** Demodulation simplified to Block IQ only (removed PLL demod and Block IQ+LPF path); golden vectors and settings updated accordingly.
- **Jitter:** Integrated jitter is the primary metric; cumulative integrated jitter on FFT (right axis); Refresh devices button; corrected time-axis decimation for plots; autoscale toggle row above charts.

## [1.0.3] - 2026-05-29

### Added

- Application version shown in the shell toolbar.

### Changed

- DMTD and Jitter module UI: channel beat frequency, RMS, and phase metrics; status text during capture; layout cleanup.

## [1.0.0] - 2026-05-29

### Added

- PhaseLab Windows desktop shell with DMTD and Jitter modules (.NET 8).
- Velopack installer, GitHub Actions release workflow, and startup update check.
- Localhost REST API for module snapshots (see [docs/API.md](docs/API.md)).
