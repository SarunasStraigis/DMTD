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

- [ ] **Theme switching breaks after switching modules**
  - **Where:** [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs#L40-L41), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs#L26-L27), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs#L306-L312)
  - **Cause:** Both views unsubscribe `ThemeService.ThemeChanged` in `Unloaded` without re-subscribing in `Loaded`, even though views are cached singletons. `UpdateAutoscaleButton` also uses static `FindResource` instead of `SetResourceReference`.
  - **Fix:** Subscribe on `Loaded` / unsubscribe on `Unloaded` (and re-apply theme on `Loaded`), and use `SetResourceReference` for dynamic theme brushes.

- [ ] **Unvalidated numeric TextBoxes with `UpdateSourceTrigger=PropertyChanged`**
  - **Where:** [DmtdView.xaml](Dmtd.Module/Views/DmtdView.xaml#L197-L265), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml#L66-L88)
  - **Cause:** Direct `double`/`int` bindings on every keystroke reject intermediate text (`"90."`, `"1e-4"`), allow `0`/negative values (producing `∞`/`NaN` in `ExpansionFactor` / `PsPerRad`), and write `settings.json` on every keystroke.
  - **Fix:** Use `LostFocus` (or validated string backing properties like `BlockDurationMsText`), enforce valid positive ranges, and guard `ExpansionFactor` / `PsPerRad` against `<= 0`.

- [ ] **Minor UI & plot issues**
  - **Where:**
    - [DmtdView.xaml.cs](Dmtd.Module/Views/DmtdView.xaml.cs#L210-L272): `PhasePlot` resets zoom every block (no Autoscale toggle), and `ChannelPlot` only refreshes on block completion instead of smoothly.
    - [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs#L154-L158): Right axis (`CumulativeJitterFs`) isn't autoscaled after calibrating if initial scaling already happened before calibration.
    - [WasapiCaptureFormat.cs](PhaseLab.UI/WasapiCaptureFormat.cs#L52-L70) & [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L241): Formats `44100 Hz` as `"44 kHz"` (`:F0`).
    - [DmtdCaptureService.cs](Dmtd.Module/Services/DmtdCaptureService.cs#L89-L92) & [DmtdViewModel.cs](Dmtd.Module/ViewModels/DmtdViewModel.cs#L746-L749): Capturing on a mismatched rate overwrites and persists `settings.SampleRate`, losing the user's configured rate and clearing the mismatch indicator.
    - [UpdateService.cs](PhaseLab.Shell/Services/UpdateService.cs#L61-L64): Silently swallows errors if download/install fails after the user clicks Yes.

- [ ] **REST API robustness & schema gaps**
  - **Where:** [PhaseLabApiHost.cs](PhaseLab.Api.Host/PhaseLabApiHost.cs#L43-L54), [DmtdApiModule.cs](Dmtd.Module/Api/DmtdApiModule.cs#L170-L178), [JitterApiModule.cs](JitterMeasurement.Module/Api/JitterApiModule.cs#L145-L153), [ApiDtos.cs](PhaseLab.Api/Dtos/ApiDtos.cs#L28-L35), [DmtdSnapshotData.cs](Dmtd.Module/Api/DmtdSnapshotData.cs)
  - **Issues:**
    - `Dispatcher.Invoke(..., DispatcherPriority.Send)` has no timeout, so open modal dialogs stall HTTP calls indefinitely.
    - Middleware only catches `ModuleApiException`; other exceptions return unhandled 500s.
    - API can start both `dmtd` and `jitter` capture simultaneously on the same audio device, bypassing Shell mode exclusivity.
    - `ModuleSnapshotDto.Data` is typed `object?` (no OpenAPI schema for metrics), and DMTD snapshot omits `refFrequency` (forcing external scripts to parse `settings.json`).

---

## 5. Architecture, Testing, CI & Hygiene

- [ ] **CI skips `JitterMeasurement.Core.Tests`; Release runs no tests**
  - **Where:** [.github/workflows/ci.yml](.github/workflows/ci.yml#L27), [.github/workflows/release.yml](.github/workflows/release.yml)
  - **Fix:** Run `dotnet test PhaseLab.slnx -c Release --no-build` in CI and add a build+test step to `release.yml` before packing/uploading.

- [ ] **Thin test coverage**
  - **Where:** [Dmtd.Core.Tests/](Dmtd.Core.Tests/), [JitterMeasurement.Core.Tests/](JitterMeasurement.Core.Tests/)
  - **Gaps:** No tests for `FreqEstimator.FftPeak`, `FreqSource.AvgAb`, non-integer beat cycles, phase slips, `CalibrationService`, `JitterAnalyzer`, ViewModels, or `PhaseLab.Api.Host`. *(Note: `xUnit1031` warning and `repaired` disposal leak in `PhaseHistoryStoreTests` are now fixed.)*

- [ ] **Code duplication, ownership & cleanup**
  - **Where:** [AppDataPaths.cs](Dmtd.Core/AppDataPaths.cs), [Dmtd.Module/](Dmtd.Module/), [JitterMeasurement.Module/](JitterMeasurement.Module/), [.gitignore](.gitignore)
  - **Issues:**
    - `AppDataPaths` lives in `Dmtd.Core` despite defining Shell/Jitter paths (while Shell and Jitter duplicate those paths).
    - Duplicated `AudioDeviceInfo`, `RelayCommand`, `OnUi` dispatcher helper, and WASAPI device enumeration/capture across modules, with inconsistent sample-rate lists (`44.1/48/96/192` vs `44.1/48/88.2/96/176.4/192 kHz`).
    - Unused dead code (`AudioDeviceEnumerator.GetOutputDevices`, `CalibrationService.Calibrate`, `SignalProcessor.DecimateForDisplay`, `WasapiCaptureFormat.IsSharedFormatSupported`). *(Removed `DmtdCaptureService.ApplySettings`, `_processorConfig`, `_lastSlipK`, `_lastSlipStepRad`, and `JitterView.DisposeViewModel` in Section 3.)*
    - `SkiaSharp.Views.WPF 3.119.0` triggers `NU1701` warnings on `net8.0-windows`, and `.gitignore` is missing Python rules (`__pycache__/`, `*.pyc`).

---

## 6. Planned Features & Enhancements (Backlog)

- [ ] **Manually editable calibration constant in Jitter tool**
  - **Scope:** [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml), [SavedSettings.cs](JitterMeasurement.Module/Services/SavedSettings.cs), [JitterApiModule.cs](JitterMeasurement.Module/Api/JitterApiModule.cs)
  - **Details:**
    - Allow entering/editing $K_{\text{pd}}$ (V/rad) and/or $V_{\text{pp}}$ directly in the UI (keeping $K_{\text{pd}} = V_{\text{pp}} / 2$ synchronized), rather than requiring a live unlocked beat capture every time.
    - Persist manual calibration alongside measured calibration in `settings.json` and show whether the active calibration is measured vs. manual (plus a Clear/Reset option).
    - Optionally support an input gain / ADC full-scale scaling factor so displayed voltages match real physical Volts.

- [ ] **Jitter measurement FFT & noise analysis improvements**
  - **Scope:** [SignalProcessor.cs](JitterMeasurement.Core/SignalProcessor.cs), [JitterAnalyzer.cs](JitterMeasurement.Core/JitterAnalyzer.cs), [MainViewModel.cs](JitterMeasurement.Module/ViewModels/MainViewModel.cs), [JitterView.xaml](JitterMeasurement.Module/Views/JitterView.xaml), [JitterView.xaml.cs](JitterMeasurement.Module/Views/JitterView.xaml.cs)
  - **Data export:**
    - Export FFT / PSD, $\mathcal{L}(f)$ (dBc/Hz), cumulative integrated jitter (fs), and time-domain snapshot to invariant-culture CSV with a metadata header (timestamp, sample rate, $f_0$, harmonic $N$, $K_{\text{pd}}$, integration band, RBW, averages), plus one-click plot PNG export.
  - **Spectral averaging (variance reduction / cleaner trace):**
    - Add configurable RMS/power PSD averaging (linear $N$-frame average or exponential EMA, with a Reset Average button and average counter).
    - *Note on SNR:* Power averaging does not lower the true noise floor, but reduces noise-floor variance ("grass") by $1/\sqrt{N}$, making weak spurs, mains hum, and phase-noise shelves stand out clearly and stabilizing the integrated jitter readout.
  - **Suggested noise analysis tools:**
    - **Toggleable linear / log frequency X-axis:** Switch FFT / phase-noise plot between linear and logarithmic frequency axes (skipping the 0 Hz DC bin in log mode, with decade gridlines and persisted toggle state) so 10 Hz – 1 kHz 1/f noise, hum, vibration, and PLL loop peaks aren't compressed into the left edge.
    - **$\mathcal{L}(f)$ (dBc/Hz) phase-noise view:** Compute $S_\phi(f) = S_V(f) / K_{\text{pd}}^2$ and $\mathcal{L}(f) = 10\log_{10}(S_\phi(f)/2)$ alongside or selectable against raw magnitude dB.
    - **Multi-decade / segmented RBW Welch PSD:** Stitch finer RBW at low offsets (1–500 Hz) with wider RBW + more averages at high offsets (500 Hz – Nyquist) so both low-frequency resolution and high-frequency smoothness are achieved without huge latency.
    - **Reference / noise-floor trace overlay & subtraction:** Save a reference trace (e.g., terminated mixer / ADC noise floor or previous DUT run) for visual comparison and optional power subtraction ($S_{\text{DUT}} = \max(0, S_{\text{meas}} - S_{\text{floor}})$), plus **Max Hold** to catch intermittent EMI/spurs.
    - **Spur finder & mains harmonic markers:** Auto-detect top spurs with their frequency and individual jitter contribution (fs), and toggleable 50/60 Hz harmonic markers (`50/100/150...` Hz).
    - **Per-decade jitter budget breakdown:** Display integrated jitter per decade (e.g. `10–100 Hz`, `100 Hz–1 kHz`, `1–10 kHz`, `10–96 kHz` in fs and % of total variance $\sigma^2$) to pinpoint which band dominates total jitter.
    - **Selectable window functions & interactive cursors:** Offer Blackman-Harris (~92 dB sidelobe rejection for weak noise near strong spurs) and Flat-Top (accurate spur amplitude) alongside Hann, plus mouse hover readout and draggable integration-band markers.

