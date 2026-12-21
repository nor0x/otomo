# Voice input: talking to agents

This guide is for people who want to talk to their agents instead of typing. The behavior is specified in
[spec 29](../specs/29-speech-to-text.md) (decision D83); this guide explains how to set it up, how to choose between
transcribing on your own server and with a provider, and what happens to your audio.

## How it works

With voice input on, every message box has a microphone button next to **Send**:

1. Click the microphone and speak. The button turns red, shows a level ring and the elapsed time.
2. Click it again. otomo transcribes what you said and puts the text where the cursor is in the message box.
3. Read it, fix it if needed, and send it yourself. A transcript is never sent on its own.

Press **Esc** while recording to throw the recording away (it does not stop the agent while you record). A recording
stops by itself after 5 minutes (`Otomo:Speech:MaxAudioSeconds`) and is transcribed.

## Turning it on

Open **Settings → Speech** and choose where your speech is turned into text:

| Mode | Where it runs | Your audio |
|---|---|---|
| Off | — | The microphone button is hidden. |
| On this server | [whisper.cpp](https://github.com/ggml-org/whisper.cpp) inside the otomo server, with a model you download once | Stays on your server. |
| With a provider | A model provider connection: OpenAI, or an OpenAI-compatible service such as Groq | Is sent to that provider. |

Then pick a **Language**, or leave it on **Detect automatically**. Setting the language you speak makes short
recordings more accurate, because a few words are not always enough to tell languages apart.

Click **Save**. The status line says whether voice input is ready, and if not, what is missing. **Try it** records into
a box on the same page, so you can check the setup without talking to an agent.

The setting is the workspace's: it applies to every chat, in every browser and app signed in to this server.

## On this server

Download a model from the list in Settings → Speech. Models come from the
[whisper.cpp repository on Hugging Face](https://huggingface.co/ggerganov/whisper.cpp); otomo checks each file's size
and SHA-256 before it uses it. All models understand many languages.

| Model | Download | Good for |
|---|---|---|
| `tiny` | 78 MB | Fastest, least accurate; small servers |
| `base` | 148 MB | The default; clear speech in common languages |
| `small` | 190 MB | A good balance of speed and accuracy |
| `medium` | 539 MB | More accurate, slower |
| `large-v3-turbo` | 574 MB | Most accurate; needs a fast CPU |

The models run on the CPU. Speed depends on the CPU and the model: on a desktop CPU, `tiny` transcribes 11 seconds of
speech in under a second, and each larger model is slower. Start with `base`, and try `small` or `large-v3-turbo` if
you have the CPU for it and need better accuracy, especially for languages other than English. A model needs about its
download size in memory while it is loaded.

Good to know:

- One transcription runs at a time (`Otomo:Speech:LocalConcurrency`); up to four more wait. With more people talking at
  once, the next ones get "busy, try again".
- `Otomo:Speech:Threads` sets how many CPU threads a transcription uses (default: half the processor count).
- Models are stored in the data directory under `speech/models/` and are part of neither backups nor the database.
  Delete a model you do not use from Settings → Speech.
- **Offline servers:** set `Otomo:Speech:ModelBaseUrl` to a mirror, or copy a model file from the list into
  `speech/models/` yourself. It counts once its size matches.
- **Requirements:** the Docker image has everything. A bare-metal Linux install needs `libgomp1`
  ([bare-metal guide](deploy-bare-metal.md)). The desktop app's server includes the engine. If the engine cannot load
  on your server, Settings → Speech says so and offers only a provider.

## With a provider

Add a connection under **Settings → Model providers** first, if you have none that can transcribe. Then choose it in
Settings → Speech and enter a model ID:

| Provider | Model IDs |
|---|---|
| OpenAI | `gpt-4o-mini-transcribe` (fast, cheap), `gpt-4o-transcribe` (more accurate), `whisper-1` |
| Groq (OpenAI-compatible, `https://api.groq.com/openai/v1`) | `whisper-large-v3-turbo`, `whisper-large-v3` |
| Other OpenAI-compatible services | Whatever the service offers at `/audio/transcriptions` |

Anthropic, OpenRouter and Ollama connections cannot transcribe. Transcriptions show in usage and cost like other model
calls (purpose `Transcription`). A connection that voice input uses cannot be deleted until you choose another one.

## The microphone needs HTTPS

Browsers only let a page use the microphone in a secure context: `https://…`, or `http://localhost` /
`http://127.0.0.1` on the same computer. If you open otomo as `http://192.168.1.20:5280` from another device, the
microphone button is disabled with a hint. Put otomo behind HTTPS, for example with [Caddy](deploy-caddy.md) or
[Tailscale](deploy-tailscale.md).

The browser asks once for microphone access. If you said no, the button says how to allow it again: in the browser's
site settings (the icon left of the address), or in the system's privacy settings for the browser.

In the native apps, the microphone goes to otomo's own page only (the bundled app and the connected server), never to
artifacts or other embedded content. The Android app asks for Android's microphone permission the first time you record;
if you refused it, allow it again under **Settings → Apps → otomo → Permissions**. The Linux desktop app asks nothing
itself; the system's sound settings decide which microphone it uses. The iOS, macOS and Windows apps are still to come
(spec 29 SP-09).

## Privacy

- Audio is recorded in the browser only while the button is red; the browser's recording indicator goes off when you
  stop.
- The recording is sent once, to your otomo server, and transcribed. otomo stores neither the audio nor the transcript
  (only what you then send is part of the conversation), and its logs record only the length of the recording, the
  engine and how long it took.
- **On this server**, nothing leaves your server. **With a provider**, the audio goes to that provider under its terms,
  like the messages you send to its models.
- A transcript is text you typed, as far as the agent can tell: read it before you send it.
