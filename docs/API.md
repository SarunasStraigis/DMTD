# PhaseLab REST API

PhaseLab exposes a small **localhost-only REST API** while the desktop app is running. Use it to poll live metrics, control capture, and run module-specific actions from scripts or automation tools.

**Python / automation:** see [DMTD_PYTHON_INTEGRATION.md](DMTD_PYTHON_INTEGRATION.md) for a copy-paste guide, delay conversion formulas, and a full example client.

- **Base URL:** `http://127.0.0.1:8787`
- **Interactive docs:** [http://127.0.0.1:8787/docs](http://127.0.0.1:8787/docs)
- **OpenAPI spec:** [http://127.0.0.1:8787/openapi/v1.json](http://127.0.0.1:8787/openapi/v1.json)

The API starts automatically when PhaseLab launches (unless disabled in settings). It binds to **127.0.0.1 only** — no authentication is required. If the configured port is already in use, PhaseLab still launches normally and shows a `⚠ API` warning in the top bar.

## Configuration

Settings file: `%AppData%\PhaseLab\settings.json`

```json
{
  "activeModeId": "dmtd",
  "apiEnabled": true,
  "apiPort": 8787,
  "theme": "system"
}
```

| Field | Default | Description |
|-------|---------|-------------|
| `activeModeId` | `"dmtd"` | Last active UI module (`dmtd` or `jitter`) |
| `apiEnabled` | `true` | Start the embedded API server on launch |
| `apiPort` | `8787` | TCP port (localhost only) |
| `theme` | `"system"` | UI color theme (`system`, `light`, or `dark`) |

## Quick start

List modules:

```powershell
curl http://127.0.0.1:8787/api/modules
```

Poll DMTD live metrics (primary endpoint):

```powershell
curl http://127.0.0.1:8787/api/modules/dmtd/snapshot
```

Start capture:

```powershell
curl -X POST http://127.0.0.1:8787/api/modules/dmtd/capture/start `
  -H "Content-Type: application/json" `
  -d "{\"sampleRate\": 192000}"
```

Stop capture:

```powershell
curl -X POST http://127.0.0.1:8787/api/modules/dmtd/capture/stop
```

Set phase zero (DMTD, while capturing):

```powershell
curl -X POST http://127.0.0.1:8787/api/modules/dmtd/actions/phase-zero-set
```

Calibrate jitter (while capturing):

```powershell
curl -X POST http://127.0.0.1:8787/api/modules/jitter/actions/calibrate
```

## Endpoints

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api` | App name, API version, module ids |
| GET | `/api/modules` | All modules with capabilities and actions |
| GET | `/api/modules/{id}` | Single module info |
| GET | `/api/modules/{id}/status` | Capture state, device, sample rate |
| GET | `/api/modules/{id}/snapshot` | **Latest metrics** (poll this) |
| GET | `/api/modules/{id}/devices` | Audio input devices |
| POST | `/api/modules/{id}/devices/refresh` | Re-enumerate devices |
| POST | `/api/modules/{id}/capture/start` | Start capture |
| POST | `/api/modules/{id}/capture/stop` | Stop capture |
| POST | `/api/modules/{id}/actions/{action}` | Module-specific command (single path segment, e.g. `phase-zero-set`) |

### Capture start body (optional)

```json
{
  "deviceId": "wasapi-device-id",
  "sampleRate": 192000,
  "inputChannel": 1
}
```

`inputChannel` applies to the Jitter module only.

Only one module may capture at a time; starting capture while another module is active returns **409 Conflict**.

## Snapshot format

Every `/snapshot` response shares the same envelope (documented with typed `oneOf` `data` schemas in `/openapi/v1.json`):

```json
{
  "moduleId": "dmtd",
  "timestamp": "2026-05-29T12:00:00Z",
  "capturing": true,
  "statusText": "Capturing at 192000 Hz",
  "data": { }
}
```

The `data` object is module-specific.

### DMTD (`dmtd`) — `data` fields

| Field | Type | Description |
|-------|------|-------------|
| `phaseDiffPs` | number | Latest differential phase (ps) |
| `phaseDiffRad` | number | Latest differential phase (rad) |
| `beatFreqHz` | number | Estimated beat frequency |
| `refFrequencyHz` | number | Reference frequency used for rad ↔ ps scaling (Hz) |
| `movingAveragePs` | number | Session moving average |
| `stdDevPs` | number | Session standard deviation |
| `maWindow` | int | Moving-average window size |
| `phaseZeroActive` | bool | Phase zero offset applied |
| `phaseZeroOffsetPs` | number | Stored zero offset |
| `rmsA`, `rmsB` | number | Channel RMS levels |
| `slipCount` | int | Total phase slips |
| `latestTimestamp` | string | Time of latest point (ISO 8601) |

### Jitter (`jitter`) — `data` fields

| Field | Type | Description |
|-------|------|-------------|
| `jitterRmsFs` | number | Full-bandwidth RMS jitter (fs) |
| `integratedFs` | number | Band-limited Welch integrated jitter (fs) |
| `sigmaVRms` | number | RMS amplitude noise (normalized FS) |
| `sigmaPhiRad` | number | Phase noise (rad) |
| `harmonicFrequencyHz` | number | Measured harmonic frequency (Hz) |
| `calibrated` | bool | Calibration present (measured or manual) |
| `vpp` | number | Peak-to-peak calibration amplitude (FS) |
| `kpdVPerRad` | number | Phase detector gain $K_{\text{pd}}$ (FS/rad) |
| `isClipping` | bool | Input clipping detected |
| `isValid` | bool | Measurement valid |
| `message` | string | Status or error message |

## Module actions

Action ids are a **single** URL path segment after `/actions/` (use hyphens, not slashes).

| Module | Action id | POST path |
|--------|-----------|-----------|
| dmtd | `phase-zero-set` | `/api/modules/dmtd/actions/phase-zero-set` |
| dmtd | `phase-zero-clear` | `/api/modules/dmtd/actions/phase-zero-clear` |
| dmtd | `session-reset` | `/api/modules/dmtd/actions/session-reset` |
| jitter | `calibrate` | `/api/modules/jitter/actions/calibrate` |

List available actions: `GET /api/modules/dmtd` → `actions` array.

| Module | Action | Description |
|--------|--------|-------------|
| dmtd | `phase-zero-set` | Zero displayed phase to current reading |
| dmtd | `phase-zero-clear` | Clear phase zero offset |
| dmtd | `session-reset` | Reset session metrics and plot |
| jitter | `calibrate` | Run phase-detector calibration |

Error responses return a structured JSON body `{"detail": "..."}`:

- **404** — unknown module id, action id, or device id.
- **409** — failed precondition (e.g. capture already running on this or another module, invalid sample rate, no device selected, clipping during calibration).
- **499** — client cancelled the request.
- **500** — unexpected internal server error.
- **503** — UI thread unavailable or timed out.

## Polling guidance

| Module | Suggested interval | Notes |
|--------|-------------------|-------|
| DMTD | 100 ms – 1 s | Block duration sets minimum useful interval |
| Jitter | 100–500 ms | Analysis refreshes ~30 Hz internally |

## Extending for new modules

Future PhaseLab modules implement `IMeasurementApiModule` (in `PhaseLab.Api`) and expose it via `IMeasurementModule.Api`. The host registers all non-null API modules automatically — no route changes required in the shell.
