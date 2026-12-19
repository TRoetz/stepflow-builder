# AGENTS.md — StepFlow Builder

Guidance for AI coding agents (and humans) working in this repository. It covers: what the project is, how to build/run/test it, the complete **StepFlow ASL dialect** (our DSL flavor of Amazon States Language), how to author StepFunctions that execute on this engine, every feature surface, conventions, and pitfalls.

Read `SKILL.md` (compact agent operations guide), `FEATURES.md` (capability inventory), `docs/StepFlow_Usage_Guide.md` (node catalog + 10 end-to-end scenarios) and `docs/UserManual.md` (engine internals) before non-trivial work.

---

## Table of contents

1. [Project overview](#1-project-overview)
2. [Hosts, ports & quick start](#2-hosts-ports--quick-start)
3. [Build / run / test commands](#3-build--run--test-commands)
4. [Repository layout](#4-repository-layout)
5. [The StepFlow ASL dialect (the DSL)](#5-the-stepflow-asl-dialect-the-dsl)
6. [Resource schemes — all fifteen](#6-resource-schemes--all-fifteen)
7. [Authoring & executing StepFunctions — recipes](#7-authoring--executing-stepfunctions--recipes)
8. [Human-in-the-loop: HumanTask & FormCapture](#8-human-in-the-loop-humantask--formcapture)
9. [Data layer: EAV, contracts, forms](#9-data-layer-eav-contracts-forms)
10. [DataExchange profiles](#10-dataexchange-profiles)
11. [Named rules catalog](#11-named-rules-catalog)
12. [AI integration](#12-ai-integration)
13. [Dynamic APIs](#13-dynamic-apis)
14. [Workspace, ACLs & identity](#14-workspace-acls--identity)
15. [Solution packaging (export/import)](#15-solution-packaging-exportimport)
16. [Configuration reference](#16-configuration-reference)
17. [Testing](#17-testing)
18. [Code style & repo conventions](#18-code-style--repo-conventions)
19. [Security considerations](#19-security-considerations)
20. [Pitfalls & dialect deviations from AWS ASL](#20-pitfalls--dialect-deviations-from-aws-asl)
21. [Where to go deeper](#21-where-to-go-deeper)

---

## 1. Project overview

StepFlow Builder is a **self-hosted workflow platform** in one repo:

- A **durable execution engine** (.NET 10 / ASP.NET Core) that runs state machines written in an **Amazon States Language (ASL) dialect**. Every state transition is checkpointed to disk (`flow-state/`); executions survive restarts, and suspended executions (human tasks, waits) **auto-resume on app boot**.
- A **visual designer** (React 18 + xyflow/React Flow v12 + Zustand + Tailwind + Monaco + ELKJS) for building flows with drag-and-drop nodes, live validation, undo/redo, auto-layout and AI assistance.
- A **REST API** and an **MCP server** (`/mcp`) so scripts, apps and AI agents can create, run, inspect and complete workflows without the UI.
- A **data layer**: file-based EAV attribute store, versioned entity contracts (attribute domains + schema definitions), validated forms, staged DataExchange pipelines.
- A **named rules catalog** (5 kinds), **dynamic API designer**, **workspace tree with per-node ACLs**, **identity/authorization**, **Scope Analyzer** (server-side AI agent), and **solution packaging** for moving an entire environment between machines as one JSON file.

It stands in for: AWS Step Functions / Azure Logic Apps (same ASL dialect, self-hosted), SSIS packages (converter pipeline in `StepFunctionsApp/Converters/`), cron/glue scripts (DataExchange), email+spreadsheet approvals (`HumanTask`), form backends (`FormCapture` + forms), decision logic scattered in code (rules catalog), and manual environment deployment (solution packages).

Honest scope limits: single-host .NET app (flow-state store: disk, SQLite or Redis); `sql://` targets **local SQLite files only** (remote DBs via HTTP APIs); UI panels are operator tooling while the form-capture page is shareable with end users.

---

## 2. Hosts, ports & quick start

| Host | Port | What it serves | Start with |
|---|---|---|---|
| Main app (`StepFunctionsApp`) | `http://localhost:5001` (bound per `DynamicApi` appsettings; override `DynamicApi__ListenAddress`) | Flow engine REST API, MCP server (`/mcp`), human tasks, forms, DataExchange, dynamic APIs; serves built UI at `/` when `dist/` is copied next to it | `dotnet run --project StepFunctionsApp` |
| Fake test host (`Stepflow-Builder-Tests`) | `http://localhost:5095` (fixed in its `Program.cs`) | Fake commerce/data APIs under `/api/fake/*` used by sample flows and DataExchange fixtures | `dotnet run --project StepFunctionsApp/Stepflow-Builder-Tests` |
| Dynamic API host (`DynamicApiHost`) | `http://localhost:5002` | Standalone host exposing *published* dynamic APIs outside the builder | `dotnet run --project DynamicApiHost` |
| UI dev server (Vite) | `http://localhost:3001` | Designer with HMR; proxies `/api` → :5001 | `cd StepFlow-UI && npm install && npm run dev` |

- One-command dev launcher (backend + fake host + frontend): `.\start.ps1` from repo root.
- Health check: `GET http://localhost:5001/api/health` (liveness + flow-state store status).
- Docker Compose showcase (frontend + dynamic API host + backend): `docker-example/`.

---

## 3. Build / run / test commands

### Backend (.NET 10)

```powershell
dotnet run --project StepFunctionsApp                     # run main app (engine + REST + MCP + UI)
dotnet run --project StepFunctionsApp/Stepflow-Builder-Tests  # fake test APIs on :5095
dotnet run --project DynamicApiHost                       # published dynamic APIs on :5002
dotnet build StepFunctionsApp/StepFunctionsApp.csproj    # compile
dotnet test  StepFunctionsApp/StepFunctionsApp.Tests/StepFunctionsApp.Tests.csproj  # xunit suite
dotnet pack <proj> -o nupkgs                              # pack a component library (see §4 packages)
```

There is **no root .sln** — target projects directly. The component demos build via `Stepflow-Components-Test/Stepflow-Components-Test.slnx`.

### Frontend (`StepFlow-UI/`)

```powershell
cd StepFlow-UI
npm install
npm run dev        # Vite dev server :3001, HMR, proxies /api → :5001
npm run build      # tsc -b && vite build → dist/ (postbuild copies dist)
npm run preview    # preview production build
npm run lint       # ESLint (.ts/.tsx)
npm test           # Vitest watch mode
npx vitest run     # one-shot
npx vitest run --reporter=verbose
```

### Deploy

```powershell
.\deploy.ps1                                            # → C:\stepflow-builder, Debug+Release
.\deploy.ps1 -TargetDir D:\stepflow -Configuration Release -Zip
.\deploy.ps1 -Mode Binary -TargetDir C:\stepflow-app -SelfContained -Zip   # no compile/node/git at target
```

`deploy.ps1` runs preflight checks (SDK/Node, free ports), ensures the `nupkgs\` feed, copies/publishes, builds UI, then smoke-tests by booting the backend and requiring `GET /api/flows` = 200 (`-SkipSmoke` disables; needs 5001/5101 free). Source deployments start with their own `start.ps1`; binary deployments with `start-binary.ps1`. Measured sizes: framework-dependent ~73 MB/app, self-contained ~178 MB/app.

### Smoke / E2E scripts

| Script | Purpose |
|---|---|
| `smoke/prod_deploy_check.py` | Acceptance gate: re-run smoke suite against prod URLs after import |
| `smoke/e2e_council.py` | End-to-end council-fees scenario |
| `smoke/ui_form_submit.mjs` | UI form submission E2E |
| `smoke/mcp-parity/` | MCP parity checks |
| `e2e-parity-check.py` (root) | Parity check |
| `smoke/ai-exec/stub-llm.py` | Stub LLM for AI-dependent runs |

---

## 4. Repository layout

```
stepflow-builder/
├── StepFunctionsApp/              ← .NET 10 backend + Program.cs (wires everything, serves UI from dist/)
│   ├── Controllers/               ← Flows, DynamicApis, EavRows, FormCapture, Forms, AiProxy, Analyzer, DecisionRouter, …
│   ├── Identity/                  ← ported Windshift account/authorization model (standalone or windshift master)
│   ├── Analyzer/                  ← Scope Analyzer agent service + OpenAI-compatible chat client
│   ├── Mcp/                       ← MCP tool classes: FlowTools, HumanTaskTools, FormCaptureTools, FormTools,
│   │                                 MetaDataTools, EavTools, DynamicApiTools, SolutionTools, RuleTools,
│   │                                 AnalyzerTools, VisualizationTools
│   ├── Visualization/             ← FlowMermaidExporter (ASL → mermaid flowchart TD)
│   ├── Workspace/                 ← WorkspaceStore (org → project → sub-project tree, ACLs)
│   ├── forms/                     ← FormCaptureService
│   ├── DecisionRouter/            ← decision router engine + config store
│   ├── Stepflow-Builder-Tests/    ← fake test host (:5095), /api/fake/*
│   ├── StepFunctionsApp.Tests/    ← xunit test suite
│   ├── flow-state/                ← execution checkpoints + human-task records (runtime data)
│   ├── eav-data/                  ← EAV domains as JSON files
│   ├── workspace-data/            ← workspace tree: <sub>/flows/{flowId}/{flow.json,meta.json}, data-exchange/
│   └── appsettings.json           ← all configuration (see §16)
├── StepFlow-UI/                   ← React frontend (Vite + xyflow + Zustand + Tailwind + Monaco + ELKJS)
│   └── src/{components,services,stores,styles,test}/
├── StepFlow.Asl/                  ← ★ the DSL engine (NuGet package StepFlow.Asl)
│   ├── StatesLanguageModels.cs    ← ASL model: StateMachineDefinition, StateDefinition, StateType, ChoiceRule, RetryRule, CatchRule
│   ├── StepFunctionInterpreter.cs ← state execution, payload pipeline, context object (:644), choice ops (:417)
│   ├── StepFunctionService.cs     ← execution registry, background queue, auto-resume
│   ├── ResourceInvoker.cs         ← CompositeResourceInvoker — dispatches the 15 resource schemes
│   ├── FlowStateStore.cs          ← checkpoint store (disk / SQLite / Redis)
│   ├── HumanTasks.cs, HumanTaskCompletionProviders.cs
│   ├── RuleEngineService.cs (sql rules, SQLite), MicrosoftRulesEngineService.cs, JsonataProcessor.cs
│   ├── SqlDataSourceResolver.cs   ← sql:// logical-name binding + env expansion
│   ├── SshCommandService.cs, SshHostStore.cs, FetchRemoteFilesService.cs
│   ├── ScriptExecutionService.cs, BpmnConverter.cs (BPMN/SSIS import)
│   └── FlowDescriptor.cs          ← canvas descriptor model
├── StepFlow.DataExchange/         ← profile pipeline engine (store, file-watch, sources, stages, executor)
├── StepFlow.DynamicApi.Core/      ← dynamic API matching/dispatch + EAV GET mapping (shared)
├── StepFlow.Eav/                  ← EAV registry + JSON row store + query language
├── StepFlow.Forms/                ← form definition stores (JSON file / SQLite) + validation
├── StepFlow.Metadata/             ← schema definitions + attribute domains (SQLite)
├── StepFlow.Transform/            ← DuckDB transform service (shared by ASL + DataExchange)
├── DynamicApiHost/                ← standalone host for published dynamic APIs (:5002)
├── docker-example/                ← Docker Compose showcase + Dockerfiles
├── smoke/                         ← smoke/E2E scripts + exported templates (templates-export/*.json)
├── docs/                          ← Usage Guide, UserManual, Dynamic-API, BPMN converter guide, buildspecs
├── templates-export/ (in smoke/)  ← 5 ready-made flow templates (human-task-approval, refund-review,
│                                    data-exchange-pipeline, dynamic-api-roundtrip, eav-row-processing)
├── start.ps1 / start-binary.ps1 / deploy.ps1
├── SKILL.md                       ← compact agent operations guide (MCP tools, REST table, patterns)
├── FEATURES.md                    ← capability inventory ("what it can replace")
└── README.md                      ← project layout, tech stack, getting started
```

Component packages (NuGet, reusable in other apps): `StepFlow.Asl` (references everything), `StepFlow.DataExchange`, `StepFlow.DynamicApi.Core`, `StepFlow.Eav`, `StepFlow.Forms`, `StepFlow.Metadata`, `StepFlow.Transform` (leaf). Demo consumers: `Stepflow-Components-Test/Demos.StepFlow.*`.

---

## 5. The StepFlow ASL dialect (the DSL)

This is the language you author StepFunctions in. It is **Amazon States Language with extensions**: the ten core state semantics match ASL, plus two custom state types (`HumanTask`, `FormCapture`) and fifteen self-hosted resource schemes that replace AWS service integrations.

### 5.1 Flow definition envelope

A flow is one JSON document — the same file the canvas exports, MCP saves, REST registers, and the workspace stores:

```json
{
  "Comment": "optional human note",
  "StartAt": "FirstState",
  "States": { "<stateName>": { "Type": "...", ... } },
  "Version": "1.0",
  "TimeoutSeconds": null,
  "QueryLanguage": "JSONPath"
}
```

- `StartAt` is required; it must name an existing state.
- `Version` defaults to `"1.0"`; `TimeoutSeconds` is a whole-machine timeout (`null` = none).
- `QueryLanguage`: `"JSONPath"` (default) or `"JSONata"`.
- **Keys are case-insensitive** (Json.NET binding). The docs standardize on PascalCase (`"Type"`, `"Resource"`, `"Next"`); MCP emits camelCase (`type`, `resource`, `next`). Both run identically. **State names (dictionary keys) keep their original casing** — references must match exactly.
- Every non-terminal state needs `"Next": "<stateName>"` or `"End": true`. Dangling `next`/choice targets surface as errors **at run time**, not save time.
- **Step naming contract (enforced at save/register):** every state name must be a meaningful, human-readable business name describing the action the step performs — PascalCase or kebab verb-object (`ValidateOrder`, `Approve-Invoice`, `BookStock`). Placeholder names (raw UUIDs, `State1`, `New Step`, `Untitled`, bare numbers) are **rejected** by `FlowNamingValidator` (`StepFlow.Asl/FlowNamingValidator.cs`) at `POST /api/flows`, the workspace save endpoint and MCP `save_flow`. Author a `Comment` on every state stating its business purpose so the flow reads as documentation. The UI derives state keys from node labels the same way (node id == state key).

### 5.2 The ten state types

`StateType` enum in `StepFlow.Asl/StatesLanguageModels.cs`. Common optional fields on **every** state: `comment`, `inputPath`, `outputPath`, `resultPath`, `parameters`, `resultSelector`, and (Task states) `retry[]` / `catch[]`.

| Type | Key fields | Behavior |
|---|---|---|
| `Task` | `resource` (URI — §6), `timeoutSeconds?`, `heartbeatSeconds?` | Invokes a resource; the result (JToken) becomes the next state's input |
| `Pass` | `result?` (any JSON) | Forwards input unchanged, or emits static `result`. Named checkpoint for routing/debugging |
| `Choice` | `choices[]`, `default?` | Evaluates rules top-to-bottom, first match wins; no match + no default → `States.NoChoiceMatched` |
| `Wait` | `seconds?` \| `timestamp?` \| `secondsPath?` \| `timestampPath?` | Pauses execution — **durable across restarts** |
| `HumanTask` | `task` (`title`, `assignee` read out), `completion` (`{"type":"api"\|"file", "directory?", "fileName?"}` default api; file mode default `{taskId}.json`), `resultPath?` | Suspends until a person completes it (§8). Requires `next` or `end: true` |
| `FormCapture` | `task` (same shape), `completion: {"type":"form"}` (API only — no file drop) | Suspends until a bound form is filled and submitted; submission validates against the attribute contract (§8/§9) |
| `Succeed` | `result?` | Terminates successfully with optional output data |
| `Fail` | `error` (required), `cause?` | Terminates with error code + human-readable cause |
| `Parallel` | `branches[]` (each `{startAt, states}`), `maxConcurrency?` | Runs branches concurrently; all must complete before `next` |
| `Map` | `itemsPath` (`$.array`), `iterator` (sub-definition run per item), `maxConcurrency?` | Iterates an array running the iterator per element |

Nested sub-definitions (`branches[]`, `iterator`) are full `{startAt, states}` documents; their internal states may use every type including nested `Parallel`/`Map`.

### 5.3 Payload shaping pipeline

Every state shapes its payload in this **fixed order**:

```
Input → [InputPath] → [Parameters] → (invoke resource) → [ResultSelector] → [ResultPath] → [OutputPath] → Next State
```

- **`InputPath`** — restricts what the state receives (rest of payload preserved).
- **`Parameters`** — builds the resource input from a template.
- **`ResultSelector`** — reshapes the raw result before merge.
- **`ResultPath`** — where the result merges: omitted/`"$"` replaces the whole payload; `"$.aiDecision"` merges under that key; `"$.results[0]"` targets an array slot.
- **`OutputPath`** — restricts what the *next* state receives (everything else stripped).

**Template syntax (JSONPath mode — default):**

| Written as | Meaning |
|---|---|
| `"orderId.$": "$.order.id"` | Property name ends in `.$`; value is a JSONPath resolved against the **state input** |
| `"timestamp.$": "$$.Execution.StartTime"` | Value starting with `$$` resolves against the **execution context** |
| `"currency": "USD"` | Any other string stays **literal** |

**JSONata mode** (`"QueryLanguage": "JSONata"` on the definition): the whole template object is evaluated as **one JSONata expression** — no `.$` suffixes. Example: `"parameters": { "expression": "$.items ~> |$|...", "input_data.$": "$" }`.

### 5.4 Execution context object

`$$.` paths resolve against exactly this object (`StepFunctionInterpreter.cs:644`, `BuildContextObject`):

```json
{
  "Execution":    { "Id": "...", "StartTime": "2026-12-19T...O" },
  "State":        { "Name": "...", "EnteredTime": "2026-12-19T...O" },
  "StateMachine": { "Id": "..." }
}
```

So `$$.Execution.Id`, `$$.Execution.StartTime`, `$$.State.Name`, `$$.State.EnteredTime`, `$$.StateMachine.Id` are the recognized context fields. (AWS ASL exposes more — e.g. `Execution.Input`, `State.RetryCount` — this dialect does **not**.)

Execution IDs are 12 hex chars (`Guid N`-format truncated — `ExecutionModels.cs:15`); parallel-branch sub-executions get ids `<execId>-b<8>`, Map items `<execId>-m<index>`.

### 5.5 Choice rules

Each rule: `{ "Variable": "$.x", "<operator>": <value>, "Next": "StateName" }`, evaluated top-to-bottom.

**Structured operators:**

| Group | Operators |
|---|---|
| String | `StringEquals`, `StringEqualsPath` (compare against another path), `StringGreaterThan`, `StringLessThan`, `StringMatches` |
| Numeric | `NumericEquals`, `NumericGreaterThan`, `NumericGreaterThanEquals`, `NumericLessThan`, `NumericLessThanEquals` |
| Boolean | `BooleanEquals` |
| Timestamp | `TimestampEquals`, `TimestampGreaterThan`, `TimestampLessThan` (ISO 8601) |
| Type/presence | `IsPresent`, `IsNull`, `IsString`, `IsNumeric`, `IsBoolean` |

**Combinators:** `And: [rule, ...]`, `Or: [rule, ...]`, `Not: rule` — nest freely; combinators carry their own `Next`.

**JSONata escape hatch:** a rule may instead carry `"Expression": "<jsonata>"` — evaluated against the state input; **truthy result = match**. It takes precedence over structured rules on the same rule.

> ⚠️ `StringMatches` is a **wildcard glob**, not raw regex: `*` → `.*`, everything else regex-escaped, anchored `^...$` (`StepFunctionInterpreter.cs:417`). `"*.company.com"` matches any email ending in `.company.com`. (AWS ASL uses regex here — do not port regex patterns verbatim.)

### 5.6 Retry & Catch (Task states)

```json
"Retry": [
  { "ErrorEquals": ["States.TaskFailed"], "IntervalSeconds": 2, "MaxAttempts": 3, "BackoffRate": 2.0 },
  { "ErrorEquals": ["States.ALL"],        "IntervalSeconds": 1, "MaxAttempts": 5, "BackoffRate": 1.5 }
],
"Catch": [
  { "ErrorEquals": ["States.TaskFailed"], "Next": "HandleError", "ResultPath": "$.errorDetail" },
  { "ErrorEquals": ["States.ALL"],        "Next": "LogAndFail" }
]
```

| Retry field | Default | Meaning |
|---|---|---|
| `ErrorEquals` | — | Errors triggering retry; `States.ALL` matches everything |
| `IntervalSeconds` | 1 | Initial wait before first retry |
| `MaxAttempts` | 3 | Maximum attempts |
| `BackoffRate` | 2.0 | Interval multiplier between attempts |

Catch: first matching catcher wins; `ResultPath` optional (omit → error info replaces payload). Retry rules are evaluated before catch rules.

### 5.7 Built-in error codes

| Code | Cause |
|---|---|
| `States.Runtime` | Invalid state machine definition |
| `States.Timeout` | Task or execution exceeded its timeout |
| `States.TaskFailed` | Resource invocation failed (also `SubFlow.Failed` wrapper, `Unknown internal resource`, …) |
| `States.NoChoiceMatched` | No choice rule matched and no `Default` |
| `States.BranchFailed` | A parallel branch failed |

Plus per-scheme codes (`Ssh.*`, `Fetch.*`, `Messaging.*` — §6) and `{ "error": "..." }` JSON from MCP tools (never exceptions).

### 5.8 Durability & recovery

- Every state transition is checkpointed (`flow-state/`; provider per `FlowState:Provider` = `disk` | SQLite | Redis). Terminal records survive restarts.
- Suspended executions (HumanTask, FormCapture, Wait) **auto-resume on app boot** (`FlowState.AutoResume: true`).
- `stop_execution` / `POST …/stop` cancels in-flight runs; they finish as **Aborted** ("Stopped by user") and are persisted so recovery won't resurrect them.
- Deleting a flow unregisters it in memory; in-flight executions keep their captured definition and continue; durable recovery re-registers while execution records exist. Use `delete_execution` to remove checkpoints.
- Execution statuses (`ExecutionStatus` enum): `Running` / `Succeeded` / `Failed` / `Aborted` (user-stopped, "Stopped by user") / `Suspended` / `TimedOut`.


### 5.9 Companion files: ASL definition + layout metadata

A flow is never a single blob. The workspace stores, and the project export writes, **two companion documents** so the executable definition stays pure and the canvas metadata can evolve independently:

| File | Contents | Consumers |
|:-----|:---------|:----------|
| `flow.json` (workspace) / `stepflow.json` (project export) | Pure ASL: `{ startAt, states }` — no canvas keys | engine, MCP, REST |
| `layout.json` | Canvas metadata: `{ nodes: { "<stateName>": { label, position } } }` | designer UI only |
| `meta.json` (workspace) / `project.json` (export) | Flow name, description, timestamps / file pointers + active environment | catalog, UI |

- The designer sends layout as `canvas` (or `layout`) in the save payload; the backend persists it to `layout.json` and strips it from `flow.json`. `GET` returns `definition` and `layout` as separate fields.
- Legacy flows embedded layout inside `flow.json` as a `canvas` property; the API surfaces those as `layout` and removes them from the returned definition. A subsequent save migrates the files.
- Saves that carry no layout (e.g. MCP `save_flow`) leave an existing `layout.json` untouched, so agent updates never destroy designer positions.
- Project export (`save-project` / `load-project`) round-trips both: `load-project` returns `layout` **and** the parsed `stepflow.json` definition.

---

## 6. Resource schemes — all fifteen

`CompositeResourceInvoker.InvokeAsync` (`StepFlow.Asl/ResourceInvoker.cs`) dispatches on the `resource` URI scheme:

| # | Scheme | URI form | Input contract | Output / notes |
|---|---|---|---|---|
| 1–2 | `http://`, `https://` | any URL | **Simple mode:** input object is the body (POST) or query params (GET). **Structured mode:** `Parameters` carries `"__handler": "http"`, `method`, `query`, `headers`, `body`, `auth: { type: "Bearer"\|"OAuth", token }` | Response JSON becomes state result |
| 3 | `rule://` | `rule://<ruleId>?eav=<entity>` | Rule parameters object; optional EAV mapping of dynamic JSON to a strict entity dictionary | SQL-expression rule result (SQLite-backed). Rule ids looked up **case-insensitively** (`Uri.Host` lowercases) |
| 4 | `rules://` | `rules://<workflowName>` | Facts object | Microsoft RulesEngine workflow result |
| 5 | `transform://` | `transform://<operation>` | `transform://query`: `{ sql, parameters? }`; `transform://jsonata`: `{ expression, input_data }`; other named operations / scripts | DuckDB result — batch SQL, joins, aggregations |
| 6 | `ai://` | any path (ignored) | `{ prompt }` **or** `{ messages: [{role,content}] }` (≥1 required) + optional `provider?`, `baseUrl?`, `model?`, `maxTokens?`, `temperature?`; unset → appsettings `Ai:` defaults (default lmStudio @ `http://localhost:1234`; empty model auto-detects first id from `{baseUrl}/v1/models`, Ollama via `/api/tags`) | Success → `{ answer }`. **Every failure returns HTTP 200 + `{ isError: true, errorMessage }`** — never throws. Check `isError` before trusting output |
| 7 | `flow://` | `flow://<flowId>` | Sub-flow input object | Synchronous child execution; failed child throws its error code or `SubFlow.Failed` |
| 8 | `tool://` | `tool://<toolName>` | Input object | POSTs to `{Callback:BaseUrl or management port}/api/tools/{toolName}/execute` |
| 9 | `internal://` | `internal://echo`, `internal://engine/status`, `internal://rules/status`, `internal://transform/status` | — | `echo` deep-clones input, zero dependencies — **use for smoke tests**; any other path → `States.TaskFailed: Unknown internal resource` |
| 10 | `dataexchange://` | `dataexchange://<profileId>` | Profile input (or `{ filePath }` via file-drop monitor) | Result reports at least `success`, `rowsIn`, `rowsOut` (§10) |
| 11 | `ssh://` | `ssh://<hostName>` | `{ command?, override?, timeoutSeconds? }` — hosts from curated `ssh_hosts.json` (`GET /api/ssh/hosts`) | `{ host, command, exitCode, stdout, stderr, durationMs }`. AI safety review before execution, **fails closed**; `"override": true` bypasses deliberately; timeout default 30s. Errors: `Ssh.NoHost`, `Ssh.HostNotFound`, `Ssh.NoCommand`, `Ssh.SanityCheckFailed`, `Ssh.CommandBlocked`, `Ssh.CommandFailed` |
| 12 | `fetch://` | `fetch://<hostName>?proto=scp\|sftp\|ftp\|xcopy` | `{ sourcePath, destDir, timeoutSeconds? }` (default 120s); wildcards `*`/`?` (not on SCP) | `{ host, protocol, files: [{remotePath, localPath, sizeBytes}], fileCount, durationMs }`. Errors: `Fetch.HostNotFound`, `Fetch.UnsupportedProtocol`, `Fetch.NoSource`, `Fetch.NoDest`, `Fetch.GlobUnsupported`, `Fetch.MissingShare`, `Fetch.UnsupportedOs`, `Fetch.Timeout`, `Fetch.DownloadFailed` |
| 13 | `sql://` | `sql://<connectionString-or-logical-name>` | `{ query }` **required**. Local SQLite only (absolute/relative path, `file:` URI, or `Data Source=<path>`); remote connection strings fail explicitly | SELECT/WITH → `{ rows: [...], count }`; other statements → `{ changes: n }`. **Logical names**: non-file arguments resolve via appsettings `SqlDataSources` (`"fees": "fees.db"`, env vars `%VAR%`/`${VAR}` expand) so flows stay portable; literal paths win when the file exists. **No `@param` binding, no `{{node.field}}` interpolation** — wire dynamic values upstream via JSONata/`.$` |
| 14 | `eav://` | `eav://<entityType>` | `{ operation?, values?, rowKeyId? }` — `read` (default) / `write` / `update` / `patch` / `delete` | `read` → bare JArray of rows (append order); `write` (explicit `values` or `"values.$": "$"`) → `{ count }`; `update`/`patch` (need `rowKeyId`) → `{ updated\|patched: true }`; `delete` → `{ removed: true }` (§9.1) |
| 15 | `queue://` | `queue://<queueName>` | **receive** (default): `{ waitSeconds? }` (0–3600, clamped). **send**: `{ operation: "send", body, messageId?, contentType?, properties? }` — simple mode: any other fields become the message body | receive → envelope `{ provider, queue, messageId, contentType, properties, receivedAtUtc, body }` (`body` = parsed JSON, or raw text for non-JSON content types); send → `{ provider, queue, operation, messageId, contentType, sentAtUtc }`. RabbitMQ: engine-created queues are durable **quorum** queues (`x-queue-type=quorum`); existing queues are never redeclared (passive check first, so classic/pre-created queues keep working). At-least-once: messages are acked only after the flow processes them; **duplicate detection** keys on messageId (else SHA-256 of the body) within `Messaging:DuplicateDetection:WindowSeconds` — a duplicate errors `Messaging.DuplicateMessage`, or returns `{ duplicate: true, skipped: true }` when `OnDuplicate: "skip"`. Broker binding: appsettings `Messaging:` (`Provider` `rabbitmq`/`servicebus`, per-queue overrides under `Queues`, `%ENV%`/`${ENV}` password expansion). Empty queue after the wait → `Messaging.NoMessage` (Catch it to poll on a schedule); unknown queue on receive → `Messaging.QueueNotFound`; malformed JSON body → consumed without requeue + `Messaging.MessageParseFailed` |

---

## 7. Authoring & executing StepFunctions — recipes

### 7.1 The definition is the product

One canonical artifact: **the ASL JSON document**. The canvas, MCP `save_flow`, REST `POST /api/flows`, and workspace `flow.json` files all read/write the same shape. A flow is "executable via this solution" the moment it is registered — then run it through any of the channels below.

### 7.2 Register + run via REST (no MCP client needed)

```bash
# 1. Register (body: { name?, description?, id?, startAt?, states: {…} } or { …, definition: { startAt, states } })
curl -s -X POST http://localhost:5001/api/flows \
  -H 'Content-Type: application/json' -d @myflow.json

# 2. Run synchronously (waits for final output)
curl -s http://localhost:5001/api/flows/execute-sync/<flowId> \
  -H 'Content-Type: application/json' -d '{"input": {"orderId": "42"}}'

# 2'. Or run async + poll
curl -s -X POST http://localhost:5001/api/flows/execute/<flowId> \
  -H 'Content-Type: application/json' -d '{"input": {}}'
curl -s http://localhost:5001/api/flows/executions/<executionId>

# Inspect / manage
curl -s http://localhost:5001/api/flows                      # list
curl -s http://localhost:5001/api/flows/<id>/definition      # one definition
curl -s http://localhost:5001/api/flows/<id>/mermaid         # mermaid flowchart TD
curl -s -X DELETE http://localhost:5001/api/flows/<id>       # unregister (in-flight runs continue)
curl -s -X POST http://localhost:5001/api/flows/executions/<id>/stop
curl -s -X POST http://localhost:5001/api/flows/executions/<id>/resume
```

Aliases: `/api/state-machines/...` mirrors the flows routes.

> ⚠️ Raw `POST /api/flows` registers **into memory only** and vanishes on restart. For persistence use MCP `save_flow` (writes to the workspace sub-project), the UI Save, or seed `Flows/*.json` (loaded at startup).

### 7.3 Register + run via MCP (preferred for agents)

MCP server: `http://localhost:5001/mcp` — **streamable HTTP, stateless**: every call is a plain JSON-RPC 2.0 POST with `Content-Type: application/json` and `Accept: application/json, text/event-stream`; responses framed as SSE `data:` lines. No session handshake.

```json
{ "mcpServers": { "stepflow": { "url": "http://localhost:5001/mcp" } } }
```

Manual call without a client:

```bash
curl -s http://localhost:5001/mcp \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

Core flow lifecycle tools (full table in `SKILL.md` §2):

| Tool | Purpose |
|---|---|
| `save_flow(name, statesJson, startAt?, description?, subProjectPath?)` | **Upsert by name** — re-saving replaces the definition. Persists to the workspace sub-project (survives restarts, shows in UI catalog). Validates JSON parses, non-empty, `startAt` exists |
| `get_flow(idOrName)` | Full camelCase definition — re-importable into the canvas unchanged |
| `list_flows` / `delete_flow(idOrName)` | Catalog / unregister |
| `run_flow(idOrName, inputJson?)` | **Synchronous**: `{ executionId, status, output, errorCode, errorMessage, history[] }`. Hits a pending HumanTask/FormCapture → status `Suspended` |
| `get_execution(executionId)` | Full record incl. `history[]` transitions; works for running/suspended/terminal; terminal records survive restarts |
| `list_executions` / `stop_execution` / `resume_execution` / `delete_execution` | Management |
| `flow_to_mermaid(idOrName? \| definitionJson?)`, `system_to_mermaid()` | Headless diagrams (Task/Pass=box, Choice=diamond, Wait=hexagon, HumanTask/FormCapture=parallelogram, Succeed/Fail=stadium; `flow://` becomes links) |

Conventions: errors are JSON `{ "error": "…" }`, never exceptions. Give flows **descriptive kebab-case names** and a 1–2 sentence `description` (omitted → engine derives a one-line summary from the states). Keep a copy of `get_flow` output before replacing production flows.

### 7.4 Via files

- **Seed flows**: drop ASL JSON in `StepFunctionsApp/Flows/*.json` — loaded at startup. Optional `name`/`description` fields win over file name/derived summary.
- **Workspace flows**: `<workspace-root>/<org>/<project>/<sub>/flows/<flowId>/flow.json` (camelCase ASL) + `meta.json`. Workspace root = appsettings `Workspace:RootDirectory` (default `workspace-data`).
- **Templates**: `smoke/templates-export/*.json` — five ready-made starting points (human-task-approval, refund-review, data-exchange-pipeline, dynamic-api-roundtrip, eav-row-processing).
- **Canvas round-trip**: the React designer exports/imports the same JSON; `get_flow.definition` is re-importable unchanged.

### 7.5 Worked example — dependency-free smoke flow

Always smoke-test a new flow with `internal://echo` first (no external dependencies):

```json
{
  "Comment": "Smoke: echo input through a checkpoint",
  "StartAt": "Echo",
  "States": {
    "Echo": {
      "Type": "Task",
      "Resource": "internal://echo",
      "ResultPath": "$.echoed",
      "Next": "Done"
    },
    "Done": { "Type": "Succeed", "Result.$": "$" }
  }
}
```

Register → `run_flow` → expect `status: "Succeeded"`, `output.echoed` = your input.

### 7.6 Worked example — order pipeline with validation, AI review, approval gate

```json
{
  "Comment": "Order processing: rule validation → AI review for high value → human approval → fulfillment",
  "StartAt": "ValidateOrder",
  "States": {
    "ValidateOrder": {
      "Type": "Task",
      "Resource": "rule://CheckCredit?eav=Order",
      "Parameters": { "orderId.$": "$.id", "amount.$": "$.amount", "customerId.$": "$.customerId" },
      "ResultPath": "$.validation",
      "Next": "IsApproved",
      "Catch": [ { "ErrorEquals": ["States.ALL"], "Next": "LogError" } ]
    },
    "IsApproved": {
      "Type": "Choice",
      "Choices": [ { "Variable": "$.validation.approved", "BooleanEquals": true, "Next": "HighValueReview" } ],
      "Default": "RejectOrder"
    },
    "HighValueReview": {
      "Type": "Choice",
      "Choices": [ { "Variable": "$.amount", "NumericGreaterThanEquals": 1000, "Next": "AIReview" } ],
      "Default": "ProcessOrder"
    },
    "AIReview": {
      "Type": "Task",
      "Resource": "ai://decision",
      "Parameters": { "question": "Should this high-value order be approved?", "context.$": "$" },
      "ResultPath": "$.aiReview",
      "Next": "AIApproved"
    },
    "AIApproved": {
      "Type": "Choice",
      "Choices": [ { "Variable": "$.aiReview.meetsThreshold", "BooleanEquals": true, "Next": "ProcessOrder" } ],
      "Default": "ManualApproval"
    },
    "ManualApproval": {
      "Type": "HumanTask",
      "Task": { "title": "Approve high-value order", "assignee": "finance" },
      "Completion": { "Type": "api" },
      "ResultPath": "$.approval",
      "Next": "ProcessOrder"
    },
    "ProcessOrder": {
      "Type": "Task",
      "Resource": "https://fulfillment.example.com/ship",
      "Parameters": { "__handler": "http", "method": "POST", "body": { "orderId.$": "$.id" } },
      "Retry": [ { "ErrorEquals": ["States.TaskFailed"], "IntervalSeconds": 2, "MaxAttempts": 3, "BackoffRate": 2.0 } ],
      "Next": "Done"
    },
    "Done": { "Type": "Succeed" },
    "RejectOrder": { "Type": "Fail", "Error": "OrderRejected", "Cause": "Did not pass validation" },
    "LogError": { "Type": "Task", "Resource": "internal://echo", "End": true }
  }
}
```

### 7.7 Worked example — iteration & concurrency

```json
{
  "StartAt": "ProcessAll",
  "States": {
    "ProcessAll": {
      "Type": "Map",
      "ItemsPath": "$.orders",
      "MaxConcurrency": 5,
      "Iterator": {
        "StartAt": "One",
        "States": { "One": { "Type": "Task", "Resource": "rule://ProcessSingleOrder", "End": true } }
      },
      "ResultPath": "$.results",
      "Next": "CheckStock"
    },
    "CheckStock": {
      "Type": "Parallel",
      "Branches": [
        { "StartAt": "A", "States": { "A": { "Type": "Task", "Resource": "rule://InventoryCheck", "End": true } } },
        { "StartAt": "B", "States": { "B": { "Type": "Task", "Resource": "rule://PaymentValidate", "End": true } } }
      ],
      "ResultPath": "$.checks",
      "Next": "Done"
    },
    "Done": { "Type": "Succeed" }
  }
}
```

### 7.8 Verification recipe (after any flow change)

1. `GET /api/health` → 200.
2. Register the flow (`save_flow` or `POST /api/flows`).
3. `run_flow` / `execute-sync` with a minimal input; read `history[]` for the transition path.
4. On failure: `errorCode` + `errorMessage` + the `history[]` entry of the failing state.
5. Suspended? `list_human_tasks(executionId=…)` → complete → poll `get_execution` until terminal.
6. Diagram review: `flow_to_mermaid` on the definition.

---

## 8. Human-in-the-loop: HumanTask & FormCapture

### 8.1 Plain human tasks (`HumanTask`)

The execution suspends; a task record (8-char id) is created. Completion arrives through **any** of four parallel channels:

1. **UI inbox** — Human Tasks panel → select task → submit result JSON (Monaco editor pre-filled `{}`).
2. **REST** — `POST /api/human-tasks/{taskId}/complete` with the result body.
3. **File drop** — write `{taskId}.json` into the watched directory (`Completion.directory`, default `human-task-completions/`).
4. **MCP / AI agent** — `complete_human_task(taskId, resultJson?)`.

The completion result lands at the state's `resultPath` (or **replaces the whole input** when unset). The resumed run continues **in the background** — poll `get_execution` until terminal. Discovery: `GET /api/human-tasks?status=&executionId=`, `GET /api/human-tasks/{id}`, MCP `list_human_tasks` / `get_human_task` (includes the payload snapshot captured at suspension).

### 8.2 Form capture (`FormCapture`)

Structured intake instead of free-form JSON: bind a saved **form definition** to an **attribute domain** (entity contract), reference the form in the state. Completion: `POST /api/form-captures/{taskId}/submit`, MCP `submit_form_capture(taskId, valuesJson)`, or the standalone page `/form-capture.html?taskId=…` the UI inbox opens. The submission is **validated and coerced against the bound attribute contract** — structured failures return `{error}` / `{errors}` — then a row is persisted to the domain's EAV store before the execution resumes. `get_form_capture(taskId)` returns everything needed to build a valid submission (form fields, layout, expected attributes).

### 8.3 Authoring note

Both types work in MCP-saved definitions; `save_flow` validates only structure. A `run_flow` that hits a pending one returns status `Suspended` — that is success, not failure. File-drop completion needs `Completion.type: "file"`; FormCapture is API/MCP/page only.

---

## 9. Data layer: EAV, contracts, forms

### 9.1 EAV attribute store

Captured data lands as flat key/value rows in per-domain files (`eav-data/{domain}.json`). Row shape: `{ rowKeyId, entityId?, entityType?, sourceTaskId?, capturedAtUtc, values }`.

- **Write paths**: `eav://` states in flows, form-capture submissions, REST/MCP write tools, the EAV Data panel.
- **Query language** (REST + MCP): any non-reserved query key is an **equality filter** (OR within a key, AND across keys); reserved keys: `sort=capturedAtUtc|-entityId`, `page` / `limit` (default 100) / `offset`, `fields` (projection).
- **REST**: `GET/POST /api/eav/{domain}/rows`, `PUT/PATCH/DELETE /api/eav/{domain}/rows/{rowKeyId}`, `GET /api/eav/domains` (row counts + contract flags).
- **MCP**: `list_eav_domains`, `read_eav_rows`, `write_eav_row`, `update_eav_row`, `patch_eav_row`, `delete_eav_row`, plus registry tools `list_eav_entities`, `register_eav_entity`, `delete_eav_entity`.

### 9.2 Attribute domains & schema definitions (entity contracts)

Versioned contracts describing an entity's attributes (`attributeName`, `dataType`, `isRequired`, `defaultValue`, `jsonPathMapping`), linked to a saved schema definition version. They power form validation/coercion, EAV row semantics, and the registry-entity badges in the UI. REST + MCP CRUD (`list/get/save/delete_attribute_domain`, `…_schema_definition`).

### 9.3 Forms

Versioned form definitions (JSON file or SQLite store — `FormData:Provider`) with a full Page structure (`RootElements`). Manage via UI (FormBuilderWindow, renderer preview, AI builder), REST (`/api/forms…`, `GET /api/forms/provider` reports the active store), or MCP (`list/get/save/delete_form_definition` — upsert by formId+version). **Binding an attribute domain is what makes a new FormCapture flow work headlessly.**

---

## 10. DataExchange profiles

A profile is a reusable, file-based data pipeline: `DataSource` (SQL Server / CSV / HTTP) → staged `PipelineStages` of typed actions (validation, calculation, lookup, transformation, dispatch) → optional trigger. Stored under the workspace sub-project (`<sub>/data-exchange/<profileId>/profile.json`). Three execution routes:

1. **In a flow** — Task `"Resource": "dataexchange://<profileId>"`; result reports at least `success`, `rowsIn`, `rowsOut`.
2. **REST** — `/api/data-exchange/profiles` CRUD, `POST /api/data-exchange/execute` (`{ profileId, input }` — inline rows or configured source), `GET /executions?limit=50`, `/executions/{id}`.
3. **File drop** — monitor polls `<inbox>/<profileId>/` every 5 s; a stable new file executes the profile with `{ filePath }` as input, then moves the source to `processed/` or `failed/`.

MCP: `list/get/save/delete_data_exchange_profile`, `run_data_exchange_profile`. Full field anatomy + a complete working profile: `docs/StepFlow_Usage_Guide.md` §4. Live examples: `workspace-data/…/data-exchange/<profileId>/profile.json`.

---

## 11. Named rules catalog

Five rule kinds, persisted in `rules.json`, auto-registered at startup:

| Kind | Definition starter | Engine backing |
|---|---|---|
| `choice` | `{"conditions":[{"expression":"$.x > 1","next":"StateA"}],"defaultNext":"StateB"}` | ASL interpreter |
| `jsonata` | `{"expression":"$."}` | JSONata engine |
| `sql` | `{"expression":"SELECT … WHERE x = @p1","requiredParameters":["p1"],"isBlocking":true}` | RuleEngineService (SQLite) → callable as `rule://<name>` |
| `ms-rules` | `{"rules":[{"ruleName":"r1","expression":"…"}]}` | Microsoft RulesEngine → callable as `rules://<name>` |
| `ai-decision` | `{"question":"…","systemPrompt":"…","confidenceThreshold":0.7}` | Local LLM via AI proxy |

Manage: Rules panel (UI), REST (`GET/POST /api/rules`, `DELETE /api/rules/{*name}` — catch-all, names may contain `/`), MCP (`list/get/save/delete_rule`). **Saving an engine-backed kind registers it immediately** — flows can call it right away. Solution export also lifts decision logic *out of* flows (Choice states → `choice`, JSONata transforms → `jsonata`) into the package's rule section.

---

## 12. AI integration

- **Local LLM proxy**: `/api/ai/chat` (OpenAI-compatible passthrough for the UI), `/api/ai/ask` (single-shot, backs `ai://` states; failures are HTTP 200 + `{isError, errorMessage}`), `/api/ai/models`. Defaults from appsettings `Ai:` (`Provider`, `BaseUrl`, `Model`; default **lmStudio @ http://localhost:1234**); empty model auto-detects the first id (`{baseUrl}/v1/models`; Ollama via `/api/tags`). Per-request `provider`/`baseUrl` must be local targets. Env override: `Ai__BaseUrl`, etc.
- **`ai://` states** — ask a question mid-execution (contract in §6).
- **AI nodes in the canvas** (purple category): AI Decision, AI Text Generation.
- **AI builders**: form builder (describe → definition), dynamic API wizard (describe → drafted API definition).
- **Canvas assistant / agent panel** — chat about your flow with contextual edits.
- **Decision Router** — `StepFunctionsApp/DecisionRouter/` + `decision_router.json` + UI window + REST controller.
- **SSH safety check** — `ssh://` commands pass an AI safety gate; `"override": true` bypasses it deliberately.
- **Scope Analyzer** — server-side agent (`Analyzer/`): explores a directory (files, Markdown, SQLite via configured `sql://` sources) with read-only + flow tools; produces an analysis report + StepFlow buildout plan (flows created only when instructed). UI telescope icon, REST `/api/analyzer/sessions`, MCP `analyzer_start/list_sessions/get_session/delete_session`. Sessions persist under `StepFunctionsApp/analyzer-data/sessions/`; `Analyzer:MaxIterations` (default 40) caps the run.

---

## 13. Dynamic APIs

Define REST endpoints as JSON documents (operations with request/response shapes + handlers), filed under workspace nodes:

- **In-app hosting**: published/active APIs are served by the main app itself; external hosts can forward unchanged (the EAV rows surface is deliberately wire-compatible).
- **Standalone host**: `DynamicApiHost` (:5002) exposes published APIs outside the builder.
- **EAV-backed GET mapping**: operations map directly onto EAV domains — captured data becomes a queryable API without code.
- Manage: Dynamic API panel (node tree + CRUD + publish flags), MCP (`list/get/save/delete_dynamic_api` — upsert by name), REST.
- Multi-endpoint config: `DynamicApi:Endpoints` (e.g. `{ "Port": 5101, "NodePath": "Acme UI/Website" }`).

---

## 14. Workspace, ACLs & identity

### Workspace tree

Flows and profiles are organized **org → project → sub-project** under `Workspace:RootDirectory` (default `workspace-data`). Each node may carry `access.json` (`{ principal, role }` entries; roles viewer/editor/admin/owner). Effective access = union of grants from the node and all ancestors (nearest ancestor wins per principal). Sub-projects are leaves: flows in `<sub>/flows/{flowId}/`, profiles in `<sub>/data-exchange/<profileId>/`. REST: `GET /api/workspace`, `POST/DELETE /api/workspace/nodes`, `POST /api/workspace/nodes/rename`, `GET/PUT /api/workspace/access?path=…`, `GET/POST/DELETE /api/workspace/subprojects/{org}/{project}/{sub}/flows[/{flowId}]`.

### Identity & authorization

`StepFunctionsApp/Identity/` ports the Windshift account/authorization model (`IDENTITY-AND-AUTHORIZATION.md`): accounts, sessions, PATs (`sfp_` prefix), permissions via `PermissionResolver`. `Identity:Mode` = `standalone` (default; local SQLite `identity.db`) or `windshift` (Windshift instance is identity master, introspection via `Windshift:ServiceToken` — **fails closed** without it). `Identity:Enforce` gates enforcement; session cookie `stepflow_session`, default lifetime 24 h, token expiry 90 days. Bearer tests: `IdentityWindshiftBearerTests`, `IdentityStandaloneTests`.

---

## 15. Solution packaging (export/import)

Move an entire environment between machines as one portable JSON (`"format": "stepflow-solution"`, v2; v1 still imports).

**Export collects**: every flow in a workspace node (with canvas layout), FormCapture forms they reference (+ attribute domains + pinned schema definitions), dynamic APIs and DataExchange profiles under the node, named rules (persisted catalog **+** logic extracted from flows: Choice → `choice`, JSONata transforms → `jsonata`), EAV datasets, and for each distinct `sql://<name>`: the live DB's DDL (`CREATE TABLE`/`INDEX`, idempotent) + optional seed-table dumps (`INSERT OR IGNORE`).

**Import is an idempotent redeploy**: upserts flows (canvas included), schema definitions, domains, forms, APIs in dependency order; registers rules (engine-backed kinds work immediately); appends EAV rows **skipping existing `rowKeyId`s**; runs datasource migrations against the path bound for each logical name.

**Environment binding**: appsettings `SqlDataSources` maps logical names → local paths (`"fees": "C:/prod/data/fees.db"`, env-var expansion). Flows reference `sql://fees`, never machine-specific paths; literal file paths still work and win when the file exists.

**Test → prod**: export from test → review/diff the JSON → set prod's `SqlDataSources` → import → re-run `smoke/prod_deploy_check.py` against prod URLs as the acceptance gate.

Surfaces: Solution Package dialog (per-section apply report), MCP `export_solution` / `import_solution`, REST `GET /api/solutions/export`, `POST /api/solutions/import`.

**Limits**: node-level selection only (all flows in the node); **flow names are global** — same-named flows in different nodes collide; API bearer tokens travel inside the package (treat as sensitive); EAV import is append-only.

---

## 16. Configuration reference

All in `StepFunctionsApp/appsettings.json`; every key overridable by env var with `__` separator (e.g. `Ai__BaseUrl`, `DynamicApi__ListenAddress`).

| Section | Keys | Notes |
|---|---|---|
| `FlowState` | `Provider` (`disk`), `DiskPath` (`flow-state`), `RedisConnection`, `AutoResume` (true) | Checkpoint store; auto-resume on boot |
| `HumanTasks` | `DiskPath`, `PollIntervalSeconds` (5), `FileMonitorDefaultDirectory` (`human-task-completions`) | File-drop completion dir |
| `FormData` | `Provider` (`sqlite`) | Form store: `json` or `sqlite` |
| `SqlDataSources` | arbitrary name → path | `sql://` logical names; `%VAR%` / `${VAR}` expansion |
| `Workspace` | `RootDirectory` (`workspace-data`), `DefaultNodeName` (`Default`) | Workspace tree root; MCP save target default |
| `Callback` | `BaseUrl` | Base for `tool://` / `ai://` callbacks; empty → this app's management port |
| `Eav` | `RegistryPath` (`eav_registry.json`), `DataDirectory` (`eav-data`) | EAV storage |
| `Rules` | `Path` (`rules.json`) | Named rules catalog |
| `Ssh` | `HostsFile` (`ssh_hosts.json`) | Curated SSH host inventory (never credentials) |
| `AiDecision` | `BaseUrl`, `Model` | `ai-decision` rule kind |
| `Ai` | `Provider` (`lmStudio`), `BaseUrl` (`http://localhost:1234`), `Model` ("" = auto-detect) | `/api/ai/ask` defaults |
| `Analyzer` | `DataDirectory` (`analyzer-data`), `MaxIterations` (40) | Scope Analyzer |
| `DynamicApi` | `ManagementPort` (5001), `ListenAddress` (`localhost`), `Endpoints[]` (`{Port, NodePath}`) | Main app bind + extra published-API listeners |
| `Identity` | `Mode`, `DatabasePath`, `Enforce`, `SessionCookieName`, `SessionLifetimeHours`, `TokenPrefix`, `DefaultTokenExpiryDays`, `Windshift{BaseUrl, TimeoutSeconds, ServiceToken}` | See §14 |

Runtime data directories (git-ignored): `flow-state/`, `eav-data/`, `workspace-data/`, `identity.db`, `stepflow_data.db`, `analyzer-data/`, `rules.json`.

---

## 17. Testing

### Backend (xunit, .NET 10)

```powershell
dotnet test StepFunctionsApp/StepFunctionsApp.Tests/StepFunctionsApp.Tests.csproj
```

Suite lives in `StepFunctionsApp/StepFunctionsApp.Tests/`: `StepFlowTests`, `ExecutionsEndpointTests`, `FlowDescriptorTests`, `FlowMermaidExporterTests`, `McpEndpointTests`, `RulesEndpointTests`, `EavRowsEndpointTests`, `FormCaptureTests`, `DecisionRouterTests`, `IdentityStandaloneTests`, `IdentityWindshiftBearerTests`, `AnalyzerAgentTests`. Uses `Microsoft.AspNetCore.Mvc.Testing` (in-memory host), Moq, coverlet.

### Frontend (Vitest + Testing Library)

```powershell
cd StepFlow-UI && npx vitest run
```

Tests: `src/test/formDesignerModel.test.ts`, `src/test/analyzerUpload.test.tsx`.

### Component demos

`Stepflow-Components-Test/` (`Stepflow-Components-Test.slnx`) — `Demos.StepFlow.{Asl,Eav,Forms,DataExchange,Metadata,DynamicApi.Core,Transform}` prove the NuGet packages work standalone.

### Smoke / E2E

See §3 table. The deploy script's built-in smoke test (`GET /api/flows` = 200 from a fresh boot) is the minimum deployment gate; `smoke/prod_deploy_check.py` is the prod acceptance gate.

**Running what matters**: after backend changes run the backend suite; after UI changes `npx vitest run` + `npm run build` (type-check); after flow-engine changes additionally `dotnet test` on `StepFlowTests`/`ExecutionsEndpointTests` and a live `internal://echo` run.

---

## 18. Code style & repo conventions

### C# (backend + libraries)

- .NET 10, `Nullable: enable`, `ImplicitUsings: enable` in every csproj.
- JSON: **Newtonsoft.Json** with explicit `[JsonProperty("PascalCase")]` on models (`StatesLanguageModels.cs` pattern) — wire format stays PascalCase-canonical even when instances arrive camelCase.
- Namespaces mirror folders (`StepFunctionsApp.StepFunctions`, …). `using` aliases via `<Using Include="Xunit" />` in test projects.
- New resource scheme → add to `ResourceInvoker.cs` dispatch + document in §6 here + `SKILL.md` §4 + `FEATURES.md` §3.3 (three places that must stay in sync).
- New state type → `StateType` enum + `StateDefinition` field + interpreter branch + canvas schema + docs.

### TypeScript / React (UI)

- React 18 function components, Zustand stores, TanStack Query for server state, Tailwind utility classes, Monaco for code editing.
- Components under `StepFlow-UI/src/components/<Area>/`, API clients under `src/services/<area>Service.ts`, stores under `src/stores/`.
- Schema-driven UI is the rule: node types, config forms and validation come from step schemas (`stepflow:<category>:<step-type>` ids) — do not hardcode per-node UI.
- Build gate: `npm run build` runs `tsc -b` first — keep types clean.

### Commits

Conventional Commits, imperative subject ≤ ~72 chars, optional bullet body:

```
feat: decision router engine, tests and rule store
feat(identity): resolve Windshift bearers via the v2 introspect surface
docs(readme): measured deploy sizes for framework-dependent vs self-contained
chore: aquarium demo runtime data from the repro run
```

Scopes seen: `(identity)`, `(readme)`. Runtime-data commits (`chore:`) are acceptable for demo/E2E artifacts.

### General

- Flow JSON conventions: PascalCase in docs/examples, camelCase from MCP/canvas — both valid; keep **state names** exactly matched between definition and references.
- Never commit credentials; `ssh_hosts.json` carries host metadata only; solution packages may contain tokens (sensitive).
- Prefer editing existing services over new parallel implementations; the repo already has one service per concern (`RuleEngineService`, `JsonataProcessor`, `FlowStateStore`, …).

---

## 19. Security considerations

- **Never put credentials in flow JSON.** HTTP auth tokens are per-resource config; SSH hosts come from the curated `ssh_hosts.json` inventory (name/host/port only — never credentials, per `GET /api/ssh/hosts`).
- `ssh://` fails **closed**: AI safety review blocks on provider unavailability or harmful-command judgment; `"override": true` is a deliberate, auditable bypass — do not add it casually.
- AI proxy per-request `provider`/`baseUrl` must be **local targets** (SSRF guard).
- `Identity:Windshift:ServiceToken` requires the `identity:introspect` scope; introspection **fails closed** without it.
- Solution packages can contain API bearer tokens and seed data — treat exported packages as sensitive; don't commit them to public repos.
- `sql://` is deliberately local-SQLite-only; do not add remote connection-string support without an explicit security decision.
- Form-capture submissions validate/coerce against bound contracts — keep contracts strict for user-facing intake.
- The workspace ACL model (`access.json`) is node-scoped; effective grants union across ancestors.

---

## 20. Pitfalls & dialect deviations from AWS ASL

Known traps, each verified against source:

1. **`StringMatches` is a wildcard glob, not regex** (`*` → `.*`, escaped otherwise, anchored — `StepFunctionInterpreter.cs:417`). AWS ASL uses regex; porting AWS choice rules verbatim can silently change semantics.
2. **`ai://` never throws** — every failure is HTTP 200 + `{ isError: true, errorMessage }`. A "successful" state result can still be an AI failure; check `isError` before routing on it.
3. **`sql://` has no parameter binding** — no `@param`, no `{{node.field}}` interpolation (UI-only features). Build queries upstream with JSONata/`.$` templates. Remote connection strings fail explicitly; only local SQLite files (or `SqlDataSources` logical names) work.
4. **Raw `POST /api/flows` is memory-only** — vanishes on restart. Persist via MCP `save_flow`, UI Save, workspace files, or `Flows/*.json` seeds.
5. **Dangling transitions are runtime errors** — `save_flow` validates only that `startAt` exists and JSON parses; a `next` naming a missing state fails when reached.
6. **Execution context is minimal** — only `Execution.Id`, `Execution.StartTime`, `State.Name`, `State.EnteredTime`, `StateMachine.Id`. AWS's richer context (`Execution.Input`, `State.RetryCount`, …) does not exist here.
7. **`HumanTask` without `resultPath` replaces the entire flow input** with the completion result — usually not intended; set `resultPath` unless you mean it.
8. **Flow names are global** across workspace nodes; same-named flows collide on import and in the registry.
9. **`rule://` ids are case-insensitive** (`Uri.Host` lowercases the id) — two rules differing only by case collide.
10. **Suspended ≠ failed**: `run_flow` returning `Suspended` means a HumanTask/FormCapture is pending; complete it, then poll `get_execution`.
11. **`stop_execution` produces Aborted**, persisted so auto-resume won't resurrect it — expected, not a bug.
12. **Parallel/Map sub-executions get derived ids** (`<execId>-b…`, `<execId>-m<index>`) — don't parse them as user-facing execution ids.
13. **`transform://jsonata` takes `{ expression, input_data }`** (see `workspace-data/.../council-fees-read/flow.json` for a live example) — different shape from `transform://query`'s `{ sql, parameters }`.
14. **File-drop completions** need `Completion.type: "file"` and the watched directory to exist; FormCapture has no file-drop channel.
15. **Keys are case-insensitive but state names are not** — `"Type": "task"` binds fine; `"Next": "mystate"` must match `"mystate"` exactly, not `"MyState"`.

---

## 21. Where to go deeper

| Document | Contents |
|---|---|
| `SKILL.md` | Compact agent operations guide: MCP tool table (all ~50 tools), REST route table, ASL quick reference, working patterns, packaging, NuGet packages, mermaid |
| `FEATURES.md` | Full capability inventory + "what it can replace" matrix |
| `docs/StepFlow_Usage_Guide.md` | 25-node catalog with fields, 10 end-to-end scenarios with complete ASL JSON, DataExchange anatomy, SSIS & Logic Apps migration |
| `docs/UserManual.md` | Engine internals: state semantics, every choice operator, payload pipeline, error handling |
| `docs/Dynamic-API.md` | Dynamic API definition reference |
| `docs/BPMN_Converter_Guide.md` | BPMN/SSIS → StepFlow conversion |
| `docs/OMP-MCP-Setup.md` | Wiring this repo's MCP server into editors |
| `IDENTITY-AND-AUTHORIZATION.md` | Identity model deep dive |
| `StepFlow.DynamicApi.Core/README.md`, `StepFlow.DataExchange/README.md`, `StepFlow.Eav/README.md`, `StepFlow.Forms/README.md`, `StepFlow.Metadata/README.md`, `StepFlow.Transform/README.md` | Per-package READMEs |
| `StepFunctionsApp/Converters/README.md` | BPMN/SSIS conversion pipeline internals |
| `smoke/templates-export/*.json` | Five ready-made flow templates |

---

*Maintain this file when you change: state types, resource schemes, payload-pipeline semantics, execution-context fields, error codes, ports, config keys, or the MCP/REST surface. Sections 5–6 are the contract — update `SKILL.md`, `FEATURES.md` and `docs/UserManual.md` in the same change.*
