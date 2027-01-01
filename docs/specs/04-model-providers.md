# 04 — Model providers

## 1. Goal & scope

Let the user connect model providers and give the rest of otomo one way to get a ready-to-use `IChatClient` or `IEmbeddingGenerator` for a `ModelRef`, with retries, telemetry and usage/cost metering built in.

**In scope:** provider connections (OpenAI, Anthropic, OpenRouter, any OpenAI-compatible endpoint, Ollama), the client factory and middleware pipeline, the model catalog (discovery, capabilities, prices), connection testing, usage records, endpoints and settings UI.

**Out of scope:** subscription logins (D4 — only through external CLIs, spec 08; signed in once per workspace as CLI accounts, spec 28); the agent loop (06); fallback logic between models (06 decides when to fall back; this spec only exposes the clients).

## 2. Depends on

- 02 (`ProviderConnection`, `ModelInfo`, `Secret`, `UsageRecord`), 03 (API conventions).

## 3. Concepts

- **Provider connection**, **model ref**, **usage record** (glossary).
- **Purpose**: why a model call is made (`Chat`, `Embedding`, `GraphExtraction`, `Compaction`, `Title`, `Approval`). Recorded on each usage record.

## 4. Data model

Uses `ProviderConnection`, `ModelInfo`, `UsageRecord`, `Secret` from spec 02. A built-in, versioned catalog of well-known models ships as an embedded resource `Otomo.Providers/known-models.json`:

```json
{
  "version": 3,
  "models": [
    { "providerKind": "Anthropic", "modelIdPattern": "claude-*", "contextWindow": 200000, "maxOutputTokens": 64000,
      "supportsTools": true, "supportsVision": true, "supportsReasoning": true,
      "inputPricePerMTokUsd": 3.0, "outputPricePerMTokUsd": 15.0, "cachedInputPricePerMTokUsd": 0.3 }
  ]
}
```

Discovered models are merged with this catalog (exact model ID match first, then the longest glob pattern). Users can override any field manually (`Source = Manual`); manual values win over discovery and the catalog.

## 5. Contracts

### 5.1 Client factory

```csharp
public interface IModelClientFactory
{
    /// Chat client for a model with the standard pipeline (§6.2). Never auto-invokes functions.
    ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct);

    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(
        ModelRef model, ModelCallContext context, CancellationToken ct);
}

public sealed record ModelCallContext(
    ModelPurpose Purpose,
    Guid? AgentId = null,
    Guid? RunId = null,
    Guid? StepId = null);

public interface IModelCatalog
{
    Task<IReadOnlyList<ModelInfo>> ListAsync(ModelQuery query, CancellationToken ct);   // filter: connection, capability, embedding
    Task<ModelInfo?> GetAsync(ModelRef model, CancellationToken ct);
    Task<RefreshResult> RefreshAsync(Guid connectionId, CancellationToken ct);         // discovery + merge
}

public interface IProviderAdapter          // one per ProviderKind
{
    ProviderKind Kind { get; }
    IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId);
    IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(ProviderConnection connection, string apiKey, string modelId);
    Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct);
}
```

### 5.2 Adapters

| Kind | Chat | Embeddings | Discovery |
|---|---|---|---|
| `OpenAI` | `Microsoft.Extensions.AI.OpenAI`, **Responses API** client (`AsIChatClient()`), so reasoning models work fully | `text-embedding-3-*` | `GET /v1/models` + known-models catalog |
| `Anthropic` | Official `Anthropic` SDK `IChatClient` | not available | `GET /v1/models` + catalog |
| `OpenRouter` | OpenAI Chat Completions client with base URL `https://openrouter.ai/api/v1` and headers `HTTP-Referer: <PublicBaseUrl or https://otomo.local>`, `X-Title: otomo` | if offered by OpenRouter at implementation time | `GET /api/v1/models` (has context length and prices) |
| `OpenAICompatible` | OpenAI Chat Completions client with the connection's `BaseUrl` (LM Studio, vLLM, llama.cpp server, LiteLLM, ...) | OpenAI embeddings endpoint, if the server supports it | `GET {BaseUrl}/models` |
| `Ollama` | OpenAI-compatible endpoint `{BaseUrl}/v1` | `{BaseUrl}/v1/embeddings` | `GET {BaseUrl}/api/tags` and `POST /api/show` per model (context length, capabilities such as `tools`, `vision`) |

Notes for the implementer:
- Check each SDK's current `IChatClient` integration at implementation time; the shapes above are the intent.
- **Anthropic prompt caching.** Add cache breakpoints on the system prompt and the tool definitions, and on the last message of the stable history prefix, through the SDK's request customization (raw representation / additional properties). Report cached tokens in usage.
- **Reasoning.** Map `ModelSelection.ReasoningEffort` (spec 05) to each provider's option (`reasoning.effort` for OpenAI Responses, extended thinking budget for Anthropic, `reasoning` for OpenRouter). Ignore it for models without `SupportsReasoning`.
- **Local models** often have weak tool calling. `SupportsTools = false` models can still chat, but the agent editor warns when tools are enabled.

### 5.3 Endpoints

| Method & path | Request | Response |
|---|---|---|
| `GET /api/providers` | | list of `ProviderConnectionDto` (`id, name, kind, baseUrl, hasApiKey, apiKeyHint, enabled, lastTestedAt, lastTestError, modelCount`) |
| `POST /api/providers` | `{ name, kind, baseUrl?, apiKey?, extraHeaders? }` | `201` DTO. `apiKey` is stored as a new `Secret` named `PROVIDER_<SLUG>_API_KEY` |
| `PUT /api/providers/{id}` | same, `apiKey` optional (omitted = keep) | DTO, If-Match |
| `DELETE /api/providers/{id}` | | `204`; `409 in_use` if any agent's current version, knowledge base or workspace default references it |
| `POST /api/providers/{id}/test` | `{ modelId? }` | `{ ok, latencyMs, error?, modelsFound }` — lists models, and if `modelId` is given, sends a 1-token completion |
| `POST /api/providers/{id}/refresh-models` | | `RefreshResult { added, updated, removed }` |
| `GET /api/models` | `?connectionId=&capability=tools|vision|reasoning|embedding&includeHidden=` | list of `ModelInfoDto` |
| `PUT /api/models/{connectionId}/{modelId}` | override fields, `hidden` | DTO (`Source = Manual`) |
| `GET /api/usage` | `?from=&to=&groupBy=day|agent|model` | aggregated usage (owned by spec 18, uses `UsageRecord`) |

### 5.4 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- `IProviderAdapter` also has `ModelCallException Classify(Exception)` (§6.3) and `int EmbeddingBatchSize` (default 96). `IModelClientFactory` also has `Evict(Guid connectionId)`; the endpoints and the daily refresh call it. Storage goes through `IProviderStore` (in `Otomo.Providers`, implemented by `EfProviderStore` in `Otomo.Server`), so `Otomo.Providers` depends only on `Otomo.Core`.
- The per-call `ModelCallContext` travels in `ChatOptions.AdditionalProperties["otomo.modelCallContext"]`; the metering layer removes it before the request reaches the adapter. Cached clients are rebuilt when the connection's `ConcurrencyStamp` changes, so a new key is used on the next call even without `Evict`.
- `Otomo:Providers:MaxRetries` counts retries after the first attempt (3 → up to 4 calls). `Retry-After` is honored up to 5 minutes; an HTTP-date is measured from the response's `Date` header.
- Anthropic: breakpoints go on the end of the system prompt (which caches the tool definitions before it, since Anthropic orders tools → system → messages) and on the last message. Models before Claude 4.6 use extended thinking with a budget; newer ones use adaptive thinking. The SDK sends the key as `Authorization: Bearer`.
- Catalog refresh hides discovered rows that vanished and unhides them when they come back. `Manual` rows (any override, including the hide toggle) are never hidden or changed by a refresh.
- Endpoints: `GET /api/providers/{id}` returns one connection with its ETag (for If-Match). The DTO lists `extraHeaderNames` only, never values. On `PUT`, `apiKey` omitted/null keeps the key and `""` removes it; `extraHeaders` null keeps the headers; `kind` cannot change (`409 kind_immutable`). Recording a test result does not change the ETag. Lists are plain arrays (a workspace has few connections; models are bounded per connection). `PUT /api/models/{connectionId}/{modelId}` creates the row if discovery cannot list the model. Error codes: `provider_not_found`, `provider_disabled`, `provider_kind_unavailable`, `kind_immutable`, `in_use`, `base_url_required`, `invalid_base_url`, `invalid_header`, `invalid_capability`, `invalid_model_id`, `embeddings_not_supported`, and `model_*` for `ModelCallException` kinds.
- `GET /api/usage` is implemented with spec 18 (`OB-05`).
- The `Fake` provider offers `echo`, `embed` and one model per script file in `Otomo:Testing:FakeScriptsDir`. A script's turn is chosen by the number of assistant messages already in the conversation.
- E2E: `scripts/e2e-server.sh` also starts `tests/Otomo.MockProvider` (the TestKit mock OpenAI-compatible server) on port `OTOMO_E2E_MOCK_PORT` (default 5291).
- The model picker (`web/src/lib/components/providers/model-picker.svelte`) is built and tested here. Its first settings use, workspace defaults (§6.5), arrives with onboarding (spec 19).

## 6. Behavior

### 6.1 Secrets
The API key is revealed from `ISecretStore` (purpose `provider:<connectionId>`) only when a client is created. Clients are cached per `(connectionId, modelId)` and evicted when the connection is updated, disabled or deleted.

### 6.2 Chat client pipeline
Built with `ChatClientBuilder`, outermost first:

1. `OpenTelemetryChatClient` (`UseOpenTelemetry(sourceName: "Otomo.Models", configure: c => c.EnableSensitiveData = Otomo:Telemetry:CaptureContent)`).
2. `UsageMeteringChatClient` (ours): after each response (or at the end of a stream), reads `UsageDetails` and writes a `UsageRecord` with `Purpose`, `AgentId`, `RunId`, `StepId`, tokens, and cost from `ModelInfo` prices. Missing prices → cost 0 and a debug log.
3. `RetryingChatClient` (ours): retries `429`, `5xx`, timeouts and connection resets with exponential backoff and jitter (base 1 s, max 30 s, max 3 attempts), honoring `Retry-After`. **Streaming calls are retried only if no content has been yielded yet.** Throws `ModelCallException` with `Kind` (`RateLimited`, `Unavailable`, `AuthFailed`, `ContextTooLong`, `InvalidRequest`, `ContentFiltered`, `Unknown`) after the last attempt.
4. The adapter's client.

No `FunctionInvokingChatClient` (D3).

Embedding generators get the same telemetry, metering (`Purpose = Embedding`) and retry layers, plus batching (max 96 inputs per call, configurable per kind).

### 6.3 Error classification
Each adapter maps its SDK exceptions to `ModelCallException.Kind`. `ContextTooLong` is detected from provider error codes/messages (`context_length_exceeded`, Anthropic `prompt is too long`, ...). The runtime (spec 06) uses the kind to decide between compaction, fallback model or failure.

### 6.4 Catalog refresh
On connection create and on demand. A daily background refresh runs for enabled connections. Models that disappear from discovery are marked hidden, not deleted (agents may still reference them; the editor shows "model not available").

### 6.5 Workspace defaults
`Workspace.Settings.DefaultModel` and `DefaultEmbeddingModel` are used when creating agents and knowledge bases. `SmallTaskModel` is used for small background tasks (first: thread titles, spec 06 §6.3); when unset they use `DefaultModel`. Onboarding (spec 19) asks for at least one provider and sets defaults from it.

## 7. UI

- **Settings → Model providers**: list of connections with status dot (ok / error / untested), add dialog (kind picker with logos-free icons, fields per kind, "Test connection" button), edit, delete.
- **Model list** per connection: table with capability badges, context window, prices, hide toggle, edit overrides.
- **Model picker** component (used by agent editor, knowledge base editor, settings): grouped by connection, searchable, shows capability badges and price, filters by required capability.

## 8. Configuration & security

| Key | Default | Meaning |
|---|---|---|
| `Otomo:Telemetry:CaptureContent` | `false` | Include prompts/completions in OTel spans |
| `Otomo:Providers:RequestTimeoutSeconds` | `600` | Per model call (long reasoning) |
| `Otomo:Providers:MaxRetries` | `3` | |

API keys never leave the server process (D5) and are never logged. `OpenAICompatible` and `Ollama` base URLs may point to private network addresses by design (local models).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| MP-01 ✅ | `IProviderAdapter` + adapters for all five kinds (chat) | Each adapter passes a contract test against a recorded HTTP fixture (no live keys in CI); optional live tests run when env vars like `OTOMO_TEST_OPENAI_KEY` are set |
| MP-02 ✅ | Embedding generators for OpenAI, OpenAICompatible, Ollama (OpenRouter if supported) with batching | Contract tests with fixtures |
| MP-03 ✅ | `known-models.json` + merge logic + manual overrides | Unit tests for pattern matching and precedence (manual > discovered > catalog) |
| MP-04 ✅ | `IModelCatalog` with discovery per kind and daily refresh | Refresh adds/updates/hides models correctly (fixture-based test) |
| MP-05 ✅ | `IModelClientFactory`, client cache with eviction on connection change | Updating a connection's key makes the next call use the new key |
| MP-06 ✅ | `RetryingChatClient` and error classification (`ModelCallException`) | Tests: 429 with `Retry-After` is honored; streaming retry only before first chunk; context-too-long detection per provider fixture |
| MP-07 ✅ | `UsageMeteringChatClient` + `UsageRecord` writes, cost computation in micro-USD | Test with `FakeChatClient` returning usage → correct record and cost |
| MP-08 ✅ | Anthropic prompt-caching breakpoints and reasoning-effort mapping | Fixture test shows `cache_control` in the request and cached tokens in usage |
| MP-09 ✅ | Endpoints §5.3 + provider test call | Integration tests; deleting a referenced connection → 409 |
| MP-10 ✅ | Settings UI: providers list, add/edit dialog, model table, reusable model picker | Playwright: add an OpenAI-compatible connection pointing at a mock server, test it, see models |

## 10. Tests

- `Otomo.TestKit.FakeChatClient`: scripted responses (text chunks, tool calls, usage, errors, delays) — the main fake for specs 06, 07, 15, 17.
- HTTP fixtures recorded per provider under `tests/fixtures/providers/<kind>/`; a small replay `HttpMessageHandler` serves them.
- A mock OpenAI-compatible server (minimal ASP.NET endpoint in `Otomo.TestKit`) for e2e tests.
- Test-only provider kind `Fake`: registered only when `Otomo:Testing:EnableFakeProvider=true` (never in Release builds of the Docker image or apps). Its "models" replay scripted responses from JSON files (`tests/e2e/scripts/*.json`), so Playwright tests (spec 19) can drive full runs. The API rejects `Fake` connections when the flag is off.

### 10.1 Later additions

- Speech to text (spec 29 §5.3): `IProviderAdapter.CreateSpeechToTextClient`, `IModelClientFactory.GetSpeechToTextClientAsync` and `ModelPurpose.Transcription`; `DELETE /api/providers/{id}` also checks the workspace's speech settings.
- Mistral (spec 33 §5.1, §6.1–6.4, D93): `ProviderKind.Mistral` with regional base URLs, a request policy for Mistral's native Chat Completions API, thinking chunks as reasoning, discovery from `capabilities`, and `ModelCallErrorKind.QuotaExceeded` for `402` answers of any provider.

## 11. Open questions / later

- Azure OpenAI, Google Gemini, AWS Bedrock adapters (fit the same interface).
- Per-agent or per-workspace budget limits with hard stops (spec 06 has per-run limits only).
