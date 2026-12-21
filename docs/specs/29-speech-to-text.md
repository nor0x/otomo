# 29 — Speech to text (voice input)

## 1. Goal & scope

Let the user talk to an agent. A microphone button beside the send button records what the user says; otomo turns it into text and puts the text into the message box, where the user reads it, edits it if needed, and sends it like anything typed. The owner chooses where speech is turned into text:

- **On this server** (`Local`): whisper.cpp runs inside `otomo-server` through Whisper.net with a Whisper model the owner downloads once from Settings. Audio never leaves the user's own server, and it works without any provider account.
- **With a provider** (`Hosted`): a transcription model on a provider connection: OpenAI (`gpt-4o-mini-transcribe`, `gpt-4o-transcribe`, `whisper-1`) or any OpenAI-compatible endpoint with `/audio/transcriptions` (Groq, a self-run speaches or whisper.cpp server, LocalAI, …).

The same button works in the browser, the desktop apps and the mobile apps, because the client only records and the server transcribes (D83).

**In scope:** the speech settings and their endpoints, the transcription endpoint and its audio format, the hosted engine on provider connections, the local engine with its model catalog, downloads and storage, recording in the SPA, the microphone button in the composer, Settings → Speech, the `Permissions-Policy` change, microphone access in the native apps' web views, usage records for hosted transcriptions, tests and docs.

**Out of scope:**
- Voice output (text to speech) and spoken conversation modes (talk, listen, talk again) — §11.
- Live captions while the user speaks (streaming transcription) — §11. v1 records, then transcribes.
- Sending automatically after transcription. The transcript is always put into the box for the user to send (§6.4).
- Transcribing audio files the user attaches. Attachments stay files for the agent (spec 06); agents that want speech-to-text on files use their sandbox.
- Speech models running in the browser or in the native app itself (D83).
- GPU builds of whisper.cpp (CUDA, Vulkan, CoreML). v1 ships the CPU runtime — §11.

## 2. Depends on

- 04 (provider connections, adapters, `IModelClientFactory`, usage records), 02 (`WorkspaceSettings`, `UsageRecord`), 03 (API conventions, ETags), 19 (composer, `components/ui`, `t()`), 20 (settings navigation, workspace settings and the backup schedule's pattern of a settings part with its own endpoint), 21 (web hosts on every platform, the bundled SPA's CSP), 22 (security headers, the server image and the self-contained `otomo-server`).
- Decisions: D5 (keys stay in the server), D7 (one server process), D16 (untrusted content), D38 (bundled SPA's CSP) and the new D83.

## 3. Concepts

All terms are in the glossary under "Speech (spec 29)".

- **Voice input** (dictation): recording speech in the composer and putting its transcript into the message box.
- **Speech mode** (`SpeechMode`): `Off`, `Local` or `Hosted`; part of the workspace's **speech settings**. `Off` hides the microphone button everywhere.
- **Local speech model** (`LocalSpeechModel`): one Whisper model in ggml format from the built-in catalog (§4.2), downloaded into `<DataDir>/speech/models/` and run by the **local speech engine** (Whisper.net, CPU).
- **Hosted speech model**: a `ModelRef` on a provider connection whose kind offers transcription (`OpenAI`, `OpenAICompatible`; `Fake` on test servers).
- **Transcription**: one request that turns one recording into text. Synchronous: the request returns the text (D83). Audio and transcript are not stored.
- **Speech readiness**: whether the settings can transcribe now; when not, a reason code (§5.2) that the settings page explains and the composer uses to hide or disable the button.

## 4. Data model

### 4.1 Speech settings

A new part of `WorkspaceSettings` (a JSON column, so no migration), saved only through `PUT /api/speech/settings`, like `Backup` (spec 20). `PUT /api/workspace` keeps the stored value.

```csharp
public enum SpeechMode { Off, Local, Hosted }

public sealed record SpeechSettings
{
    public SpeechMode Mode { get; init; } = SpeechMode.Off;

    /// <summary>The local model's catalog ID (§4.2).</summary>
    public string LocalModel { get; init; } = "base";

    /// <summary>The transcription model for <see cref="SpeechMode.Hosted"/>.</summary>
    public ModelRef? HostedModel { get; init; }

    /// <summary>ISO 639-1 code (<c>en</c>, <c>de</c>, …) given to the model as a hint; null = detect.</summary>
    public string? Language { get; init; }
}

// WorkspaceSettings
public SpeechSettings Speech { get; init; } = new();
```

`ModelPurpose` gains `Transcription` (stored as a string; no migration).

### 4.2 Local model catalog

Built into `Otomo.Speech` (`LocalSpeechModelCatalog`). Files come from `ggerganov/whisper.cpp` on Hugging Face (MIT); each has a pinned size and SHA-256, so a download is checked before it is used. All models are multilingual.

| ID | File | Size | SHA-256 | Notes |
|---|---|---|---|---|
| `tiny` | `ggml-tiny.bin` | 77,691,713 | `be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21` | fastest, weakest |
| `base` | `ggml-base.bin` | 147,951,465 | `60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe` | default |
| `small` | `ggml-small-q5_1.bin` | 190,085,487 | `ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb` | good balance |
| `medium` | `ggml-medium-q5_0.bin` | 539,212,467 | `19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f` | |
| `large-v3-turbo` | `ggml-large-v3-turbo-q5_0.bin` | 574,041,195 | `394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2` | best, needs a fast CPU |

The catalog only grows; an ID keeps its file. A file in the models folder that is not in the catalog is ignored.

### 4.3 Files

```
<DataDir>/speech/models/ggml-<…>.bin        downloaded, checked models
<DataDir>/speech/models/ggml-<…>.bin.part   a download in progress (deleted on failure, cancel and start)
```

A model counts as downloaded when its file exists with the catalog's size; the hash is checked once, when the download finishes. Backups (spec 20) do not include `speech/` (the models can be downloaded again).

## 5. Contracts

### 5.1 Audio format

The client sends **WAV, PCM 16-bit little-endian, mono, 16,000 Hz** (D83). It is what whisper.cpp reads natively, every provider accepts it, and every client can produce it from what `MediaRecorder` records (§6.3). The server checks the RIFF header (`fmt ` chunk: format 1, 1 channel, 16 bits, 16000 Hz; a `data` chunk) and refuses anything else with `415 unsupported_audio`. Duration = data bytes / 32,000.

Limits: at most `Otomo:Speech:MaxAudioSeconds` (default 300) → `413 audio_too_long`; shorter than 0.2 s → `400 audio_too_short`. The request body limit is derived from it (`MaxAudioSeconds × 32,000 + 64 KiB`).

### 5.2 Endpoints

| Method & path | Request | Response |
|---|---|---|
| `GET /api/speech/settings` | | `SpeechSettingsDto` with the workspace's ETag |
| `PUT /api/speech/settings` | `SpeechSettingsRequest { mode, localModel, hostedModel?, language? }`, If-Match | `SpeechSettingsDto` |
| `GET /api/speech/models` | | `LocalSpeechModelDto[]` in catalog order |
| `POST /api/speech/models/{id}/download` | | `202` `LocalSpeechModelDto` (state `Downloading`); `200` if already downloaded |
| `DELETE /api/speech/models/{id}` | | `204`; cancels a running download; `409 speech_model_in_use` if it is the local model while the mode is `Local` |
| `POST /api/speech/transcriptions` | `multipart/form-data`: `audio` (the WAV file), `language?` (overrides the settings' hint) | `200 TranscriptionDto { text, durationMs, engine }` |

```csharp
public sealed record SpeechSettingsDto(
    SpeechMode Mode, string LocalModel, ModelRef? HostedModel, string? Language,
    bool Ready, string? NotReadyReason,   // §3 speech readiness, an error code below
    bool LocalAvailable,                  // the local engine can load on this server (§6.2)
    int MaxAudioSeconds);

public sealed record LocalSpeechModelDto(
    string Id, string FileName, long SizeBytes, LocalSpeechModelState State,
    long DownloadedBytes, string? Error);

public enum LocalSpeechModelState { NotDownloaded, Downloading, Ready, Failed }

public sealed record TranscriptionDto(string Text, int DurationMs, string Engine);   // engine: "local" | "hosted"
```

Error codes: `speech_off` (409), `speech_model_missing` (409: local model not downloaded, or no hosted model), `speech_local_unavailable` (409: the whisper runtime cannot load on this server), `speech_not_supported` (400 on save, 409 on use: the connection's kind has no transcription), `provider_disabled` (409), `speech_model_unknown` (404, not in the catalog), `speech_model_in_use` (409), `invalid_language` (400: not two lowercase letters), `unsupported_audio` (415), `audio_too_long` (413), `audio_too_short` (400), `speech_busy` (503: the local engine's queue is full, §6.2), `model_*` (the `ModelCallException` kinds of spec 04 §6.3, 502), `speech_failed` (502, anything else from the engine).

`PUT /api/speech/settings` validates: `localModel` in the catalog; for `Hosted`, a `hostedModel` whose connection exists and whose kind offers transcription (`speech_not_supported`); `language` null or `^[a-z]{2}$`. It saves the settings even if they are not ready (a model can be downloaded later); `Ready`/`NotReadyReason` say what is missing. Readiness is not a validation error.

Any signed-in client may call every endpoint (v1 has one user, D1). `DELETE /api/providers/{id}` answers `409 in_use` also when the speech settings' hosted model references the connection (spec 04 §5.3).

### 5.3 Provider side

```csharp
// IProviderAdapter (spec 04 §5.1), default null
ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) => null;

// IModelClientFactory
ValueTask<ISpeechToTextClient> GetSpeechToTextClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct);
```

`OpenAI` and `OpenAICompatible` return the OpenAI SDK's `AudioClient` as `ISpeechToTextClient` (Microsoft.Extensions.AI, experimental `MEAI001`); `Fake` returns a client that answers `"This is a fake transcript."` (or the text of `Otomo:Testing:FakeTranscript`). Other kinds return null → `speech_not_supported`. The factory caches clients like chat clients (per connection and model, rebuilt when the connection's stamp changes, dropped by `Evict`) and wraps them in OpenTelemetry and in a metering client that writes a `UsageRecord` with `Purpose = Transcription` (tokens when the response reports them, cost from `ModelInfo` prices, else 0). No retries: the user is waiting and can try again (§6.4). Errors are classified with the adapter's `Classify` (spec 04 §6.3).

Model discovery is unchanged: transcription models stay out of the chat model list. Settings → Speech suggests model IDs per kind (§7.2) and accepts any ID.

### 5.4 Local side (`Otomo.Speech`)

```csharp
public interface ILocalSpeechModels                   // singleton
{
    IReadOnlyList<LocalSpeechModelStatus> List();
    LocalSpeechModelStatus Get(string id);            // throws speech_model_unknown
    LocalSpeechModelStatus StartDownload(string id);  // idempotent while downloading or ready
    Task DeleteAsync(string id, CancellationToken ct);
    string? PathOf(string id);                        // null until downloaded
}

public interface ILocalSpeechEngine                   // singleton; Whisper.net in production, a fake in tests
{
    bool IsAvailable { get; }                         // the native runtime loads on this machine
    Task<string> TranscribeAsync(string modelPath, Stream wav, string? language, CancellationToken ct);
}

public interface ISpeechTranscriber                   // the server's entry point; scoped
{
    Task<SpeechReadiness> CheckAsync(SpeechSettings settings, CancellationToken ct);
    Task<Transcript> TranscribeAsync(SpeechSettings settings, SpeechAudio audio, string? language, CancellationToken ct);
}
```

`SpeechAudio.Parse(Stream)` (in `Otomo.Speech`) checks the WAV header of §5.1 and exposes the duration.

## 6. Behavior

### 6.1 Settings and readiness
Readiness is computed on every `GET`/`PUT` of the settings and before every transcription:

| Mode | Ready when | Otherwise |
|---|---|---|
| `Off` | never | `speech_off` |
| `Local` | the engine is available and the local model is downloaded | `speech_local_unavailable`, `speech_model_missing` |
| `Hosted` | a hosted model is set, its connection exists, is enabled and offers transcription | `speech_model_missing`, `provider_disabled`, `speech_not_supported` |

### 6.2 Local engine
- Whisper.net with the CPU runtime (`Whisper.net.Runtime`; native libraries for linux-x64/arm64, win-x64/arm64, osx-x64/arm64). `IsAvailable` loads the native library once at first use and remembers a failure (logged once at `Warning`, e.g. a musl system or an unsupported CPU); the settings page then shows `Local` as unavailable.
- One `WhisperFactory` per model path, created on first use and kept until the model is deleted or the server stops. A processor is built per transcription with the language (`auto` when null) and `Otomo:Speech:Threads` threads (default: processor count / 2, at least 1).
- `Otomo:Speech:LocalConcurrency` (default 1) transcriptions run at once; up to 4 more wait (each waits while its request is open), a fifth gets `503 speech_busy`.
- The text is the segments joined with spaces and trimmed. Whisper's non-speech markers (`[BLANK_AUDIO]`, `[MUSIC]`, `(silence)`, `[ Silence ]`, … — any segment that is only a bracketed or parenthesized phrase) are removed; silence gives an empty text, not an error.

### 6.3 Downloads
- `StartDownload` runs a background download (not a durable task: a restart drops it and the user starts it again). The URL is `Otomo:Speech:ModelBaseUrl` (default `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/`) + file name, through a named `HttpClient` with no request timeout but a 60 s read timeout.
- Bytes go to `.part`; progress (`DownloadedBytes`) is kept in memory. When done, size and SHA-256 must match the catalog, else the file is deleted and the state is `Failed` with `error` (`hash_mismatch`, `size_mismatch`, or the HTTP failure). Then `.part` is renamed atomically.
- One download per model at a time; at most two at once (a third waits). Server shutdown cancels downloads and deletes their `.part` files. Leftover `.part` files are deleted at start.
- Offline servers: the owner may set `Otomo:Speech:ModelBaseUrl` to a mirror, or copy a catalog file into the folder by hand (it counts once its size matches).
- The settings page polls `GET /api/speech/models` every second while a model is `Downloading` (no hub event; only the settings page cares).

### 6.4 Transcription
1. The endpoint loads the workspace's speech settings, checks readiness (409 with its reason), parses the audio (§5.1), and calls the engine of the mode with the request's `language` or the settings' hint.
2. Local: `ILocalSpeechEngine` with the model path. Hosted: `GetSpeechToTextClientAsync(model, new ModelCallContext(ModelPurpose.Transcription))` and `GetTextAsync(audio, new SpeechToTextOptions { SpeechLanguage = language })`.
3. The response carries the trimmed text. Neither audio nor text is stored, logged or added to any thread; logs carry only engine, model, duration and elapsed time. The request's cancellation token cancels the engine.

### 6.5 Recording in the SPA
- `speech/recorder.ts`: `getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true } })` and `MediaRecorder` (whatever container the browser picks: WebM/Opus, Ogg, MP4/AAC). An `AnalyserNode` gives a level (0–1) for the button's meter.
- Stop: the chunks are decoded with `AudioContext.decodeAudioData`, mixed to mono, resampled to 16 kHz with an `OfflineAudioContext`, and encoded as the WAV of §5.1 (`speech/wav.ts`). The tracks are stopped at once, so the browser's recording indicator goes off.
- Recording stops by itself at `maxAudioSeconds` and is then transcribed.
- Nothing is kept: no blob URLs, no storage, no upload before the user stops.

### 6.6 The microphone button
- Shown in the composer (every chat and every place that uses `composer.svelte`) when the speech settings are ready. Hidden when the mode is `Off`; disabled with a tooltip when the page cannot record: not a secure context (plain `http` on a LAN address: "Voice input needs HTTPS or this computer's address"), or no `getUserMedia`/`MediaRecorder`.
- **Toggle**: a click starts recording; the button turns red with a level ring and the elapsed time `0:07`; a second click stops and transcribes (a spinner, the button disabled). `Esc` while recording discards the recording (it does not stop the run while recording). Sending while recording is not possible: the send button waits until the transcript is in the box.
- The transcript is inserted at the caret (a space added where needed) and the box keeps focus. An empty transcript shows a toast "Didn't catch that". Errors show a toast: microphone denied ("Allow microphone access for otomo in your browser or system settings"), no microphone, `speech_*` codes with their messages, and network errors.
- Accessibility: `aria-pressed` and labels "Start voice input" / "Stop voice input and transcribe"; a polite live region announces "Recording", "Transcribing" and "Transcript added".
- The settings are loaded once per session (`speech` state) and reloaded after Settings → Speech saves, after a reconnect resync (D44) and when a transcription answers a `speech_*` readiness error.

## 7. UI

### 7.1 Composer
§6.6. The button sits left of the stop/send buttons, uses the `Mic` / `MicOff` lucide icons, and has the same size as the attachment button.

### 7.2 Settings → Speech
A new section `/settings/speech` after Chat:
- **Voice input**: `Off` · `On this server` · `With a provider`, with one line each on where audio goes ("Audio stays on this server." / "Audio is sent to the provider.").
- **On this server**: the catalog as a list (name, size, notes, state). Each row: a radio to choose it, "Download" (progress bar with percent while downloading, Cancel), "Delete" for downloaded models. If the engine is unavailable, a notice instead of the list.
- **With a provider**: a connection picker (connections of the kinds that offer transcription; a link to Model providers when there are none) and a model ID field with suggestions: `gpt-4o-mini-transcribe`, `gpt-4o-transcribe`, `whisper-1` for OpenAI; the connection's discovered model IDs for OpenAI-compatible connections (Groq: `whisper-large-v3-turbo`).
- **Language**: "Detect automatically" or a language from a short list (the UI's languages first, then the 20 most spoken); stored as the ISO code.
- A status line from `Ready`/`NotReadyReason`, and **Save** (with the ETag; `412` reloads).
- **Try it**: a microphone button that transcribes into a read-only box, to check the setup.

## 8. Configuration & security

| Key | Default | Meaning |
|---|---|---|
| `Otomo:Speech:MaxAudioSeconds` | `300` | Longest recording; also the SPA's auto-stop |
| `Otomo:Speech:ModelBaseUrl` | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/` | Where local models are downloaded from |
| `Otomo:Speech:Threads` | processor count / 2 | whisper.cpp threads per transcription |
| `Otomo:Speech:LocalConcurrency` | `1` | Local transcriptions at once |
| `Otomo:Testing:FakeTranscript` | (unset) | The `Fake` provider's transcript (test servers only) |

- **Microphone permission.** `Permissions-Policy` changes `microphone=()` to `microphone=(self)`: the SPA's own origin may ask; frames (artifacts, home script blocks, sandbox ports) still may not. The browser asks the user; otomo never records without a click.
- **Privacy.** Audio is processed in memory and never stored; transcripts become data only when the user sends them. In `Hosted` mode audio goes to the provider (the settings say so). Logs never contain audio or text (spec 00 §8).
- **Downloads** come from a fixed host and are checked against pinned SHA-256 hashes before use; a model is loaded only from `<DataDir>/speech/models/`, never from a path in a request.
- **Untrusted content.** A transcript is the user's own input (it is put in the box, they send it); nothing marks it as trusted otherwise (D16 unchanged).
- **Resources.** Local transcription is CPU-heavy; the concurrency limit and the `speech_busy` answer keep it from starving agent runs. Upload size is bounded by §5.1.
- **Native apps.** The web hosts grant the microphone only to the SPA's own origin (bundled origin or the active connection's origin), only for audio, and only after the platform's own permission (§9 SP-09).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| SP-01 ✅ | This spec, D83, glossary section, README row, spec 00 (project layout and §9), cross-references in specs 04 and 20 | Docs merged |
| SP-02 ✅ | `Otomo.Speech` project (references `Otomo.Core`, `Otomo.Providers`) with the project rules; `SpeechSettings` in `WorkspaceSettings`, `ModelPurpose.Transcription`; `SpeechAudio` WAV parsing; `GET/PUT /api/speech/settings` with readiness; `PUT /api/workspace` keeps `Speech`; `DELETE /api/providers/{id}` checks it | Unit tests for WAV parsing (valid, stereo, 44.1 kHz, 8-bit, truncated, no data chunk); integration tests: save and read with ETag, `412`, every validation code, readiness per mode, workspace update keeps speech, provider delete → `409 in_use`; `ef.sh check` has no pending changes |
| SP-03 ✅ | Hosted engine: `CreateSpeechToTextClient` for OpenAI, OpenAICompatible and Fake; `GetSpeechToTextClientAsync` with cache, eviction, telemetry and metering; `MockOpenAIServer` `/v1/audio/transcriptions` | Contract test against the mock server (the request is multipart with the WAV and the model); a usage record with `Purpose = Transcription`; key change → next call uses the new key; an Anthropic connection → `speech_not_supported` |
| SP-04 ✅ | Local models: catalog, `ILocalSpeechModels` with downloads, progress, hash and size checks, cancel, delete, `.part` cleanup; `GET /api/speech/models`, `POST …/download`, `DELETE …` | Tests with a custom catalog and a mock HTTP server: a download reaches `Ready` with progress; a wrong hash → `Failed` and no file; delete during download cancels it; deleting the selected local model in `Local` mode → `409`; unknown ID → `404` |
| SP-05 ✅ | Local engine: `WhisperLocalSpeechEngine` (Whisper.net CPU runtime), factory cache, threads, concurrency and `speech_busy`, marker filtering; the native libraries in the server image and the self-contained publish | Unit tests for marker filtering and the queue (with a fake engine); a live test that runs when `OTOMO_TEST_WHISPER_MODEL` points at a ggml model and transcribes `tests/fixtures/speech/jfk.wav`; `IsAvailable` false (no throw) when the library cannot load |
| SP-06 ✅ | Transcription endpoint: `ISpeechTranscriber`, `POST /api/speech/transcriptions` with limits and error codes, no storage or logging of content; `Permissions-Policy` `microphone=(self)` | Integration tests with the Fake provider and a fake local engine: text for each mode, `409` per readiness reason, `415`, `413`, `400`, the request's `language` wins; a test that the log events of a transcription contain no transcript text; header test |
| SP-07 ✅ | SPA recording and the microphone button: `speech/wav.ts`, `speech/recorder.ts`, `speech` state, `dictation-button.svelte` in `composer.svelte`; API client regenerated | Vitest (browser): WAV encoder and resampler (header bytes, length, 48 kHz → 16 kHz); button states with a stubbed recorder (start, stop → transcribing → text at the caret, Esc discards, empty transcript toast, denied permission toast, insecure context disabled); i18n keys |
| SP-08 ✅ | Settings → Speech: mode, local models with download progress and delete, hosted connection and model, language, status, Try it | Vitest for the section; Playwright with the Fake provider and Chromium's fake microphone (`--use-fake-device-for-media-stream`, `--use-fake-ui-for-media-stream`): set `With a provider` to the Fake connection, record in a chat, stop, the fake transcript appears in the box and can be sent |
| SP-09 | Native apps (Linux ✅, Android ✅): microphone access in the web hosts — Linux (WebKitGTK `permission-request` for audio-only user media from the allowed origins), Android (`RECORD_AUDIO`, `OnPermissionRequest` for `RESOURCE_AUDIO_CAPTURE` after the runtime permission), iOS and macOS (`NSMicrophoneUsageDescription`, the macOS audio-input entitlement, `WKUIDelegate` media capture decision), Windows (WebView2 `PermissionRequested` for the microphone) | Unit tests for the origin rule; the Linux app records and transcribes in the headless test with a fake audio source where possible; the other platforms checked by hand and recorded in §9.1 |
| SP-10 ✅ | Docs: `docs/guides/voice-input.md` (choosing local or hosted, model sizes and speed, HTTPS for the microphone, privacy), `docs/security.md`, the readme's feature list | Guide merged |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- **Resampling (§6.5).** `speech/wav.ts` mixes to mono and resamples in JavaScript (averaging for downsampling, linear interpolation for upsampling) instead of an `OfflineAudioContext`: the result is the same for speech, deterministic, and testable without audio hardware.
- **Settings DTO (§5.2).** `SpeechSettingsDto` also carries `NotReadyMessage`, the readable text of `NotReadyReason`, which Settings → Speech shows in its status line.
- **Native libraries (SP-05).** Whisper.net.Runtime's own build targets copy the CPU libraries of every platform plus the Metal files. `Otomo.Speech` excludes the package's build assets and copies only the CPU libraries (`runtimes/<platform>/`), and `Otomo.Server.Host` keeps only its own platform's folder in a RID-specific publish. The engine runs with `UseGpu = false`; GPU runtimes stay in §11. On Linux, whisper.cpp needs OpenMP (`libgomp1`): the Docker image installs it and the bare-metal guide lists it. Checked on linux-x64: a self-contained publish transcribes `jfk.wav` with `tiny`.
- **Microphone button (§6.6, §7.1).** While recording, the button shows `Mic` on red; `MicOff` marks a page that cannot record. The button's state, the level ring and the clock are in `dictation-button.svelte`; the composer only hides it when the settings are not ready and keeps Send disabled while it is busy.
- **Native apps (SP-09).** The origin rule is `MediaCapturePolicy` in `Otomo.App.Shared` (unit tests). Linux: WebKitGTK keeps `getUserMedia` off by default, so the host turns on `enable-media-stream`; its `permission-request` does not say which frame asks, so the host checks the page's origin (untrusted frames are sandboxed, opaque origins whose Permissions-Policy has no microphone). Recording in the headless Linux test is not done yet: it needs a fake audio source in WebKit's GStreamer pipeline. Android: MAUI's `HybridWebViewHandler` sets only a `WebViewClient`, so the app sets its own `WebChromeClient` (`AndroidMicrophoneChromeClient`), which checks `PermissionRequest.Origin` and the resources with the same rule, asks for `RECORD_AUDIO` (with `MODIFY_AUDIO_SETTINGS`, which the WebView needs for capture) and then grants `RESOURCE_AUDIO_CAPTURE` only. Checked on the Android 16 emulator (API 36, `google_apis` x86_64, `-gpu guest -audio none`; the host GPU modes crashed this emulator build during boot) with a debug APK paired to a local server whose voice input used the Fake provider: Android's dialog appeared on the first recording, the grant started recording, and the transcript reached the box. iOS, macOS and Windows are not done: their hosts do not apply the navigation rule yet either (spec 21 §9.1), and they need the MAUI workloads of their own systems to build.

## 10. Tests

- `Otomo.Speech.Tests`: WAV parsing, the model store against `MockHttpServer`, marker filtering, the local queue with a fake engine, and the optional live Whisper test.
- `Otomo.Providers.Tests`: the hosted client against `MockOpenAIServer`, metering, eviction.
- `Otomo.Server.Tests`: endpoints with the Fake provider and `FakeLocalSpeechEngine` (TestKit).
- Web: Vitest browser tests for WAV, recorder helpers, the button and the settings section; one Playwright test with Chromium's fake microphone and the Fake provider.
- `tests/fixtures/speech/jfk.wav`: 11 s of public-domain speech in the format of §5.1 (from whisper.cpp's samples, see its `SOURCE.md`), used by the live test and the endpoint tests.

## 11. Open questions / later

- Voice output (text to speech) for answers, and a hands-free conversation mode.
- Live captions while speaking (streaming transcription: whisper.cpp in chunks, or a provider's realtime API).
- GPU runtimes for the local engine (CUDA, Vulkan, CoreML/Metal) chosen at start when available.
- A keyboard shortcut and push-to-talk (hold to record).
- Voice input in other text fields (question answers, the home composer block, job prompts).
- Per-user speech preferences once there are several users (D1): today the workspace setting is everyone's.
