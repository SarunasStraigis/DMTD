# PhaseLab

Windows desktop app for **DMTD phase analysis** and **phase-noise / timing jitter measurement**. Switch modes, audio input settings, and color theme (`System`, `Light`, `Dark`) from the unified top toolbar.

## Highlights

- **DMTD Phase Analyser:** Dual-channel stereo WASAPI capture (float, 16/24/32-bit PCM, `WAVEFORMATEXTENSIBLE`), complex differential IQ demodulation ($Z_A Z_B^*$), Hann-windowed parabolic FFT beat-frequency tracking, circular session statistics, SQLite WAL phase logging, and invariant-culture streaming CSV export.
- **Jitter Measurement:** Normalized full-scale (`FS`) phase-detector calibration (live beat capture or manual `Vpp`/`Kpd` entry), `Magnitude (dBFS)` and single-sideband phase noise $\mathcal{L}(f)$ (`dBc/Hz`) spectrum views, toggleable linear/logarithmic frequency axis, selectable `Hann` / `Blackman-Harris` / `Flat-Top` windows, power-domain spectral averaging (`1×`–`64×`), `Max Hold`, reference / noise-floor trace overlay & subtraction, `50 Hz` / `60 Hz` mains harmonic markers, per-decade jitter budget, discrete spur finder, hover readout, and CSV / PNG export.
- **Theme & UX:** `System` / `Light` / `Dark` theme switching with synced Windows 10/11 title bar colors and persistent settings.

## Install

Download **PhaseLab-win-Setup.exe** from [GitHub Releases](https://github.com/SarunasStraigis/DMTD/releases). No .NET SDK required.

Windows SmartScreen may warn because the installer is not code-signed yet. Choose **More info → Run anyway**.

The app checks for updates on startup and prompts before installing.

## Development

**Requirements:** Windows 10/11 x64, [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

Run the desktop app:

```powershell
dotnet run --project PhaseLab.Shell/PhaseLab.Shell.csproj
```

Build and run all unit tests:

```powershell
dotnet build PhaseLab.slnx
dotnet test PhaseLab.slnx --no-build
```

**Sample rate:** The rate in the app must match **Windows Sound** (input device → Properties → Advanced) and your interface control panel (e.g. Focusrite Control). If they differ, an orange warning appears beside the rate selector; measurements may be wrong or noisy until they match.

Publish a single-file exe:

```powershell
./publish.ps1
```

Output: `dist/PhaseLab.exe`

## REST API

While the app is running, a localhost REST API is available for scripting:

- Docs: [docs/API.md](docs/API.md)
- **Python DMTD integration:** [docs/DMTD_PYTHON_INTEGRATION.md](docs/DMTD_PYTHON_INTEGRATION.md) (example client, phase → delay, agent prompt)
- Swagger UI: http://127.0.0.1:8787/docs
- Snapshot: `GET /api/modules/{dmtd|jitter}/snapshot`

Shell settings live in `%AppData%\PhaseLab\settings.json` (`activeModeId`, `apiEnabled`, `apiPort`, `theme`). Module settings live in `%AppData%\PhaseLab\Dmtd\settings.json` and `%AppData%\PhaseLab\Jitter\settings.json`.

## Releases (maintainers)

```powershell
git tag v1.1.0
git push origin v1.1.0
```

GitHub Actions builds, tests on `.NET 10`, and publishes the Velopack installer. To test packaging locally:

```powershell
./scripts/release-pack.ps1 -Version 1.1.0
```
