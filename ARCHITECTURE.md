# Architecture

This document describes the high-level design of the Xbox Multiplayer Analysis Tool (XMAT).

## Overview

XMAT is a Windows desktop application for capturing and analyzing network traffic from Xbox and PlayFab services. It acts as an HTTP/HTTPS proxy to intercept service calls, captures low-level network packets, and runs configurable rule-based analysis to detect performance issues such as excessive call frequency, polling patterns, and throttling violations.

```
┌─────────────────────────────────────────────────────────────┐
│                     WPF UI Layer                            │
│  MainWindow · PreferencesWindow · AddDeviceWindow           │
│  CaptureAnalyzerWindow · Device/Analysis Tab Controls       │
├─────────────┬──────────────────┬────────────────────────────┤
│  WebService │  NetworkTrace    │  CaptureAnalysis           │
│  Proxy      │  Engine          │  Engine                    │
│  Engine     │                  │                            │
│  ┌────────┐ │  ┌────────────┐  │  ┌──────────────────────┐  │
│  │ Proxy  │ │  │ ETW/Packet │  │  │ Rules Engine         │  │
│  │ Server │ │  │ Capture    │  │  │ ┌──────┐ ┌────────┐  │  │
│  │        │ │  │            │  │  │ │Rules │ │Reports │  │  │
│  └────────┘ │  └────────────┘  │  │ └──────┘ └────────┘  │  │
│             │                  │  └──────────────────────┘  │
├─────────────┴──────────────────┴────────────────────────────┤
│                     Core Logic Layer                        │
│  Interfaces · Data Abstraction Layer · Utilities            │
├─────────────────────────────────────────────────────────────┤
│                     Data Layer (SQLite)                     │
│  WebProxyConnections · NetworkTracePackets · CaptureDevices │
└─────────────────────────────────────────────────────────────┘
```

## Technology Stack

| Technology | Usage |
|---|---|
| .NET 10.0 / C# | Application framework and language |
| WPF (XAML) | Desktop UI framework |
| SQLite | Capture data storage via `Microsoft.Data.Sqlite` |
| WebView2 | HTML-based report rendering |
| Roslyn Scripting | Dynamic C# script compilation for traffic modification |
| System.Text.Json | JSON serialization for settings, rules, and reports |

**Platform:** Windows 10 (build 17763+) and Windows 11, x64 only.

## Project Structure

```
XMAT/
├── App.xaml.cs                  # Application entry point and lifecycle
├── Logic/
│   ├── Interfaces/              # Core abstractions (ICaptureMethod, IDatabase, etc.)
│   ├── DataAbstractionLayer/    # SQLite data access implementation
│   ├── Logger.cs                # Async file-based logging
│   ├── PublicUtilities.cs       # Shared utilities (compression, IP resolution)
│   ├── BinaryReadingExtensions.cs
│   ├── UriUtils.cs
│   ├── Localization.cs          # JSON-based i18n
│   ├── ThemeManager.cs          # Light/dark theme support
│   └── Scripting/               # C# script compilation and execution
├── Models/
│   ├── CaptureAppModel.cs       # Central application state (singleton)
│   ├── CaptureDeviceContextModel.cs
│   ├── AnalysisRunModel.cs
│   ├── CaptureAppSettings.cs    # JSON settings serialization
│   └── Preferences/
├── Engines/
│   ├── WebServiceProxy/         # HTTP/HTTPS proxy capture engine
│   ├── NetworkTrace/            # Low-level packet capture engine
│   └── CaptureAnalysis/         # Rules-based analysis engine
├── Windows/                     # WPF window dialogs
├── Controls/                    # Reusable WPF controls
├── Themes/                      # Dark.xaml, Light.xaml
├── Langs/                       # Localization files (en-us.json)
├── Data/                        # API map CSV and rules JSON
└── Resources/                   # HTML/CSS/JS for report rendering

XMAT.Tests/                      # xUnit test project
```

## Core Abstractions

The application is built around a set of interfaces that enable pluggable capture methods and analyzers.

### Capture Pipeline Interfaces

```
ICaptureMethod                   # Defines a capture technology (Web Proxy, Network Trace)
  ├── Initialize() / Shutdown()
  ├── PreferencesModel
  └── OwnsDataTable()

IDeviceCaptureController         # Controls capture on a specific device
  ├── IsRunning
  ├── CaptureMethod
  ├── Initialize() / Close()
  └── LoadCaptures() / ClearAllCaptures()

ICaptureAnalyzer                 # Analyzes captured data
  ├── SupportedCaptureMethod
  ├── Initialize() / Shutdown()
  └── RunAsync()
```

### Data Layer Interfaces

```
IDatabase                        # Database operations
  ├── Initialize() / Shutdown()
  ├── SaveToFile() / TableNames()
  └── CreateTable() / TableByName()

IDataTable                       # Table with event-driven row management
  ├── AddRow() / UpdateRow() / RemoveRowsWhere()
  ├── Subset()
  └── Events: RowAdded, RowUpdated, RowsRemoved

IDataset → IDataRecord → IFieldDefinition   # Query results

IQueryDatabase                   # Shared generic SQL capability on both database interfaces
  ├── GetQuerySchemaAsync()
  └── CreateQuerySessionAsync()

IQuerySession → IQueryResult      # Immutable snapshot/results, independent of capture records
  ├── ExecuteAsync()             # One read-only statement, deadline and store quota
  ├── ReadPageAsync() / ReadValueAsync()
  └── DisposeAsync()             # Drain readers and delete owned temporary storage
```

### Application Model Interfaces

```
ICaptureAppModel                 # Central app state
  ├── ActiveDatabase / LoadedDatabase
  ├── CaptureDeviceContexts
  └── AnalysisRuns

ICaptureDeviceContext             # Single device being captured
  ├── DeviceType / CaptureType / DeviceName
  └── CaptureController
```

## Engines

### WebServiceProxy Engine

Captures HTTP/HTTPS traffic by acting as a forward proxy. Supports Xbox development kits, PCs, and generic proxy-capable devices.

**Key components:**
- **WebServiceProxy** — Core proxy server that listens on allocated ports, intercepts requests, forwards to origin servers, and captures responses
- **WebServiceDeviceCaptureController** — Per-device proxy lifecycle management and port allocation via `ProxyPortPool`
- **ICaptureEgress** — Run-owned outbound boundary shared by HTTP, intercepted HTTPS, WebSockets and opaque tunnels; separate `DirectCaptureEgress` and `UpstreamCaptureEgress` implementations prevent gateway failure from becoming a Direct retry
- **CaptureGatewayOperations / GatewayCredentialStore** — Expected-revision, stopped-capture gateway settings and endpoint-bound DPAPI CurrentUser Basic credentials; settings remain per capture and secrets never enter traffic/provenance
- **InternetProxy** — Windows WinInet P/Invoke wrapper for system-level proxy configuration
- **CertificateManager** — SSL/TLS certificate handling for HTTPS decryption
- **FiddlerSazHandler** — Import/export support for Fiddler SAZ archive format
- **ScriptHost** — Roslyn-based C# script execution for on-the-fly traffic modification

**Data storage:** `WebProxyConnections` table with request/response metadata (timestamps, headers, bodies, status codes, client IP), for traffic from a PC the client process (image name, PID, start time and status), response trailers and where a capture truncated a long response body, and only the descriptive egress value (`Unknown`, `NotForwarded`, `Direct` or `Upstream`)—never a gateway endpoint or credential reference.

**Streaming:** `WebServiceProxy` buffers a response for its Web Response script, or streams it as it arrives (`ResponseStreamingOptions`, set from Preferences). For a streamed response it publishes the captured body prefix, an array it never changes, when the headers arrive (`WebResponseProgressAsync`), when the prefix fills the capture limit and when the body passes it, then reports the end once with the time the stream ended (`ResponseForwarded`), after the client has the end of the response. The controller updates the row at each step, stores an unchanged prefix once, and records the end before it runs the script on a copy. A response that the proxy sends itself instead of the server's (502 or 504) is reported the same way, marked `ProxyGenerated`, and recorded without a script. A proxy stop completes only after it has reported the end of every stream it admitted, so `WebServiceDeviceCaptureController` keeps its capture callbacks open until the proxy has stopped, also after a failed start, and until a later stop when the proxy is still stopping after the capture budget.

**Process filter:** each capture tab can hide sessions by client process (`ProcessFilterSpec`). The filter only changes what the grid and timeline show; the proxy still forwards and records every session. The GUI, opt-in filtered analysis, exports and the `--process`/`--exclude-process` options of `xmat analyze` and `xmat export` share one matcher (`ProcessFilter`) and `FilterCaptureSessionsOperation`, which also counts the included, hidden and unknown sessions.

**Export:** File > Export, File > Export Sanitized, the capture list's Export Selected and Export Visible (`CaptureExportWorkflow`) and `xmat export` are adapters of one `ExportCaptureSessionsOperation`. It reads a frozen snapshot of the capture tab or, for `xmat export`, the input file through `CaptureInputReader`, the reader that analysis uses; selects the sessions with `CaptureSessionSelector` (process, host, status and method); stages the XMATCAP, SAZ or sanitized SAZ file next to the destination with private access unless a GUI user explicitly accepts storage without Windows permissions; and publishes it, with its SHA-256, by one atomic move. Failure or cancellation before publication leaves no output; staging cleanup can fail after a successful publication. `xmat export` never replaces an existing file. Every session carries its header history (`HeaderProvenance`) through models, snapshots, saves and exports; a sanitized export leaves an uninspectable session's pair out, inspects one whose history is unknown as stored, and reports those it published with the warning `export.sanitization.header-provenance-unknown`.

**Delete:** only the GUI deletes sessions: `capture.delete-sessions` is the capability registry's one policy exception, with no command line or operation. The capture list's Delete and Shift+Delete freeze the exact visible sessions before the confirmation; `CaptureAppModel.TryDeleteSessions` then runs the deletion as a capture data operation, which never overlaps saving, exporting, importing or analysis, and read-only tabs cannot delete. `WebServiceDeviceCaptureController.DeleteSessions` removes only frozen sessions that are still current and visible, by row id through `IExactCaptureRowDelete`, from the writable capture database, which enables SQLite `secure_delete`. It then changes the capture's source stamp and retires the deleted row keys in `CaptureRowRegistry`, so the proxy still forwards a deleted in-flight session but its later callbacks record nothing.

### NetworkTrace Engine

Captures low-level network packets from Windows and Xbox devices using ETW (Event Tracing for Windows).

**Key components:**
- **NetworkTraceEngine** — Factory for local and remote trace engine implementations
- **NetworkTraceCaptureController** — Device connection and packet capture lifecycle
- **TraceEventNativeMethods** — P/Invoke wrapper for native ETW tracing APIs
- **NetworkTracePacketsCollection** — Observable collection with filtering by PID, TID, protocol, and IP addresses

**Data storage:** `NetworkTracePackets` table with packet metadata (process/thread IDs, timestamps, flags, base64-encoded payload).

### CaptureAnalysis Engine

Analyzes captured traffic against configurable rules to detect performance issues and violations. This is the most complex engine.

**Architecture:**

```
ServiceCallItem[]                  # Raw captured calls
       │
       ▼
ServiceCallData                    # Calls grouped by console IP and endpoint
       │
       ▼
RulesEngine.RunRulesOnData()       # Parallel rule execution
       │
       ├── Rule.Run() ──► RuleResult (violations + data)
       ├── Rule.Run() ──► RuleResult
       └── ...
       │
       ▼
Report.RunReport()                 # Report generation
       │
       ▼
JSON ──► WebView2 HTML rendering   # Displayed in UI
```

**Rules engine:**
- `Rule` (abstract base) — Defines `Run()`, `DeserializeJson()`, `Clone()` methods
- `RulesEngine` — Manages rule definitions, expands wildcard endpoints (`*`) to match actual endpoints, executes all rules in parallel via `Parallel.ForEach`
- Rules are defined in `XboxLiveTraceAnalyzer.Rules.json` with per-endpoint configuration
- API endpoint-to-method mapping loaded from `XboxLiveTraceAnalyzer.APIMap.csv`

**Built-in rules:**

| Rule | Detects |
|---|---|
| `CallFrequencyRule` | Calls exceeding sustained/burst rate limits |
| `BurstDetectionRule` | Sudden traffic spikes |
| `PollingDetectionRule` | Repetitive polling patterns |
| `ThrottledCallsRule` | HTTP 429 throttling responses |
| `RepeatedCallsRule` | Duplicate calls to same endpoint |
| `BatchFrequencyRule` | Batch operations exceeding limits |
| `SmallBatchDetectionRule` | Inefficient small batches |
| `CallRecorderRule` | Records all calls for debugging |
| `StatsRecorderRule` | Collects aggregate statistics |
| `XR049Rule` | Xbox rich-presence validation |

`XR049Rule` checks JSON objects for a top-level `activity` property, skipping empty request bodies and non-object JSON values. Malformed JSON is recorded as a per-call warning in the exported rule results, and scanning continues with subsequent calls.

**Reports:** `PerEndpointReport`, `CallReport`, `StatsReport`, `CertWarningReport` — rendered as HTML via WebView2.

**Session links:** an analysis keeps the `CaptureSourceStamp` of the capture tab it read. Its session links open only the tab whose current stamp matches (`CaptureAppModel.ResolveCaptureSource`), never one with the same name; deleting, clearing or reloading sessions changes the stamp and closing the tab removes it, so the analysis becomes historical and its links are disabled.

## Data Flow

### Capture → Storage → Analysis → Reporting

1. **Device setup** — User adds a device (Xbox Kit, PC, or generic) and selects a capture method (Web Proxy or Network Trace)
2. **Capture** — `IDeviceCaptureController` starts capturing; each captured item is stored as a row in the SQLite database via `IDataTable.AddRow()`; `RowAdded` events drive real-time UI updates
3. **Persistence** — Captures can be saved to file (`IDatabase.SaveToFile()`) and reloaded (`DataAbstractionLayer.LoadDatabaseFromFile()`); Fiddler SAZ import/export also supported, and network traces captured on another PC with `netsh trace start capture=yes` (.etl) can be imported
4. **Analysis** — `ICaptureAnalyzer.RunAsync()` reads the capture table, converts rows to `ServiceCallItem` objects, groups by endpoint, computes `ServiceCallStats`, then feeds data to the `RulesEngine`
5. **Rule execution** — Rules run in parallel; each produces a `RuleResult` containing violations (`RuleViolation`) categorized as Error, Warning, or Info
6. **Reporting** — Results are transformed into JSON reports, rendered in WebView2 using HTML/CSS/JS templates, and displayed in analysis tabs

## Agent access and application operations

### One application runtime, separate adapters

`ApplicationRuntime` owns composition/readiness and reverse-order draining for Desktop and persistent
Headless hosts: policy, storage/localization, active database/table factories, validated preferences/
controllers, analyzers, shared services, MCP and instance presence. `Program` dispatches ProxyGuard
first and internal agent-host arguments before creating any WPF `App`. Headless owns an STA dispatcher
but creates no Application, window, WebView, theme resources or dialogs. `ApplicationDispatch` binds
generic thread-affinity helpers to that dispatcher; `PublicUtilities.SafeInvoke` publishes callbacks
without requiring `Application.Current`. Actual dialogs remain desktop adapters.

The short-lived offline `xmat analyze` path remains separate: `HeadlessStorage`, stable sanitized CLI
schemas, bounded input readers, work budgets and no-GUI/settings/logging bans are unchanged. Both
offline and stateful investigation use `AnalyzeCaptureOperation`; adapters supply guarded files or
DAL-owned records, never another rule/conversion loop. All-console canonical results and original
record evidence remain independent of WPF report rendering.

Bootstrap creates tables/restores preferences without capture/proxy/ETW/certificate side effects.
Web proxy transport and certificate creation are deferred; trust setup is an explicit desktop/Windows
workflow. Shared Xbox capture-session tracking retains ownership-bound crash-recovery records.
Headless desktop-only navigation fails explicitly; theme persistence reports deferred rendering.

### Global policy, local discovery and client confirmations

`AgentAccessSettingsStore` atomically persists one versioned per-user `agent-access.json`, separate
from ordinary preferences. `AgentAccessPolicyService` serializes writers, watches cross-process
updates and applies restrictive intersections immediately. Privilege increases require durable save;
a failed restriction retains its effective floor and reports restart/persistence risk. Initial state
is disabled, redacted, Inspect and export, backups off. All current/future eligible clients use this
policy directly, not replicated per-client grants. Normal MCP Preferences cannot edit it.

`AgentAccessHost` owns the official SDK server and native current-user/elevation checked pipes with
server-side remote-client rejection. The packaged bridge only discovers/connects/forwards protocol
stdio. Instance metadata distinguishes ready/enabled endpoints from disabled/starting/stopping process
presence; actual executable/PID/start/user/elevation and pipe-server identity are validated separately.
Discovery refuses ambiguity or prerequisite states instead of launching around them.

CLI setup/config/status/start/stop are thin adapters. A per-user/elevation launch lease coordinates
trusted sibling executable startup, bounded readiness and a real MCP handshake. Supported detached/
breakaway process lifetime inherits no MCP stdio; prohibited jobs return an external-launch prerequisite,
not a containment bypass. The host persists after bridge exit while session cleanup remains scoped.
Installed AGENTS/CLAUDE/GEMINI guidance and full guides are distribution content, not repository/global
instruction or client-configuration installation.

`AgentRuntime` retains exact effect requirements, argument hashes, idempotency ledgers, connection-owned
jobs/results/cursors, capture/script epochs, cancellation, quotas and truthful committed outcomes.
`AgentMcpServerTool` uses negotiated SDK form elicitation or request/session/policy-bound continuation
tokens only for consequence-based confirmations, independently of authorization/effect metadata.
Routine controls, reads, new projected exports and benign shared-state changes run without another
acknowledgment. Actual data loss/overwrite, disruptive external changes, unredacted output under
Redacted, cross-session interference and broad host-list changes retain exact confirmations.
Accepted script ID/hash versions are bounded host-local state shared across eligible clients;
successful operations record acceptance, and access/data-policy changes invalidate it.
Static MCP hints mark benign controls nondestructive while retaining conservative hints on mixed
tools with destructive variants. Acknowledgment never grants authority or attests a human click. Global tightening drains
affected work and invalidates incompatible handles; data-sharing changes invalidate data views,
while backup-only changes recheck protected commits without discarding unrelated read results.
The compact Agent Access window contains global controls, disclosure and generated client setup:
no client grant table, desktop approval queue or resource manager.

### Shared source, SQL and data-sharing boundaries

`CaptureCatalog` resolves explicit opaque IDs and expected revisions on the dispatcher.
`ICaptureOperations`, device/proxy/script/import/clear services and controller/DAL implementations are
the same boundaries used by WPF; UI selection never redirects agent work. Active snapshots require
stopped captures, while immutable loaded-source reads do not stop unrelated capture.

Only the DAL opens SQLite. `IQueryDatabase` supports an opt-in provider-free trusted projection;
unsupported providers fail closed. For redacted agent SQL, `SqLtQueryProjection` reads the frozen
source and creates a fresh database containing only projected values, not copied source schema SQL,
defaults/triggers or raw freelist pages. Shared `SazSanitizer` detectors process HTTP text and decoded
base64 bodies; opaque/oversized content is omitted. Stable per-view device/address pseudonyms support
typed filtering and preserve control IDs/revisions/hashes. Filtering is best effort, not confidentiality.

`SqLtQuerySession` uses existing read-only authorizers, statement validation, progress cancellation/
deadlines and result quotas. `SqLtQueryResult` preserves complete ordinal types/labels and batches wide
reads within native column limits. Pages, exact value chunks and CSV/JSON exports read the same
projected immutable result, never rerun SQL or reopen raw data. Structured MCP/text fallback egress
shares bounded recursive projection. Built-in analysis can compute original-data metrics locally,
then project outbound DTOs; substitutions can make arbitrary SQL semantics differ.

Raw details, evidence, session WebSockets and canonical reports retain source/snapshot provenance,
reader/export pins and honest unavailable evidence. Script source is filtered before chunking;
original revision/hash stays authoritative and filtered text is not silently round-tripped. Compilation
does not install code and disables #load/#r resolution. Activated C# remains trusted in-process code,
not a sandbox. No generic filesystem, shell or write-SQL tool is introduced.

`CaptureReadonlySources` opens native/SAZ/ETL inputs without changing active rows, devices or selection.
SAZ/ETL share `PreparedCaptureImport`, existing bounded parsers/table factories and a DAL working
database, then the native loader. Only complete prepared views/source state publish. The existing
loaded-source registry owns connections/workspaces and protects original file paths/hardlink identities.
Destructive imports separately replace exact active scopes through atomic DAL transactions.

### Files, backups and guarded lifetime

Typed absolute paths reuse `CaptureFileInputs`, `CaptureFileExports`, guarded local NTFS/ReFS directories,
input identity/hash checks and shared serializers. `CaptureFilePublication` binds explicit overwrite
to the observed identity/length/hash, obtains required preimages and atomically renames an owned handle.
A new destination appearing after preflight is never overwritten. Loaded originals/aliases remain
protected. Native/raw capture, script, diagnostics and local report files retain original fidelity;
agent query exports retain their projected values. Raw local output is disclosed, not privacy-safe.

Canonical multi-file reports stage outputs and all required preimages before replacing only exact
manifest members. Unrelated files remain. Individual files are atomic, not an entire directory or
machine-wide transaction; partial/unknown receipts retain recovery paths and prohibit blind retries.

`AgentMutationProtection` carries trusted agent origin through dispatcher hops into shared pre-commit
hooks. `AgentBackupStore` creates flushed native database snapshots via the DAL or exact file preimages,
with owned manifests/hashes/scope/exclusions and prepared/committed outcomes. It counts operation
bundles, keeps newest 10 within 2 GiB and pins active recovery copies. A complete new backup precedes
pruning; backup/quota/retention failure blocks protected destruction. Desktop-origin operations are
unchanged. Backups exclude memory-only WebSockets, unsaved scripts/SQL and device/network changes.

`ApplicationShutdown` coordinates revision-bound SQL Save/Discard/Cancel, captured-data save/discard,
draft acknowledgment, shared capture stop/drain, optional explicit Xbox proxy disable, final post-stop
backup and settings persistence. It retains backup pins until actual database disposal. Cancellation/
stale decisions/failed recovery resume admission and document/UI state; partial stopped/saved effects
are reported without claiming rollback. Normal human Close retains its dialogs. Inspector shutdown
is restricted to sole-client idle headless housekeeping and revalidated at exit; broader effects
require Full control. Requested shutdown is distinct from confirmed process exit.

Exact-owner/revision resource recovery and operator takeover are typed runtime operations; private
results/cursors never transfer. Normal capture/script controls and the selected-capture operator
takeover action replace the old dialog's resource grid. Final cleanup attempts all owned entries,
keeps retryable recovery visible and does not dispose the active database after blocked cleanup.
Offline forbidden-member ratchets remain intact; stateful dispatch has a separate exact profile.

## Data Layer

The data abstraction layer wraps SQLite via `Microsoft.Data.Sqlite`:

- **DataAbstractionLayer** — Static facade exposing `Database` (active) and `LoadDatabaseFromFile()` (read-only)
- **SqLtDatabase** — `IDatabase` implementation managing SQLite connections
- **SqLtDataTable** — `IDataTable` implementation with event-driven row lifecycle
- **SqLtDataset / SqLtDataRecord** — Lazy-loading query results with enumeration support

**Database tables:**

| Table | Created By | Fields |
|---|---|---|
| `CaptureDevices` | App startup | DeviceType, DeviceName, CaptureType |
| `WebProxyConnections` | WebServiceCaptureMethod | Request/response metadata, timestamps, headers, bodies; optional client process columns (`ClientProcessName`, `ClientProcessId`, `ClientProcessStartTime`, `ClientProcessStatus`), response columns (`ResponseTrailers`, `ResponseBodyTruncatedAt`) and `HeadersUninspectable` (each session's header history: `0` no known loss, `-1` unknown, as for a capture saved without the column, and `1` uninspectable, which sanitized exports leave out) |
| `NetworkTracePackets` | NetworkTraceCaptureMethod | PID, TID, timestamp, flags, payload |

## Design Patterns

| Pattern | Usage |
|---|---|
| **MVVM** | WPF data binding with `INotifyPropertyChanged` models |
| **Strategy** | Pluggable `ICaptureMethod` and `ICaptureAnalyzer` implementations |
| **Repository** | `IDatabase` / `IDataTable` abstraction over SQLite |
| **Observer** | Event-driven updates (`RowAdded`, `PropertyChanged`) |
| **Singleton** | `CaptureAppModel`, capture methods, analyzers |
| **Command** | WPF `ICommand` implementations for UI actions |
| **Factory** | `NetworkTraceEngine` for local/remote trace engines; `ReportViewModelFactory` for reports |

## Concurrency Model

- **UI thread** — All WPF operations marshalled via `PublicUtilities.SafeInvoke()` using `Dispatcher.BeginInvoke`
- **Analysis** — `ICaptureAnalyzer.RunAsync()` runs on background threads
- **Rule execution** — `Parallel.ForEach` for concurrent rule processing with `ConcurrentBag<RuleResult>` for thread-safe result collection
- **Logging** — `BlockingCollection<string>` with dedicated background consumer task
- **Port allocation** — `ProxyPortPool` uses `lock` for thread-safe port management

## Key Dependencies

| Package | Version | Purpose |
|---|---|---|
| `Microsoft.Data.Sqlite` | 11.0.0 | SQLite database operations for capture storage |
| `SQLite` | 3.55.0 | Native SQLite engine; schema preflight tests pin its version and Windows x64 DLL identity |
| `Microsoft.Web.WebView2` | 1.0.3912.50 | Chromium-based web view for HTML report rendering |
| `Microsoft.CodeAnalysis.CSharp.Scripting` | 5.3.0 | Dynamic C# script compilation for traffic modification |
| `JsonDocumentPath` | 1.0.3 | JSON path queries for document navigation |
| `Microsoft.AspNetCore.App` | (framework) | Web server utilities |
