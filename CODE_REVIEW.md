# PhaseLab / DMTD — Project Review & Issue Tracker

Review notes from full codebase inspection (`PhaseLab.slnx`, v1.0.9). Check off items as they are resolved.

---

## 1. Critical / Broken Behavior & Regressions

- [x] **DMTD REST API `capture/start` always fails with HTTP 409 (v1.0.9 regression)**
  - **Where:** [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L704-L765), [DmtdApiModule.cs](Dmtd.Module/Api/DmtdApiModule.cs#L98-L102), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L883-L891), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L628-L634)
  - **Cause:** `DmtdViewModel.StartCapture()` starts capture asynchronously (`Task.Run(...).ContinueWith(Dispatcher.BeginInvoke(...))`) and returns immediately with `IsCapturing == false` and `StatusText == "Starting capture..."`. `DmtdApiModule.StartCapture()` checks `_viewModel.IsCapturing` synchronously and throws `ModuleApiException("Starting capture...", 409)`.
  - **Related races:** `ApplyConfig()` checks `if (IsCapturing)` right after `StartCapture()` (always false), and `Deactivate()` checks `if (IsCapturing)` without cancelling an in-flight start when switching modes or exiting.
  - **Resolution:** Added awaitable/cancellable `DmtdViewModel.StartCaptureAsync` (with generation guard + CTS cancellation on Stop/Deactivate/Apply), migrated `IMeasurementApiModule.StartCaptureAsync` & `PhaseLabApiHost` to async, and updated `DmtdApiModule` to await via `Dispatcher.InvokeAsync(...).Task.Unwrap()`.

- [x] **CSV export breaks on comma-decimal Windows locales**
  - **Where:** [PhaseHistoryStore.cs](Dmtd.Core/PhaseHistoryStore.cs#L123), [PhaseHistoryStore.cs](Dmtd.Core/PhaseHistoryStore.cs#L169)
  - **Cause:** `ExportCsv()` and `Repair()` format doubles using the current thread culture instead of `CultureInfo.InvariantCulture`. On locales using `,` as the decimal separator (e.g. `lt-LT`, `de-DE`), floats inject extra commas and corrupt CSV columns.
  - **Resolution:** Formatted CSV rows with `FormattableString.Invariant(...)` in both `ExportCsv()` and `Repair()`, guarded empty directory paths in constructor, and added a `lt-LT` culture regression test in `PhaseHistoryStoreTests`.

- [x] **Settings JSON casing mismatch breaks documented configuration**
  - **Where:** [ShellSettingsStore.cs](PhaseLab.Shell/Services/ShellSettingsStore.cs#L15), [DmtdSettingsStore.cs](Dmtd.Core/DmtdSettingsStore.cs#L9-L13), [SettingsStore.cs](JitterMeasurement.Module/Services/SettingsStore.cs#L9), [MainWindow.xaml.cs](PhaseLab.Shell/MainWindow.xaml.cs#L66), [README.md](README.md#L40), [docs/API.md](docs/API.md#L17-L23), [docs/DMTD_PYTHON_INTEGRATION.md](docs/DMTD_PYTHON_INTEGRATION.md#L305-L318)
  - **Cause:** Stores serialize/deserialize case-sensitive PascalCase (`ApiEnabled`, `ApiPort`, `RefFrequency`), while docs and UI messages tell users/scripts to use camelCase (`apiEnabled`, `apiPort`, `refFrequency`). Hand-edited camelCase keys are silently ignored by `System.Text.Json`.
  - **Resolution:** Configured `PropertyNamingPolicy = JsonNamingPolicy.CamelCase` and `PropertyNameCaseInsensitive = true` across `ShellSettingsStore`, `DmtdSettingsStore` (with camelCase enum converter), and Jitter's `SettingsStore`, validated `ApiPort`, and added round-trip + legacy PascalCase tests in `DmtdSettingsStoreTests`.

- [x] **App crashes on startup if API port is in use (or second instance launched)**
  - **Where:** [App.xaml.cs](PhaseLab.Shell/App.xaml.cs#L17-L29), [App.xaml.cs](PhaseLab.Shell/App.xaml.cs#L57-L77)
  - **Cause:** `await StartApiHostAsync(settings)` runs in `async void OnStartup` with no `try/catch` and no single-instance check. Port conflicts on `8787` crash the process before `MainWindow` is shown.
  - **Resolution:** Disposed failed Kestrel app cleanly in `PhaseLabApiHost.StartAsync`, caught API startup errors in `App.StartApiHostAsync`, and surfaced a non-fatal toolbar warning and diagnostic dialog in `MainWindow`.

- [x] **Jitter ring buffer is never resized when `TimeWindowMs` or `SampleRate` changes**
  - **Where:** [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs#L45-L46), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs#L565-L568)
  - **Cause:** `_ringBuffer` is `readonly` and allocated once in the constructor. `RebuildRingBuffer()` only calls `_ringBuffer.Clear()`, silently capping the analysis window to the initial capacity until app restart.
  - **Resolution:** Added thread-safe `AudioRingBuffer.Resize(int)`, wired `MainViewModel.RebuildRingBuffer` with clamped bounds to resize on rate/window changes and capture start, and added `AudioRingBufferTests`.

---

## 2. DSP & Measurement Accuracy

- [x] **Wrong unit formula for `KpdVPerDeg` (latent; currently unused in jitter calculation)**
  - **Where:** [CalibrationService.cs](JitterMeasurement.Core/CalibrationService.cs#L23), [CalibrationService.cs](JitterMeasurement.Core/CalibrationService.cs#L66)
  - **Resolution:** Changed `vpk * (180.0 / Math.PI)` to `vpk * (Math.PI / 180.0)` and added `CalibrationServiceTests`.

- [x] **Welch PSD Nyquist bin dropped & wrong one-sided factor on bin `N/2 - 1`**
  - **Where:** [SignalProcessor.cs](JitterMeasurement.Core/SignalProcessor.cs#L165-L205)
  - **Resolution:** Updated `ComputeWelchPsd` to `half = fftSize / 2 + 1` so DC (`0`) and Nyquist (`fftSize / 2`) both get factor `1.0` and all interior bins get `2.0`. Added Nyquist bin length test.

- [x] **Magnitude FFT display lacks Hann coherent gain compensation**
  - **Where:** [SignalProcessor.cs](JitterMeasurement.Core/SignalProcessor.cs#L100-L120)
  - **Resolution:** Normalized by `windowSum` (`2.0 / windowSum` for interior bins, `1.0 / windowSum` for DC and Nyquist with `half = fftSize / 2 + 1`). Added exact tone amplitude test (`-6.02 dBFS` for `0.5` peak sine).

- [x] **Welch `segmentLength` hard-capped at `4096` blinds low-frequency jitter integration**
  - **Where:** [JitterAnalyzer.cs](JitterMeasurement.Core/JitterAnalyzer.cs#L43-L53), [AppSettings.cs](JitterMeasurement.Core/Models/AppSettings.cs#L9)
  - **Resolution:** Replaced the 4096 cap with dynamic `ChooseWelchSegmentLength(int)` (`16..65,536`, power-of-2 $\le N/2$, never exceeding `samples.Length`). Added tests for low-frequency 15 Hz resolution on 500 ms windows and short 128-sample windows.

- [x] **`IntegrationBand.Clamp` allows `low > high` when `lowHz > nyquist`**
  - **Where:** [IntegrationBand.cs](JitterMeasurement.Core/IntegrationBand.cs#L17-L18)
  - **Resolution:** Clamped `low = Math.Clamp(lowHz, 0, nyquist)` and `high = Math.Clamp(highHz, low, nyquist)` with regression tests in `IntegrationBandTests`.

- [x] **Jitter calibration outlier sensitivity, clipped calibration acceptance, and voltage labeling**
  - **Where:** [CalibrationService.cs](JitterMeasurement.Core/CalibrationService.cs#L53), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs#L464-L475), [JitterApiModule.cs](JitterMeasurement.Module/Api/JitterApiModule.cs#L124-L143), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs#L75)
  - **Resolution:** Added lightly trimmed peak-to-peak `SignalProcessor.ComputeRobustVpp` (0.2% per tail for $n \ge 500$), rejected invalid/clipping calibrations via `TryCalibrateNow()` in both UI and REST API, and updated plot/metric labels to honest normalized full-scale units (`FS`, `mFS`, `dBFS`).

- [x] **DMTD independent per-channel unwrapping causes spurious $\pm 2\pi$ phase slips**
  - **Where:** [DmtdProcessor.cs](Dmtd.Core/DmtdProcessor.cs#L101-L157), [DspUnwrapState.cs](Dmtd.Core/DspUnwrapState.cs)
  - **Resolution:** Computed differential phase directly from the complex conjugate IQ product $Z_A Z_B^*$ and unwrapped differential phase directly (with `PrevRawDiff`/`UnwrapOffsetDiff` in `DspUnwrapState` and fused zero-allocation IQ loop). Verified against golden vectors and added half-integer cycles/block regression test.

- [x] **DMTD FFT beat estimator: unwindowed, uninterpolated, 20 Hz floor, unconditional guided lock**
  - **Where:** [DmtdProcessor.cs](Dmtd.Core/DmtdProcessor.cs#L247-L370)
  - **Resolution:** Upgraded `EstimateFrequency` to DC-removed Hann-windowed radix-2 FFT with log-magnitude parabolic bin interpolation, dynamic low-frequency floor ($\max(1\text{ Hz}, 2 f_s / N)$), and guided-peak prominence check ($\ge 20\%$ of broadband peak) to re-acquire after large jumps. Added unit tests for off-bin refinement, `< 20 Hz` beat, `FreqSource.AvgAb`, and frequency jumps.

- [x] **Linear mean/std dev on wrapped DMTD phase**
  - **Where:** [PhaseMath.cs](Dmtd.Core/PhaseMath.cs), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs), [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs)
  - **Resolution:** Added `PhaseMath.ComputeCircularMeanPs` and `PhaseMath.ComputeCircularStatsPs` and wired both `DmtdViewModel` and `DmtdView` moving-average plots to use circular statistics. Added wrap-boundary unit test.

- [x] **DMTD phase sign convention mismatch with docs**
  - **Where:** [DmtdProcessor.cs](Dmtd.Core/DmtdProcessor.cs#L95-L100), [docs/DMTD_PYTHON_INTEGRATION.md](docs/DMTD_PYTHON_INTEGRATION.md#L66)
  - **Resolution:** Documented the exact IF/RF sign convention (`arg(Z_A * conj(Z_B)) = φ_IF,B − φ_IF,A`, which equals `φ_RF,A − φ_RF,B` under high-side LO injection `f_LO > f_RF`) in both code XML docs and `DMTD_PYTHON_INTEGRATION.md` without breaking golden vectors or existing deployments.

- [x] **DMTD silent mono fallback & float-only audio format**
  - **Where:** [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs#L65-L106), [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs#L397-L485)
  - **Resolution:** Fail fast with a clear error when a device or stream has `< 2` channels, and added 32-bit IEEE float, 16/24/32-bit PCM, and `WaveFormatExtensible` decoding in `Deinterleave`.

---

## 3. Concurrency, Resource Lifecycle, Persistence & Performance

- [x] **Modules and SQLite `PhaseHistoryStore` are never disposed on app exit**
  - **Where:** [IMeasurementModule.cs](PhaseLab.UI/IMeasurementModule.cs), [App.xaml.cs](PhaseLab.Shell/App.xaml.cs#L41-L68), [DmtdMeasurementModule.cs](Dmtd.Module/DmtdMeasurementModule.cs), [JitterMeasurementModule.cs](JitterMeasurement.Module/JitterMeasurementModule.cs), [PhaseHistoryStore.cs](Dmtd.Core/PhaseHistoryStore.cs#L340-L435)
  - **Resolution:** Extended `IMeasurementModule : IDisposable`, implemented `Dispose()` on both modules (without lazily instantiating unused ViewModels during `Deactivate()`), converted `App.OnExit` to synchronously stop Kestrel and dispose all modules before shutdown, and updated `PhaseHistoryStore.WriterLoop`/`Dispose` to drain `_queue.GetConsumingEnumerable()` and dispose `_queue`. Added `Dispose_drains_all_queued_rows_before_closing` test.

- [x] **Thread-safety races across ViewModels, Views, and Capture**
  - **Where:** [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs), [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs)
  - **Resolution:** Locked `_phasePsHistory.Clear()` in `ResetPhaseSession()`, marshaled `_capture.ErrorOccurred` onto WPF `Dispatcher` in both ViewModels, switched `_uiRefreshScheduled` to `Interlocked.Exchange`, detached `_capture.SetHistoryStore(null)` before disposing `_history` in `RepairHistoryDatabase()`, and refactored `DmtdCaptureService` to use locked audio buffers, snapshotted settings, per-session bounded `BlockingCollection` (capacity 16, zero spin-loop), and isolated workers (eliminating `_shutdownFailed` bricking).

- [x] **UI-thread blocking in Jitter DSP and DMTD logging/export**
  - **Where:** [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs#L502-L545), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L940-L1150), [PhaseHistoryStore.cs](Dmtd.Core/PhaseHistoryStore.cs#L156-L190)
  - **Resolution:** Moved Jitter analysis to a single-flight background `Task.Run` posting snapshots back via `Dispatcher.BeginInvoke` (with generation guard), gated DMTD row-count refreshes to when the Logging tab is active (with 1 s throttle and filtered `SelectionChanged` source), and converted `DownloadLogCsvAsync` to stream directly to disk via `PhaseHistoryStore.ExportCsvToFile` on a background thread.

- [x] **Per-block LOH allocations in `DmtdProcessor` FFT**
  - **Where:** [DmtdProcessor.cs](Dmtd.Core/DmtdProcessor.cs#L322-L360)
  - **Resolution:** Reused instance scratch buffers (`_fftBuffer`, `_fftMag`) in `ComputeWindowedFft`, achieving zero steady-state per-block heap/LOH allocations across the entire DMTD DSP path. Added varying-block-size regression test.

- [x] **WASAPI COM object leaks (`MMDeviceEnumerator` / `MMDevice`)**
  - **Where:** [AudioDevices.cs](Dmtd.Module/Services/AudioDevices.cs), [AudioCaptureService.cs](JitterMeasurement.Module/Services/AudioCaptureService.cs), [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs), [WasapiCaptureFormat.cs](PhaseLab.UI/WasapiCaptureFormat.cs)
  - **Resolution:** Disposed all `MMDeviceEnumerator` and enumerated/active `MMDevice` COM wrappers cleanly with `using` and tracked `_captureDevice` disposal on stop/failure.

- [x] **SQLite & settings store durability**
  - **Where:** [PhaseHistoryStore.cs](Dmtd.Core/PhaseHistoryStore.cs), [DmtdSettingsStore.cs](Dmtd.Core/DmtdSettingsStore.cs), [ShellSettingsStore.cs](PhaseLab.Shell/Services/ShellSettingsStore.cs), [SettingsStore.cs](JitterMeasurement.Module/Services/SettingsStore.cs)
  - **Resolution:** Enabled SQLite `PRAGMA journal_mode=WAL; synchronous=NORMAL; busy_timeout=5000;`, replaced `Thread.Sleep(50)` in `WaitForPendingWrites` with a deterministic `TaskCompletionSource` flush barrier, and updated all three settings stores to perform atomic temp-file + `File.Move(..., overwrite: true)` writes.

---

## 4. UI / UX & REST API

- [x] **Theme switching breaks after switching modules**
  - **Where:** [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs)
  - **Resolution:** Moved `ThemeService.ThemeChanged` subscription to `Loaded` / `Unloaded` (re-applying plot chrome + series colors on load/theme change) in both views, and switched autoscale button border styling to `SetResourceReference`.

- [x] **Unvalidated numeric TextBoxes with `UpdateSourceTrigger=PropertyChanged`**
  - **Where:** [DmtdView.xaml](Dmtd.Module/Views/DmtdView.xaml), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs)
  - **Resolution:** Switched numeric TextBoxes to `UpdateSourceTrigger=LostFocus` across both views, added finite-value guards and range clamping in all ViewModel setters (with `OnPropertyChanged()` snapback when clamped), and stopped persisting `settings.json` on every keystroke.

- [x] **Minor UI & plot issues**
  - **Where:** [DmtdView.xaml](Dmtd.Module/Views/DmtdView.xaml), [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs), [WasapiCaptureFormat.cs](PhaseLab.UI/WasapiCaptureFormat.cs), [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs), [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [UpdateService.cs](PhaseLab.Shell/Services/UpdateService.cs)
  - **Resolution:** Added DMTD `PhaseAutoscaleButton` (persisted `PhaseContinuousAutoscale`) and a 10 Hz `DispatcherTimer` for smooth `ChannelPlot` updates while capturing; fixed `JitterView` right-axis autoscaling after calibration; added `SampleRateMismatchText.FormatKhz` (`44.1 kHz`, `88.2 kHz`, `176.4 kHz`); preserved the user's requested `settings.SampleRate` on mismatch instead of overwriting it; and surfaced a warning dialog in `UpdateService` when user-approved downloads/installs fail.

- [x] **REST API robustness & schema gaps**
  - **Where:** [UiDispatcher.cs](PhaseLab.UI/UiDispatcher.cs), [PhaseLabApiHost.cs](PhaseLab.Api.Host/PhaseLabApiHost.cs), [IMeasurementApiModule.cs](PhaseLab.Api/IMeasurementApiModule.cs), [DmtdSnapshotData.cs](Dmtd.Module/Api/DmtdSnapshotData.cs), [DmtdApiModule.cs](Dmtd.Module/Api/DmtdApiModule.cs), [JitterApiModule.cs](JitterMeasurement.Module/Api/JitterApiModule.cs), [docs/API.md](docs/API.md), [docs/DMTD_PYTHON_INTEGRATION.md](docs/DMTD_PYTHON_INTEGRATION.md)
  - **Resolution:** Extracted shared timeout-protected `UiDispatcher` (5 s / 15 s timeouts returning 503 if a modal dialog blocks the UI thread), added structured 500 JSON + 499 cancellation handling in `PhaseLabApiHost`, enforced cross-module capture exclusivity (409 if another module is already capturing), exposed `refFrequencyHz` in `DmtdSnapshotData`, and added `.Produces<T>()` + `SnapshotSchemaDocumentFilter` (`oneOf`) so `/openapi/v1.json` documents typed module snapshot payloads.

---

## 5. Architecture, Testing, CI & Hygiene

- [x] **CI skips `JitterMeasurement.Core.Tests`; Release runs no tests**
  - **Where:** [.github/workflows/ci.yml](.github/workflows/ci.yml#L27), [.github/workflows/release.yml](.github/workflows/release.yml#L35-L43)
  - **Resolution:** Updated `ci.yml` to run `dotnet test PhaseLab.slnx -c Release --no-build --verbosity normal` and added Restore + Build + Test steps to `release.yml` prior to publishing and packing.

- [x] **Thin test coverage**
  - **Where:** [Dmtd.Core.Tests/](Dmtd.Core.Tests/), [JitterMeasurement.Core.Tests/](JitterMeasurement.Core.Tests/), [PhaseLab.Api.Tests/](PhaseLab.Api.Tests/)
  - **Resolution:** Expanded solution coverage from 12 to 41 tests across 3 test projects (`Dmtd.Core.Tests`: 19, `JitterMeasurement.Core.Tests`: 16, `PhaseLab.Api.Tests`: 6), covering `FreqEstimator.FftPeak`, `FreqSource.AvgAb`, half-integer cycle zero-slip demodulation, circular stats, `DmtdSettingsStore`, `PhaseHistoryStore` locale/drain/streaming CSV, `CalibrationService`, `JitterAnalyzer`, `IntegrationBand`, `AudioRingBuffer`, and `PhaseLabApiHost` HTTP endpoints & OpenAPI schemas.

- [x] **Code duplication, ownership & cleanup**
  - **Where:** [PhaseLab.UI/](PhaseLab.UI/), [Dmtd.Core/AppDataPaths.cs](Dmtd.Core/AppDataPaths.cs), [Dmtd.Module/](Dmtd.Module/), [JitterMeasurement.Module/](JitterMeasurement.Module/), [PhaseLab.Shell/](PhaseLab.Shell/), [.gitignore](.gitignore)
  - **Resolution:**
    - Scoped `Dmtd.Core.AppDataPaths` strictly to DMTD and created shared `PhaseLab.UI.PhaseLabPaths` for Shell & Jitter settings paths.
    - Consolidated duplicated `AudioDeviceInfo`, `AudioDeviceEnumerator`, `AudioCaptureSampleRates.Standard` (`44.1/48/88.2/96/176.4/192 kHz`), `RelayCommand`, and `UiDispatcher` into `PhaseLab.UI` (deleting `Dmtd.Module/Services/AudioDevices.cs` and duplicate classes/methods).
    - Removed unused dead code (`AudioDeviceEnumerator.GetOutputDevices`, `CalibrationService.Calibrate`, `SignalProcessor.DecimateForDisplay`, `WasapiCaptureFormat.IsSharedFormatSupported`, plus earlier Section 3 cleanups).
    - Upgraded WPF project TFMs to `net8.0-windows10.0.19041.0` so `SkiaSharp.Views.WPF 3.119.0` resolves its native .NET 8 assembly (eliminating all `NU1701` warnings), and added Python ignore rules (`__pycache__/`, `*.py[cod]`) to `.gitignore`.

---

## 6. Planned Features & Enhancements (Backlog)

- [x] **Manually editable calibration constant in Jitter tool**
  - **Scope:** [CalibrationService.cs](JitterMeasurement.Core/CalibrationService.cs), [PhaseDetectorCal.cs](JitterMeasurement.Core/Models/PhaseDetectorCal.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml), [SavedSettings.cs](JitterMeasurement.Module/Services/SavedSettings.cs)
  - **Resolution:**
    - Added `CalibrationService.FromManualKpd` and `FromManualVpp` plus `PhaseDetectorCal.IsManual`.
    - Added synchronized `Vpp (FS)` and `Kpd (FS/rad)` manual entry boxes (committing on `LostFocus` or `Enter`), a `Measured` / `Manual` / `Not set` source badge, and a `Clear` button in the Jitter panel, persisted in `settings.json` and recomputing analysis immediately even while paused.

- [x] **Jitter measurement FFT & noise analysis improvements**
  - **Scope:** [FftEnums.cs](JitterMeasurement.Core/FftEnums.cs), [SignalProcessor.cs](JitterMeasurement.Core/SignalProcessor.cs), [SpectralAverager.cs](JitterMeasurement.Core/SpectralAverager.cs), [NoiseAnalysis.cs](JitterMeasurement.Core/NoiseAnalysis.cs), [JitterAnalyzer.cs](JitterMeasurement.Core/JitterAnalyzer.cs), [MeasurementEngine.cs](JitterMeasurement.Core/MeasurementEngine.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs)
  - **Resolution:**
    - **Toggleable linear / log frequency X-axis:** Added persisted `X: Linear` / `X: Log` toggle (positioned beside `Auto: On/Off` in the single-row FFT toolbar) with decade ticks, logarithmic minor gridlines, and 0 Hz DC bin skipping in log mode.
    - **Phase-noise $\mathcal{L}(f)$ (dBc/Hz) view:** Added selectable `Magnitude (dBFS)` vs `Phase Noise L(f)` display mode computing $S_\phi(f) = S_V(f)/K_{\text{pd}}^2$ and $\mathcal{L}(f) = 10\log_{10}(S_\phi(f)/2)$.
    - **Selectable windows:** Added `Hann`, `Blackman-Harris`, and `Flat-Top` window functions (under the themed `Options` menu) with coherent-gain amplitude calibration and Parseval-accurate Welch PSD normalization.
    - **Spectral averaging, Max Hold & Reference / noise-floor subtraction:** Added thread-safe power-domain `SpectralAverager` (`1×`–`64×` averages with live counter and `↺` reset), `Max Hold` envelope overlay, and themed `Ref` menu (`Capture reference trace`, `Subtract noise floor` $\max(0, S_{\text{meas}} - S_{\text{ref}})$, `Clear reference trace`).
    - **Noise diagnostics:** Added per-decade jitter budget breakdown (disjoint decade variance partitioning summing to 100%), top discrete spur finder (frequency, $\mathcal{L}(f)$ dBc/Hz, and individual fs jitter contribution), toggleable `50 Hz` / `60 Hz` mains harmonic markers (in `Options`), and live mouse-hover frequency/level/cumulative-jitter readout.
    - **Export:** Added themed `Export` menu with invariant-culture CSV export (`NoiseAnalysis.ExportSnapshotCsv` with metadata header and `freq_hz,psd_fs2_per_hz,phase_noise_dbc_per_hz,cumulative_jitter_fs` columns) and one-click `PNG` chart export.
    - *(Future optional follow-ups, if needed later: multi-decade stitched RBW Welch PSD, ADC physical-Volt gain factor, and draggable band markers.)*

- [x] **Fix crossed-out "Integrated jitter (fs)" right-axis label on Jitter FFT plot**
  - **Where:** [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs)
  - **Resolution:** Replaced duplicate `FftPlot.Plot.Axes.AddRightAxis()` with ScottPlot 5's built-in `FftPlot.Plot.Axes.Right`, hiding ticks and label text (`EmptyTickGenerator`) when uncalibrated and reserving `MinimumSize = 54` with `NumericAutomatic` ticks when cumulative jitter is displayed. Visually verified clean rendering without frame-line overlap.

- [x] **Add UI theme switcher (System / Light / Dark)**
  - **Where:** [AppTheme.cs](PhaseLab.UI/AppTheme.cs), [ThemeService.cs](PhaseLab.UI/ThemeService.cs), [WindowThemeHelper.cs](PhaseLab.UI/WindowThemeHelper.cs), [ShellSettingsStore.cs](PhaseLab.Shell/Services/ShellSettingsStore.cs), [App.xaml.cs](PhaseLab.Shell/App.xaml.cs), [MainWindow.xaml](PhaseLab.Shell/MainWindow.xaml), [MainWindow.xaml.cs](PhaseLab.Shell/MainWindow.xaml.cs)
  - **Resolution:** Added `ThemePreference` (`System`, `Light`, `Dark`) selector in the compact unified Shell toolbar (alongside inline module capture controls and version in the window title bar), synced native Windows 10/11 title bar colors via DWM (`DWMWA_USE_IMMERSIVE_DARK_MODE`, `DWMWA_CAPTION_COLOR`, `DWMWA_TEXT_COLOR`), persisted `theme` in `%AppData%\PhaseLab\settings.json`, and guarded `UserPreferenceChanged` so OS theme changes only apply when set to `System`.


