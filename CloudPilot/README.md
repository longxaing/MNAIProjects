# MnaiWork

A chat-based agent with two controlled production paths:

- Create polished **Word documents (.docx)** and **PowerPoint decks (.pptx)** with Open XML.
- Design, implement, test, review, and deploy **React + ASP.NET Core** applications through a
  server-side software-factory Skill, project-scoped E2B sandboxes, and reviewed Azure ARM templates.

- **Backend:** ASP.NET Core (.NET 8), Azure OpenAI **Responses API** (streaming), Azure **Cosmos DB**,
  Azure **Blob Storage**, Entra ID (AAD) auth.
- **Frontend:** React + Vite + TypeScript, MSAL, streaming chat over SSE.
- **Document generation:** pure C# via `DocumentFormat.OpenXml` with a set of curated themes and slide
  layouts.
- **Software factory:** immutable source revisions, xUnit/Vitest/Playwright, E2B desktop/mobile UI
  screenshots, managed identity, ARM what-if, explicit approvals, and idempotent Azure publication.

> Inspired by the Societas start/consume separation, server-side Skills, and sandbox artifact flow,
> but implemented for this repository's fixed C#/React and Azure security boundaries.

---

## Architecture

```mermaid
flowchart LR
    U[React SPA<br/>MSAL + SSE] -->|Bearer JWT| API[ASP.NET Core API]
    API -->|POST message| Q[(In-memory run queue)]
    Q --> BG[AgentRunnerHostedService<br/>background worker]
    BG --> RUN[AgentRunner<br/>streaming ReAct loop]
    RUN <-->|stream + tools| AOAI[(Azure OpenAI<br/>Responses API)]
    RUN --> DOC[Document tools]
    DOC --> GEN[OpenXML generators]
    GEN --> BLOB[(Artifact Blob Storage)]
    RUN --> SF[Software Factory Skill]
    SF --> ARCH[Mermaid architecture<br/>user approval]
    ARCH --> SRC[Immutable SourceZip revisions]
    SRC --> E2B[E2B sandbox<br/>build + tests + UI screenshots]
    E2B --> UI[Desktop/mobile review<br/>user approval]
    UI --> ARM[ARM what-if<br/>deployment approval]
    ARM --> AZ[App Service + Storage<br/>Cosmos + Key Vault]
    RUN -->|persist messages| COSMOS[(Cosmos DB)]
    RUN -->|live events| BUS[AgentEventBus]
    U -->|GET run stream SSE| BUS
```

The client posts a message, the API stores it in Cosmos and queues a run, and the background agent
streams text/tools over SSE. For software projects, the exact approved Mermaid architecture is kept
in later LLM context and acts as the implementation contract.

### Optional multi-graph LangGraph harness

`WorkflowHarness:Enabled` defaults to **false**. The existing `AgentRunner` stays unchanged; enabling
the flag selects a separate TypeScript LangGraph runtime through the existing background worker.
It is a library-based private service, not LangSmith hosting or the LangGraph Agent Server API.

```mermaid
flowchart LR
    Worker["C# background worker"] <-->|"authenticated action / result"| Graph["TypeScript LangGraph registry"]
    Graph --> Factory["software-factory@1"]
    Graph --> Documents["document@1"]
    Graph --> Chat["conversation@1"]
    Graph --> Inspect["azure-inspection@1"]
    Graph --> DB["durable SQLite checkpoints"]
    Worker --> Capabilities["C# models, Skills, tools, ownership and approval gates"]
    Capabilities --> Events["existing Cosmos messages / SSE / artifacts"]
```

The software-factory graph owns intake, architecture approval, implementation, build/repair, actual
image review, UI approval, what-if and deployment approval. Implementation-only iteration can reuse
an existing approved architecture; architectural changes return to planning. Documents, conversation
and read-only Azure inspection are independent graphs, not branches hardcoded into that graph.
Existing projects retain Cosmos database/container names and health paths from their persisted successful
preview; first-time projects use the deployment tool defaults (`app`, `items`, `/health`).

The model routes a new request using the registered catalog. Feedback can resume an active graph;
an unrelated document request can run without losing its pending software approval. Exact approval
commands bypass model routing. A resumed execution keeps its graph ID/version and owner/thread.
If several executions are unfinished, callers must specify the execution explicitly.

#### Configuration and local startup

Node.js **22+** is required for this optional service (including the native SQLite dependency).
From `CloudPilot/`:

```powershell
npm --prefix .\orchestrator ci
npm --prefix .\orchestrator run typecheck
npm --prefix .\orchestrator test
# Inject HARNESS_API_KEY securely before starting; do not paste secrets into source or chat.
npm --prefix .\orchestrator start
```

| Setting | Value / purpose |
| --- | --- |
| API `WorkflowHarness:Enabled` / `WorkflowHarness__Enabled` | `true` to opt in |
| API `WorkflowHarness:BaseUrl` | `http://127.0.0.1:5126` locally; HTTPS for a remote service |
| API `WorkflowHarness:ApiKey` / `WorkflowHarness__ApiKey` | Same secret as `HARNESS_API_KEY`; at least 32 random ASCII token characters |
| API `WorkflowHarness:MaxActionsPerRun` | Default 64; bounded to 1-200 |
| Node `HARNESS_API_KEY` | Required shared bearer secret; inject through a secret manager |
| Node `HARNESS_HOST` / `HARNESS_PORT` | Default `127.0.0.1` / `5126` |
| Node `HARNESS_DB_PATH` | Default `data/harness.sqlite` relative to the service working directory; use durable private storage |

The private service needs **no Azure, OpenAI or E2B credentials**. Do not copy the API's secret
environment into it. If hosted separately, put it behind private HTTPS ingress; its built-in listener
does not terminate TLS. `/health` is public readiness only; `/v1/*` requires the shared key. The API
does not follow redirects with that key and rejects non-loopback plaintext URLs. A service failure
fails the run; it never silently switches to the legacy loop. External LangSmith tracing must be
disabled; the runtime rejects inherited tracing flags rather than exporting private workflow data.

Drain queued legacy runs before enabling the flag, and drain active graph executions before disabling
it. Both the API and this new Node service must be rolled out to enable the harness; publishing the
API ZIP alone does not install Node or provision its persistent disk. Existing deployments remain on
the legacy path unless explicitly configured otherwise. No E2B image change is required.

#### Adding another flow or node

Add a reviewed `WorkflowDefinition` to `orchestrator/src/workflows.ts`, or pass definitions to
`WorkflowRegistry` when constructing `WorkflowRuntime`. Each definition supplies `id`, integer
`version`, a routing `description`, and `create(checkpointer)`, which compiles its own `StateGraph`.
Use the shared `State` and reusable `actionNode` helpers; the registry is not a custom YAML DSL.

| Node kind | Execution boundary |
| --- | --- |
| `agent` | A bounded C# model/tool loop with explicit `skills` and `tools`; a node may load several Skills |
| `tool` | One registered C# tool with graph-derived artifact arguments; not a model-selected shell command |
| `method` | A reviewed C# handler; currently `validate_current_build` |
| `approval` | A durable interrupt, exact phrase where required, later user turn and revision-bound evidence |

For example, the independent `azure-inspection` definition demonstrates composing a Skill and a
read-only group of tools. Registering another graph does not require changing the worker's execution
loop or the software-factory graph. New tools/Skills/method handlers must still be registered and
reviewed in C#; arbitrary method names, callbacks or code supplied by the model are not executable.

Tool arguments are structured JSON: arrays, objects, booleans, numbers and null are preserved across
the private bridge. Evidence remains a bounded string-reference map; do not put archives, secrets
or image bytes into graph state. The API still bounds the total workflow response size.

Keep old graph versions registered while their executions exist. Change a definition's version when
changing its topology/state contract; retaining an ID alone is not checkpoint migration.
New software-factory executions use version 2, which can suspend visual review and re-enter approval
after an interrupted handoff. Version 1 remains registered with its original transitions for existing
checkpoints; drain those executions or explicitly start a new one to use version 2, rather than
changing the version on a persisted execution. The API must be updated together with the Node service.
The existing message endpoint also accepts optional `workflowId` (start a specific graph) and
`workflowExecutionId` (resume a specific execution), persisted on `AgentRun` with `workflowVersion`.
The current frontend uses automatic routing; it does not yet expose a graph/execution picker.
When several executions are unfinished, chat displays their original requests and selection commands
instead of failing routing. Send `RESUME <executionId>` to select one and display its pending gate;
selection itself is not approval or feedback. The next reply targets that execution. Send
`START <workflowId>` followed by a request to start a separate task, even while others are waiting.
New document, conversation and Azure-inspection executions use version 2 with durable input waits;
their v1 definitions remain registered for existing checkpoints.

#### Recovery and operating boundaries

- SQLite checkpoints contain control state, artifact references, hashes and bounded diagnostics,
  not source archives, image bytes, model transcripts or Azure credentials. Keep a single Node
  process per database, private disk permissions and a SQLite-consistent backup including WAL state.
- The C# side reserves each non-human action in Cosmos before execution, and persists its result
  before acknowledging the graph. Completed actions are reused after a lost acknowledgement.
  After reservation succeeds, a caught execution failure before entering any effectful tool is
  marked retryable using an ETag-guarded update, even if its run was canceled. A subsequent anchored
  user run can claim that safe retry.
  Crashed/legacy reservations and failures after entering an effectful tool with no committed result
  remain **indeterminate**, not automatically retried. Inspect tool/cloud evidence before manual
  reconciliation, especially after an interrupted deployment. There is no automatic cloud replay.
- Workflow messages carry server-assigned execution provenance. New projects do not discover another
  project's source during approval; intake selects an existing project by successfully reading its
  real source artifact ID, never by assuming the thread's newest project is the requested one. The
  selected project survives later stages and re-planning. Revisions may explicitly
  reuse the same project's history, while unrelated graphs' diagrams and approval turns are excluded.
  Legacy tool records can identify an existing project, but unscoped legacy diagrams and approval
  turns cannot prove its architecture: importing legacy source requires a fresh scoped proposal and
  approval. Drain old executions before upgrading the API/Node pair rather than migrating their turns.
- Version 2 preserves a waiting checkpoint when visual review needs user input or a fresh model budget;
  resuming it revalidates the architecture, source and build before supplying images. If an approval
  was acknowledged but its preview/deployment handoff was interrupted, recovery requests a fresh,
  later-turn confirmation. Cached completed outcomes are checked first so this cannot repeat an
  already completed deployment. A recovery message cannot also answer a gate first reached by that
  recovery run, even if a cached result carries an older turn ID. Existing tool-side approval and
  package/fingerprint checks stay active.
- Source changes revoke package/UI/deployment evidence. Both graph approvals and C# tools check
  current revisions; deployment additionally verifies package hashes and the actual what-if fingerprint.
  Old successful packages are rejected after a newer source revision or failed build attempt.
- This does **not** make the API's queue/event bus durable, add autonomous restart scheduling,
  provide distributed worker locking or guarantee exactly-once Azure effects. Resume through a new
  anchored user run after inspecting failures. Keep the existing single-API-instance operating model.
  Conversation deletion removes Cosmos operation records, but SQLite checkpoint retention/cleanup
  remains an operator responsibility; deleted threads cannot be resumed through the authenticated API.
- Control-node initialization/transition failures, including the 1000-action budget limit, quarantine
  only the affected execution. Its bounded, sanitized failure reason is retained in SQLite metadata;
  its checkpoints remain available for operator inspection. Healthy executions still route, and new
  workflows can start. Opening a quarantined execution reports failure rather than replaying it.
  The existing execution metadata table gains a nullable `error` column; graph versions/checkpoints
  are not migrated. This does not automatically reconcile unknown C# tool or cloud outcomes.
- Harness architecture approvals are server-accepted receipts bound to the execution, action, prior
  turn and architecture hash. A rejected/stale phrase is not authorization merely because it appears
  after a diagram. Historical Harness approvals without receipts require fresh approval; source stages
  re-plan before editing when approval cannot be verified. UI/deployment gates and scoped native
  deployment tools also require that proof, including when an older checkpoint is already past
  implementation. Never backfill receipts from raw turns.
  Unscoped legacy approvals retain their original behavior only in the legacy runner's full history.
- An exact-phrase gate must have an earlier persisted prompt before a user turn can answer it. Prompts
  carry a server-owned action ID; existing server-generated prompt IDs remain recognizable. If Node
  committed a transition but its HTTP response was lost, recovery first presents the unseen gate
  instead of treating `continue` as feedback that restarts implementation. Input-only waits can still
  consume answers to the agent's already-published clarification question.
- Tool/artifact SSE events stay live; stage prose is buffered until the stage finishes rather than
  emitting unverified token deltas. Routing and agent stages share the API's per-run
  `AzureOpenAI:MaxToolIterations` model-response budget; graph nodes do not each receive a fresh budget.
  Model, Cosmos, E2B and Azure integration require separate environment
  validation; local graph tests use fake capability results and do not deploy anything.

---

## Conversation Sharing

The conversation header's Share control creates a sanitized, immutable preview. Owners must review
and confirm it before publication. The standalone read-only page uses `#/share/{threadId}` without a
token or sign-in. Only explicitly published snapshots are available; original conversations remain
authenticated. Revisions require a new preview. See [sharing operations](docs/conversation-sharing.md)
for deployment prerequisites, retention, limits, and the security implications of stable thread links.

## Prerequisites

- **.NET SDK 8** (`backend/global.json` pins `8.0.x`).
- **Node.js 18+** and npm (for the frontend).
- **Docker Desktop** and an **E2B** account for the custom sandbox template.
- Azure resources:
  - **Azure OpenAI / AI Foundry** deployment that supports the Responses API (e.g. `gpt-5.1`).
  - **Azure Cosmos DB** (NoSQL) account (or the local Cosmos emulator).
  - **Azure Storage** account (Blob).
  - **Azure Key Vault** for Agent secrets, including `E2B--ApiKey` and `E2B--TemplateId`.
  - *(Optional)* **Entra ID** app registrations for the SPA and API.

---

## Backend

### 1. Configure

Secrets are read from user-secrets / environment / `appsettings.json`. The Azure OpenAI credentials are
already stored in user-secrets on this machine. Set the rest:

```powershell
cd backend/src/MnaiWork.Api

# Azure OpenAI (already set here; shown for reference)
dotnet user-secrets set "AzureOpenAI:Endpoint"   "https://<resource>.services.ai.azure.com/openai/v1"
dotnet user-secrets set "AzureOpenAI:Deployment" "gpt-5.1"
dotnet user-secrets set "AzureOpenAI:ApiKey"     "<key>"

# Cosmos DB (use the account key, or leave Key empty to use Entra ID / DefaultAzureCredential)
dotnet user-secrets set "Cosmos:Endpoint" "https://<account>.documents.azure.com:443/"
dotnet user-secrets set "Cosmos:Key"      "<cosmos-key>"

# Blob Storage (connection string, or set Storage:ServiceUri + use Entra ID)
dotnet user-secrets set "Storage:ConnectionString" "<blob-connection-string>"
```

Non-secret defaults (database/container names, CORS origins, TTLs) live in
[appsettings.json](backend/src/MnaiWork.Api/appsettings.json). The database and containers are created
automatically on first run.

**Auth:** if `AzureAd:ClientId` is empty the API runs in **local dev mode** — a dev authentication
handler authenticates every request (the SPA sends an `X-Debug-User` header). Set the `AzureAd` section
to require real Entra ID tokens.

### 2. Run

```powershell
cd backend/src/MnaiWork.Api
dotnet run
```

The API listens on `http://localhost:5124` with Swagger at `/swagger`.

---

## Frontend

```powershell
cd frontend
npm install
npm run dev
```

Open `http://localhost:5173`. The Vite dev server proxies `/api` to the backend. Development uses the
same tenant-restricted Entra login as production; the SPA app registration must include
`http://localhost:5173` as a Single-page application redirect URI. The tenant is configured in
`frontend/.env.development`.

---

## Software factory workflow

1. The Agent turns the idea into acceptance criteria and a rendered Mermaid architecture diagram.
2. The user reviews it and sends exactly `APPROVE ARCHITECTURE`.
3. The Agent creates or resumes an immutable SourceZip revision and implements against the approved
  architecture. The latest Mermaid message is pinned into LLM context during long-conversation compaction.
4. E2B runs .NET restore/build/unit/integration tests and npm/Vitest/Vite, then starts the generated
  API and Vite preview together for Playwright E2E and desktop/mobile UI capture. The screenshots
  appear inline in chat.
5. The user requests UI changes or sends exactly `APPROVE UI`.
6. The Agent runs ARM what-if. Deployment requires a later exact `DEPLOY <projectSlug>` message.
7. Azure receives only tested packages. Deployment injects the API URL through `runtime-config.js`;
  generated backends use `DefaultAzureCredential` for Storage, Cosmos, and Key Vault through the App
  Service system-assigned managed identity. Deployment verifies a package fingerprint plus Blob,
  Cosmos, and Key Vault readiness before reporting success.

### Existing project iteration

Projects can be modified or extended in the **same conversation thread**. The Skill calls
`list_my_files`, selects the newest matching SourceZip, renders a revised architecture, and repeats all
architecture/UI/deployment approvals. Reusing the same slug incrementally updates deterministic Azure
resources and publishes newly tested packages. Cross-thread recovery is not currently supported because
there is no long-lived Project/Revision repository outside conversation artifacts.

The E2B template lives in [backend/sandbox/e2bdocker](backend/sandbox/e2bdocker/README.md). Azure setup,
the Cosmos deployment profile, identity roles, and publication details are documented in
[infra/README.md](infra/README.md).

---

## How document generation works

Instead of asking the model for raw HTML and rendering it in a browser sandbox, the tools expose a
**structured JSON contract**:

- `generate_pptx` → a `DeckSpec` (title, theme, and slides with layouts: `title`, `section`, `bullets`,
  `two-column`, `quote`, `closing`).
- `generate_docx` → a `DocSpec` (title, theme, and blocks: headings, paragraphs, bullet/numbered lists,
  quotes, tables, dividers).

The C# generators ([PptxGenerator](backend/src/MnaiWork.Api/Generation/PptxGenerator.cs),
[DocxGenerator](backend/src/MnaiWork.Api/Generation/DocxGenerator.cs)) render these specs into
well-designed, themed Office files using five built-in themes (`midnight`, `azure`, `sunset`, `forest`,
`mono`). Files are uploaded to Blob Storage and returned as download cards in the chat.

---

## Project structure

```
backend/
  MnaiWork.sln
  src/MnaiWork.Api/
    Agent/            # AgentRunner (ReAct loop), event bus, run queue, hosted service, tools
    Controllers/      # threads/messages, SSE run stream, file download
    Data/             # Cosmos context + repositories (System.Text.Json serializer)
    Generation/       # DeckSpec/DocSpec + PPTX/DOCX OpenXML generators + themes
    Storage/          # Blob storage + SAS download links
    Infrastructure/   # current-user, dev auth handler, JSON defaults
    Configuration/    # options
  src/MnaiWork.BuildWorker/ # fixed build/test/UI screenshot pipeline
  src/MnaiWork.E2BRunner/   # sandbox HTTP runner
  sandbox/e2bdocker/        # E2B template and local verification
  tools/
    GenCheck/         # dev: validates generated files against the OpenXML schema
    OpenAiSmoke/      # dev: validates streaming + function calling against the endpoint
infra/
  bootstrap/          # optional least-privilege Agent role setup
  generated-project/  # reviewed generated-app ARM/Bicep template
frontend/
  src/
    api/              # typed client + SSE consumer
    auth/             # MSAL wrapper (dev-mode aware)
    store/            # zustand chat store (streaming orchestration)
    components/       # sidebar, chat view, message list, composer, artifact card
```

## Dev utilities

```powershell
# Validate the OpenXML output (writes sample.pptx / sample.docx, prints validation issues)
dotnet run --project backend/tools/GenCheck -c Release

# Smoke-test streaming + function calling against the configured endpoint
dotnet run --project backend/tools/OpenAiSmoke
```

## Security notes

- Secrets are kept in user-secrets / environment variables, never in `appsettings.json`.
- E2B API key and template ID are read from Key Vault and are never sent into a sandbox.
- Generated applications use endpoint settings plus `DefaultAzureCredential`; Storage shared-key auth
  and Cosmos local auth are disabled by ARM.
- Project repair builds reuse an isolated E2B sandbox briefly for warm dependency caches; each build
  uses a clean workspace and receives no Agent Azure/Cosmos/Key Vault credentials.
- The dev auth handler is for local development only. In production, configure `AzureAd` so the API
  validates real Entra ID tokens.
- Download links are short-lived SAS URLs; if SAS cannot be minted the API falls back to an
  authenticated proxy route.
- This is a single-instance design (in-memory run queue + event bus). To scale horizontally, replace
  them with a durable queue and Redis pub/sub.
