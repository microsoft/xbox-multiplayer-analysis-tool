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
- **InternetProxy** — Windows WinInet P/Invoke wrapper for system-level proxy configuration
- **CertificateManager** — SSL/TLS certificate handling for HTTPS decryption
- **FiddlerSazHandler** — Import/export support for Fiddler SAZ archive format
- **ScriptHost** — Roslyn-based C# script execution for on-the-fly traffic modification

**Data storage:** `WebProxyConnections` table with request/response metadata (timestamps, headers, bodies, status codes, client IP), for traffic from a PC the client process (image name, PID, start time and status), and response trailers and where a capture truncated a long response body.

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

### Product telemetry

Product telemetry is included by default. `-p:EnableProductTelemetry=false` removes the SDK and its
activation assets, consent and sampling implementations, and the product telemetry menu. Enabled builds
define `XMAT_PRODUCT_TELEMETRY`; conditional calls and guarded callbacks prevent disabled collection.

`XMAT\Logic\Telemetry` is part of the application assembly. `XmatTelemetryService` owns the per-launch
session, fixed feature counters, explicit operation IDs, and a consent export gate. Individual capture and
analysis operations retain their own timing/context, including simultaneous runs and restored/loaded/imported
origins. `TelemetryConsentPreferences` reads a per-user HKCU DWORD through `TelemetryConsentStore`.
Only explicit `1` accepts; absent, invalid, or unreadable values fail closed with sanitized diagnostics.
`MainWindow` prompts for absent consent and exposes Options > Product Telemetry for opt-in/opt-out.
Cancel leaves consent unchanged. A change revokes the existing session before writing the preference;
failed writes leave the session off and display a localized warning.
The service retains unfinished operations and finalizes them as cancelled before `SessionSummary`/
`AppClosed`, so normal exit does not abandon active capture measurements.

The old OpenTelemetry/OneCollector reporter and packages are removed. Ordinary builds include the SDK
adapter, which may instantiate a client only with saved consent.
The injectable service factory requires accepted consent and no
`XMAT_SUPPRESS_TELEMETRY` override before reading metadata or constructing a reporter.
Revocation closes the service's send gate and clears pending operation registrations and counters without
emitting XMAT closure/summary events. It does not shut down the SDK or alter its optional-data policy.
The retained client is reused after later opt-in and shut down at application exit; SDK shutdown may flush
queued events and emit health events. Cancellation and purge are not promised.
`TelemetryTraffic` exclusion is acquired before SDK activation and retained through teardown,
including Required SDK health events and WinINet/system-proxy traffic.

Environment metadata is read for an explicitly requested local sample or an opted-in live session.
The host sandbox can be included; XMAT does not read or generate a persistent machine/installation ID.
SDK-added metadata requires separate review. Field and event names are case-sensitive. Ordinary builds
require an internal telemetry package feed.

Lifecycle hooks reside in `App`/`MainWindow`; controller/result boundaries report real operations, and WPF
interaction hooks report fixed view/filter/report categories. Programmatic filter initialization is excluded.
Capture rows and script exceptions contribute counts only; their contents are never passed to the reporter.
Proxy rows are counted at storage time before UI dispatch, and listener startup is reported only after
binding succeeds. Import cancellation is returned per task rather than through controller-wide state.
Statistics navigation uses WebView2 IDs for local correlation; visible inspection-mode tracking handles
late responses, already-selected payloads, and the default timeline without duplicate binding notifications.
Collector registration, retention/access policy, and backend enrichment review are external release gates.

An explicit `--telemetry-sample` launch instead selects
`LocalTelemetrySampleReporter`. It uses the same event attribute mapping, a bounded 256-record channel,
and a background UTF-8 JSON Lines writer, with no collector reporter/key or telemetry network export.
This opt-in development run reads the permitted metadata and creates only the requested new output file;
it creates no SDK/offline replay queue. GUI consent is still prompted/stored independently; changing the
upload preference does not stop an explicitly requested local file sample. Suppression disables sampling.
Its normalized `name`/`time`/`resources`/`data` envelope is not a claim about a future SDK wire format.
See [TELEMETRY.md](TELEMETRY.md) for exact fields, event semantics, and generation instructions.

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
| `Microsoft.Data.Sqlite` | 10.0.7 | SQLite database operations for capture storage |
| `Microsoft.Web.WebView2` | 1.0.3912.50 | Chromium-based web view for HTML report rendering |
| `Microsoft.CodeAnalysis.CSharp.Scripting` | 5.3.0 | Dynamic C# script compilation for traffic modification |
| `JsonDocumentPath` | 1.0.3 | JSON path queries for document navigation |
| `Microsoft.AspNetCore.App` | (framework) | Web server utilities |
