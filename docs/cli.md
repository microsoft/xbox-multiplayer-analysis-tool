# Command line

[Back to README](../README.md)

Xbox Multiplayer Analysis Tool includes a command-line tool, `xmat.exe`, that runs its capabilities without the GUI,
for example from scripts or CI. It ships next to `XboxMultiplayerAnalysisTool.exe`: the CI build artifact contains both,
and so does the build output of the `XMAT.Cli` project. Like the GUI, it needs x64 Windows with the .NET 10 Desktop
Runtime and ASP.NET Core Runtime; without them the .NET loader fails before xmat runs, so there is no JSON output and
none of the exit codes below. Where the GUI and `xmat.exe` share a capability, such as Xbox Live analysis, it is
implemented once as a UI-free operation under `XMAT/Operations` and both are thin adapters over it, so a fix applies to
both. Other capabilities move over time; the [capability table](#what-runs-headless) shows which ones run headless.

Agents can use `analyze` for isolated offline file analysis, or `agent` commands to configure, launch and stop
persistent desktop/headless [Agent Access (MCP)](agent-access.md). SQL, live capture, scripts, imports and detailed
reports use MCP's shared application services, not another implementation inside the CLI. Its stdio companion is
`AgentBridge\XMAT.AgentBridge.exe`, not `xmat.exe`. Direct CLI command coverage and MCP action availability are separate.

## Using xmat.exe

```
xmat analyze INPUT --out DIR [--device ID] [--fail-on findings] [--max-input-mib N] [--max-data-mib N]
             [--max-record-mib N] [--max-records N] [--process NAME_OR_PID]... [--exclude-process NAME_OR_PID]...
xmat export INPUT --out FILE [--format xmatcap|saz|sanitized-saz|har|sanitized-har] [--device ID]
            [--allow-lossy-har-timings] [--process NAME_OR_PID]...
            [--exclude-process NAME_OR_PID]... [--host PATTERN]... [--exclude-host PATTERN]...
            [--host-mode glob|exact] [--status VALUE]... [--method VALUE]... [--match-none]
            [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]
xmat mark-capture-text INPUT --out DIR --interpret as-stored|legacy-one-layer [--max-input-mib N]
xmat replay INPUT --request SPEC --out DIR [--save-saz] [--device ID] [--repeat N] [--parallel N] [--unconditional]
            [--verify] [--verify-diff] [--url URL | --origin URL] [--method METHOD] [--header "NAME: VALUE"]...
            [--remove-header NAME]... [--body-file FILE] [--expand-includes] [--allow-include FILE]...
            [--form NAME=VALUE|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]...
            [--follow-redirects N] [--timeout SECONDS] [--max-response-mib N] [--http-version auto|1.1|2]
            [--connect-to IP:PORT] [--proxy URL] [--managed-proxy CAPTURE_ID --allow-managed-proxy]
            [--client-cert THUMBPRINT] [--allow-client-cert ORIGIN] [--windows-auth] [--allow-windows-auth ORIGIN]
            [--allow-unsafe-methods] [--allow-origin-change] [--allow-connect-to] [--allow-proxy] [--accept-stored-text]
            [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]
xmat replay-routes [--instance ID]
xmat compose --url URL | --request-file FILE | --raw FILE --target ORIGIN --out DIR [--save-saz] [--allow-raw]
             [--fix-content-length] [--sequence START-END] [--method METHOD]
             [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE]
             [--expand-includes] [--allow-include FILE]... [--empty-body]
             [--form NAME=VALUE|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]...
             [--repeat N] [--parallel N] [--follow-redirects N] [--timeout SECONDS] [--max-response-mib N]
             [--http-version auto|1.1|2] [--connect-to IP:PORT] [--proxy URL] [--client-cert THUMBPRINT]
             [--allow-client-cert ORIGIN] [--windows-auth] [--allow-windows-auth ORIGIN] [--allow-unsafe-methods]
             [--allow-origin-change] [--allow-connect-to] [--allow-proxy]
             [--managed-proxy CAPTURE_ID --allow-managed-proxy]
xmat save-request INPUT --request SPEC | --request-file FILE | --url URL --out DIR [--device ID] [--method METHOD]
                  [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE]
                  [--expand-includes] [--allow-include FILE]...
                  [--empty-body] [--form NAME=VALUE|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]...
                  [--unconditional] [--http-version auto|1.1|2] [--include-sensitive]
                  [--allow-origin-change] [--accept-stored-text] [--max-input-mib N] [--max-data-mib N]
                  [--max-record-mib N] [--max-records N]
xmat curl INPUT --request SPEC | --request-file FILE | --url URL --out DIR [--include-sensitive] [--device ID]
          [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE]
          [--expand-includes] [--allow-include FILE]...
          [--empty-body] [--form NAME=VALUE|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]...
          [--unconditional] [--http-version auto|1.1] [--allow-origin-change] [--accept-stored-text]
          [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]
xmat code INPUT --request SPEC | --request-file FILE | --url URL --out DIR --language powershell|csharp|python
          [--include-sensitive] [--device ID] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]...
          [--clear-headers] [--body-file FILE] [--expand-includes] [--allow-include FILE]...
          [--empty-body] [--form NAME=VALUE|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]...
          [--unconditional] [--http-version auto|1.1|2] [--allow-origin-change] [--accept-stored-text]
          [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]
xmat capture --port N --duration-seconds N --out FILE.xmatcap [--listen IP] [--root-pfx FILE] [--autoresponder RULES_FILE | --rules RULES_FILE]
             [--shape off|min|avg|exc|broken|disconnect] [--down-kbps N] [--up-kbps N]
             [--latency-ms N] [--jitter-ms N] [--body-timeout-seconds N] [--shape-profile FILE]
             [--breakpoints FILE | --break-request URL | --break-mock-response URL | --break-origin-response URL]
             [--upstream-proxy URL [--upstream-credential ID] [--gateway-timeout-seconds N]]
xmat gateway get --instance ID --capture ID
xmat gateway set --instance ID --capture ID --revision N
                 (--direct | --upstream-proxy URL [--upstream-credential ID] [--gateway-timeout-seconds N]) --accept
xmat gateway credentials list
xmat gateway credentials add --alias NAME --upstream-proxy HTTPS_URL [--credential-stdin]
xmat gateway credentials remove --credential ID --accept
xmat doctor --for analyze
xmat doctor --for agent
xmat agent setup [--enable true|false] [--data redacted|complete] [--actions inspect|full] [--backups true|false] [--accept]
xmat agent start [--mode headless|desktop]
xmat agent status [--instance ID]
xmat agent config --client copilot|claude|codex|gemini [--launch headless|desktop|none] [--instance ID]
xmat agent stop --instance ID [--accept] [--save-capture ABS.xmatcap --overwrite | --discard-data] [--discard-sql] [--discard-scripts] [--disable-xbox-proxies]
xmat help [COMMAND]
xmat --version
```

After parsing `replay`, `compose`, `curl`, `code` or `save-request`, xmat first checks that `--out` names a valid local
drive or volume target, without reading input or touching the file system. It then reads, freezes and admits the input.
Only an admitted run tries to reserve private output; that later step discovers a missing parent, an existing output or
a reservation-time storage failure.

### Foreground proxy capture

`capture` listens on `127.0.0.1` by default. Choose a specific PC address with `--listen IP` for a development kit
or another PC; `0.0.0.0` accepts connections on all IPv4 interfaces. Configure the client to use that explicit proxy
separately. This command never changes system proxy settings, certificates, firewall rules or console settings,
and does not require an administrator or a packet driver. Routing a consumer retail console through it is not provided.

The required duration is 1-86400 seconds. At normal expiry the listener stops and a new private `.xmatcap` file
is published atomically; an existing file is never overwritten. Its parent directory must already exist and support
Windows permissions. Readiness is printed to stderr; stdout remains one final `xmat-cli/1` JSON document, with a
`capture` object containing record count, file size, SHA-256, protection status and optional `networkShaping` history.
It also reports the selected gateway kind, canonical endpoint, credential reference and timeout, never credential
material.
**Ctrl+C cancels and publishes nothing**, matching analyze/export. Interrupted or failed runs remove their private
staging files; cleanup failures return exit 7. Captures contain raw traffic and should be treated as sensitive.
New captures use the literal-text format, so replay and sanitized export do not require legacy-text consent.
The recorder stops with a failure rather than publishing an incomplete result if it exceeds 100000 sessions,
64 MiB in one projected update, or 512 MiB of cumulative projected data. These are capture limits, not analysis limits.

`--upstream-proxy` selects one explicit HTTP(S) gateway for every outbound route in this foreground capture, including
HTTP, intercepted HTTPS, WS/WSS, opaque CONNECT, and clear HTTP/1.x or `ws://` carried inside an inspected CONNECT.
Only a bypassed Upstream CONNECT whose authority cannot be represented canonically receives `400` before the CONNECT
success; an inspected TLS CONNECT receives `200`. For clear inner HTTP in either route, an invalid authority or Host
receives `400`, while a non-HTTP scheme or authority mismatch receives `421`. The option requires an explicit port.
XMAT never falls back to Direct, never consults the system proxy and disables HTTP/3 in this mode.
`--upstream-credential` selects an immutable endpoint-bound Basic reference created locally by
`gateway credentials add`; Basic requires an HTTPS gateway.
The 15-second gateway connection/TLS-handshake deadline can be set from 1 to 60 seconds. It does not bound a gateway
response wait, which retains the shared `HttpClient` timeout used by Direct. Gateway failures use fixed local
502/503/504/508 responses and codes; no password is accepted on the command line.

`gateway get|set` uses the same authenticated local `AgentHostConnection` as other guarded host operations. It does not
enable Agent Access or launch a host. Set requires the exact capture revision and `--accept`, and applies only while the
capture is writable, stopped and non-transitioning. Credential list/add/remove are local per-user store operations.
Add reads a user name and password locally, or two bounded lines from standard input with `--credential-stdin`.
Interactive user-name characters are echoed only while stderr is attached to the console; redirected stderr repeats
neither value, and the password is never echoed. JSON repeats neither value, and neither is accepted as a command-line
argument. Standard input is strict UTF-8, independent of the active console code page, with one optional BOM only at
the start of the complete stream. Each decoded value must fit Latin-1; supplementary-plane characters are rejected.
Only the first two standard-input lines are read, as user name and password; later input is ignored and is not
drained.
Aliases are 1–80 characters without surrounding whitespace or controls, user names are 1–256 Latin-1 characters
without controls or `:`, and passwords are 1–4096 Latin-1 characters without controls. An invalid alias, user name,
password or redirected input is a usage error (exit 2).
Ctrl+C while either prompt is waiting cancels immediately (exit 130) and publishes no credential. Protected-store
failures remain prerequisite failures (exit 4). Remove refuses a reference still present in saved capture settings.
Credential files are shared by the GUI, headless host and CLI under
`%LOCALAPPDATA%\Microsoft\Xbox Multiplayer Analysis Tool\GatewayCredentials`. This deliberately uses
machine-local application data: DPAPI CurrentUser ciphertext is user-bound but is not portable to another machine.
Removal also refuses while a local XMAT Agent Access host is active, so an unsaved or running capture cannot lose the
credential snapshot it is entitled to use; stop those hosts and retry.

Gateway command failures use stable, data-free codes:

| Code | Exit | Meaning |
|---|---:|---|
| `gateway.credential.invalid-endpoint`, `gateway.credential.invalid-input` | 2 | The endpoint, alias, user name, password or redirected credential input is invalid |
| `gateway.credential.stdin-required` | 2 | `--credential-stdin` does not exactly match redirected standard input |
| `gateway.credential.failed`, `gateway.credential.remove-failed` | 4 | The protected local credential store could not create or remove the reference |
| `gateway.credential.host-active`, `gateway.credential.in-use` | 5 | Removal is blocked by a local Agent Access host or a saved capture reference |
| `gateway.approval-required`, `gateway.set-failed`, `gateway.unavailable` | 4 | Consent, the selected host/capture state, or another gateway prerequisite prevented the operation |
| `cli.cancelled` | 130 | Credential input was cancelled before a reference was published |

Responses use the proxy's default streaming policy, independent of GUI preferences: media and event streams flow
immediately, other responses stream when they exceed the **32 MiB** capture prefix limit. Forwarding is not limited
to that prefix. Saved captures retain truncation markers, response trailers and known live-header provenance;
Unsanitized SAZ exports preserve them alongside shaping history. Normal duration expiry records the received prefix and end
timestamp of an open stream before publishing. Streaming preference controls are not CLI options yet.

Without `--root-pfx`, HTTPS/WSS CONNECT tunnels are forwarded and shaped but not decrypted; only their CONNECT
records are saved. Inspection requires an explicit **passwordless RSA or ECDSA CA PFX containing its private key**, whose public
root the client already trusts. Protect this input file with private Windows permissions. The certificate is loaded
ephemerally; xmat never imports it into a store. Windows TLS requires temporary private-key containers for generated
host certificates: these are deleted on normal certificate disposal, but forced termination may leave orphaned
key files. This is separate from trust-store installation. There is no implicit reuse of the GUI's certificate or preferences.
Scripts, automatic device configuration, process attribution, WebSocket payload archiving and interactive stop/save
are not part of this foreground command.

With `--root-pfx` on a QUIC-capable PC, the same capture also listens for **native HTTP/3 on UDP at
the configured port**. Without a CA it remains TCP-only; there is no opaque native QUIC tunnel.
The client must route QUIC to XMAT while preserving the real origin authority and TLS SNI and trusting
the supplied CA; an HTTP proxy setting alone is insufficient. The origin leg requires actual HTTP/3
and reports a captured `502` instead of silently falling back to TCP. See [native HTTP/3 capture](web-proxy.md#native-http3-capture)
for prerequisites, a routing example and limitations. Native QUIC bypasses every network-shaping mode
and has no process attribution. Unsupported QUIC adds the warning `capture.http3.unavailable` while
leaving HTTP/1.1 and HTTP/2 available. A UDP bind failure is `capture.listen.unavailable` and stops
startup; it does not silently disable the requested listener.

For example, `xmat capture --port 8888 --duration-seconds 120 --out shaped.xmatcap --shape min
--body-timeout-seconds 1800` applies the min preset while preserving a bounded total upload deadline.
See [network shaping](web-proxy.md#network-shaping) for rates, RTT semantics and scope.
`--shape-profile FILE` accepts the following JSON instead of the shaping flags:

```json
{
  "version": 1,
  "initial": { "mode": "shape", "downKbps": 1000, "upKbps": 700, "latencyMs": 50, "jitterMs": 0 },
  "bodyTimeoutSeconds": 120,
  "schedule": [
    { "afterSeconds": 30, "profile": { "mode": "broken" } },
    { "afterSeconds": 45, "profile": { "mode": "disconnect" } },
    { "afterSeconds": 60, "profile": { "mode": "off" } }
  ]
}
```

Times are relative to listener readiness, strictly increasing and before the requested end time. At most 1024
changes and 256 KiB of profile JSON are accepted. Unknown properties are rejected. Live changes affect existing
connections; `broken` rejects only new connections, while `disconnect` also aborts existing ones.
The GUI and CLI share profile validation and the shaping operation; GUI preferences are never CLI defaults.
`analyze` and `export` preserve the recorded conditions without activating them, including sanitized SAZ export.

`--autoresponder RULES_FILE` (or its `--rules RULES_FILE` alias) loads the existing ordered AutoResponder rule JSON
using the same strict, 4 MiB-bounded
loader as `autoresponder validate`. All rules are staged before the capture listener starts; an unreadable or invalid
file fails without opening the listener or publishing a capture. Matching requests execute their configured action
and are recorded in the capture; response actions return the configured mock, `drop` closes without a response,
and `reset` resets the connection or request stream.
Unmatched requests continue to the origin unless a version 2, 3 or 4 file explicitly sets
`"unmatched": "local404"`; then XMAT returns an empty 404 without contacting the origin. Offline `autoresponder test`
reports a null `matchedRuleIndex` in either case: `action` is `local404` and `responseStatus` is 404 for a local miss;
`action` is `passthrough` and `responseStatus` is null for passthrough. Rule actions `drop` and `reset` report their
matched index and action with a null response status.
The terminal capture actions apply to intercepted HTTP/1.1 and HTTP/2 requests; no HTTP/3 Drop/Reset behavior is guaranteed.
Use `xmat autoresponder test RULES_FILE --saz INPUT.saz` instead of `--url` to test the archived methods and URLs
in frame order. The `autoResponder.sessions` array reports only the first matching rule's one-based index, action and
predicted status for each request. It evaluates rules, not capture policies or origin responses. Nothing is sent,
saved or activated. Both inputs must be local files; the archive limits are 128 sessions, 8 MiB on disk and in
total expanded data, and 2 MiB per entry. Invalid or unsupported input fails the whole test with no partial results.
`CONNECT` is outside AutoResponder's intercepted HTTP scope and is not a valid single-request preview method.
`--rules RULES_FILE` can replace the positional rules file for `validate`, `test` and FARX `export`; specifying both
selectors is a usage error.

`xmat autoresponder import INPUT.farx` previews conversion of a Fiddler Classic AutoResponder file to XMAT's native
version 4 JSON. `xmat autoresponder export RULES_FILE` previews conversion in the other direction. A preview returns
only converted, disabled-approximation and preserved-unsupported counts plus stable reason-code counts. Add both
`--out FILE` and `--include-sensitive` to publish a new private `.json` (import) or `.farx` (export); an existing file
is never replaced. Conversion never enables rules, starts a listener, reads referenced files, resolves a host or
sends a request. FARX export always writes its master activation switch off.
An export preview can succeed with `farx.export.*` unsupported reasons; publication is then blocked and writes no file.

FARX import is atomic and bounded to 128 entries, 4 MiB of XML, 64 KiB of decoded response headers and 1 MiB per
decoded body. DTDs and malformed XML/base64 fail atomically. Non-identity `Content-Encoding`, and non-identity or
malformed `Transfer-Encoding`, preserve the affected rule as opaque without speculative decompression or de-chunking.
Plain and `NOT:` matches retain Fiddler's case-insensitive comparison;
`EXACT:` stays literal and case-sensitive; a literal that differs from its canonical HTTP URL stays opaque.
Fixed redirects and status-only actions are disabled approximations.
File/URL actions, substitutions, breakpoints, delay/header/flag actions and newer encoded rules remain disabled opaque
records so a later FARX export does not silently discard them. A source-enabled approximation or unsupported entry
makes match preview `indeterminate` and prevents automatic `capture --autoresponder` activation until the GUI
conversion review is accepted. Export consent is not conversion review. Review never enables an approximation or
makes an opaque entry executable.
Reason codes are stable and data-free. Direct conversions use `farx.converted.*`, disabled approximations use
`farx.approximated.redirect` or `farx.approximated.status`, preserved incompatibilities use
`farx.unsupported.*`, normalization notes use `farx.note.*`, and native-export equivalence reports use
`farx.export.*`.
JSON adds `autoResponder.verdict` to match previews and an `autoResponder.farx` object with `entryCount`,
`converted`, `approximated`, `unsupported`, `indeterminate`, `published` and aggregated `reasons`; existing fields
retain their meanings and no rule content is returned.
Only intercepted traffic is eligible:
without `--root-pfx`, HTTPS/WSS CONNECT traffic remains opaque and cannot match rules. The foreground command does
not load GUI scripts or GUI policy state. Use synthetic data and trusted local endpoints when testing.

For a human-operated request breakpoint, start `xmat capture` in a local terminal with
`--break-request http://127.0.0.1:8000/sample` in addition to the required capture options. Configure your test
client to use the proxy. This matches the exact URL (any method except CONNECT); use a literal loopback IP, no
credentials, query or fragment, and a loopback listener. Intercepted HTTP/1.1 and HTTP/2 are eligible;
opaque TLS, WebSockets, native HTTP/3, policy vetoes and AutoResponder responses are not.

The terminal shows a pause ID, stage, request number and body byte count, not the URL, headers or body. Type
`resume ID` to continue that pause, `abort ID` to replace it with a local 403, or `resume-all` / `abort-all` to act on
the exact currently pending snapshot. A bulk decision reports each snapshot ID plus accepted and skipped totals.
Pauses admitted after its snapshot are excluded. If that run ended before admission, the terminal prints
`xmat: breakpoint run ended; no decisions were applied.` and the current capture keeps running. The ID is valid for
that pause only. After 30 seconds XMAT returns a local 504. At 50 outstanding pauses or the 32 MiB retained-message
budget it returns a local 503 rather than silently forwarding. The capture records these local replies as
`breakpoint-aborted`, `breakpoint-expired` or `breakpoint-limit`. Other URLs still follow normal capture policy.
EOF (Ctrl+Z or Ctrl+D), Ctrl+C, or failure to write a required terminal notice cancels capture and publishes
nothing. Normal duration expiry saves the capture but immediately invalidates pending decisions; it does not
release pending requests. When the capture ends, XMAT closes each paused request without a reply and forwards none
of them. Some clients resend such a request by themselves, usually one without a body, so treat a resend as a new
request. Redirected input or standard error is refused before listening.

To edit a pause, type `edit ID REVISION PATCH_FILE`, optionally with `--allow-method-change` and
`--allow-origin-change`. A refusal leaves the pause pending. Method and target changes need a request pause from
`--breakpoints FILE`, which runs before AutoResponder; `--break-request URL` pauses refuse them. The patch is strict
UTF-8 version-1 JSON of at most 48 MiB and 16 levels deep, and holds exactly one `request` or `response`. Request
fields are `method`, `target`, `headers` and `body`; response fields are `statusCode`, `reason`, `headers`, `trailers`
and `body`. Header patches use `remove` and `set` (`name` plus `values`). Body patches use `representation`
(`identity` or `raw`), `mediaType`, Base64 `base64` and, for raw bodies, `contentEncoding`. XMAT regenerates framing
headers. HTTP/2 reason phrases are prohibited. A `target` must be an absolute http or https URL, not an IPv6
address with a zone identifier, and Host follows it. A request paused on its way to such an address cannot be
edited.
Edits cannot change whether the client's response has a body: XMAT refuses method changes to or from HEAD, a body
for a response that has none, and status changes to, from or between 204, 205 and 304. It refuses any trailer patch
when the client or the response uses HTTP/1.0. The capture records `breakpoint-edited` when XMAT writes an edited
response, or when an edited request gets an ordinary origin or gateway reply; a later local reply keeps its own
classification, and the edit is kept as evidence. The final breakpoint summary also reports `refusedEdits`. This
command does not expose an agent control endpoint.

To pause a **mock reply** instead, specify `--autoresponder RULES_FILE --break-mock-response URL` (or use
`--rules RULES_FILE`) in place
of `--break-request URL`. Rules run first. XMAT pauses a matching local reply (including a configured
local 404) before writing its headers or body. `resume ID` sends the mock unchanged; `abort ID` sends
an empty 403 instead. Neither contacts the origin. A rule miss configured for passthrough **can contact
the origin** and is not paused. The terminal, exact URL, lifetime and queue limits are the same.

Use `--break-origin-response URL` to pause a buffered **Forwarded response** after response policy accepts it but
before XMAT writes its final headers. **The request was already sent to the origin or upstream gateway; abort does
not undo earlier effects.**
Resume writes the accepted reply; abort replaces it with an empty local 403. Timeout and saturation send the
same local errors as request breakpoints. XMAT records the reply after a successful local write, not proof of
receipt by the client. Stopping while paused closes the request without a reply although XMAT already sent it
toward the origin; a client that resends it can produce another send. Streams (including bodies over
the capture limit), mocks, opaque tunnels, WebSockets and native HTTP/3 are not paused. Choose one breakpoint mode.

`--breakpoints FILE` selects a Match rule and is mutually exclusive with the three Exact loopback URL
`--break-*` options. The file is strict UTF-8 JSON, at most 256 KiB, admitted as a local input before the listener
starts. Version `1` has one shared matcher and one set of stages:

```json
{
  "version": 1,
  "scope": "loopbackOnly",
  "checkpoint": {
    "matcher": {
      "pattern": "http://127.0.0.1:8000/items*",
      "method": "POST",
      "mode": "glob",
      "comparison": "native"
    },
    "stages": "request, forwardedResponse",
    "statusCodes": [200, 201, 409]
  }
}
```

`mode` is `glob`, `exact`, `contains`, `not` or `regex`; `comparison` is `native`, `ordinal` or
`ordinalIgnoreCase`. The method may be `*`. Stages are `request`, `mockResponse` and `forwardedResponse`.
`statusCodes` is optional and filters only final mock or forwarded responses after response policy. A matching
exchange pauses at most once at Request and once at its actual response source; each pause gets a fresh ID and its
own 30-second limit. A response checkpoint that cannot buffer the final response is skipped rather than forcing
buffering.

`loopbackOnly` authorizes only literal loopback IP origins and never resolves DNS. `anyHttpOrigin` is an explicit
per-capture authorization for HTTP(S) origins, including DNS names, while the proxy listener still binds to
loopback. An upstream gateway requires `anyHttpOrigin`; matching uses the requested origin, not the gateway
endpoint. A forwarded-response pause means XMAT already sent the request to the origin or upstream gateway, not
that the origin definitely received it. Request and mock-response pauses remain `NotForwarded`.

The final `xmat-cli/1` report adds a data-free `capture.breakpoints` summary with scope, configured phases and
per-phase paused/resumed/aborted counts plus skipped outcomes. It contains no pause IDs, patterns, methods or request
data.

Capture failures use stable codes and never echo paths or values:

| Code | Exit | Meaning |
|---|---|---|
| `cli.output.exists`, `capture.output.exists` | 5 | `--out` already exists |
| `capture.breakpoint.terminal-required` | 2 | A breakpoint lacks interactive local input or standard error |
| `capture.breakpoint.plan.unreadable` | 3 | The `--breakpoints` file could not be admitted or read |
| `capture.breakpoint.plan.invalid` | 3 | The version-1 Match rule JSON or values are invalid, or an upstream gateway lacks `anyHttpOrigin` scope |
| `capture.output.locked` | 5 | Another program locked `--out` while publishing |
| `cli.output.parent-missing`, `capture.output.parent-missing` | 2 / 3 | The folder that should contain `--out` does not exist |
| `capture.listen.unavailable` | 5 | `--listen`/`--port` is in use, reserved or not assigned to this PC |
| `capture.ca.invalid` | 3 | `--root-pfx` is unreadable, expired, password-protected, or not an RSA or ECDSA CA that may sign certificates, with its private key |
| `capture.profile.unreadable` | 3 | The `--shape-profile` file could not be read |
| `capture.profile.invalid` | 3 | Profile JSON, values or schedule are invalid, or a change is at or after the duration |
| `gateway.credential.unavailable` | 3 | The selected foreground-capture credential reference is missing, damaged or bound to another endpoint |
| `autoresponder.rules.unreadable` | 3 | The `--autoresponder` file could not be read |
| `autoresponder.rules.invalid` | 3 | The `--autoresponder` file is invalid or exceeds 4 MiB |
| `autoresponder.rules.indeterminate` | 3 | Enabled unresolved source entries must be reviewed before capture activation |
| `autoresponder.farx.options-invalid` | 3 | FARX import/export options are inconsistent |
| `autoresponder.farx.invalid`, `autoresponder.farx.failed` | 3 | FARX or native rules could not be converted in full |
| `autoresponder.farx.output-limit` | 3 | Converted native JSON would exceed 4 MiB |
| `autoresponder.farx.not-equivalent` | 3 | FARX cannot express a native matcher without weakening it |
| `capture.output.unprotected` | 6 | `--out` is on storage without Windows permissions |
| `capture.failed` | 6 | Capture failed after starting, for example a recorder limit |

### Analyze and export

- `xmat analyze` reads a Fiddler archive (`.saz`), HTTP Archive 1.2 file (`.har`) or XMAT capture (`.xmatcap`),
  recognized by its content, and runs the Xbox Live service call rules on it. It writes `summary.json` (schema
  `xmat-analysis/1`) to `DIR`, which must not exist yet: xmat prepares the results in a private `.xmat-staging-<run id>`
  folder next to `DIR`, then renames that folder to `DIR` only when the run completes successfully, so `DIR` is either
  complete or absent. Only the user who ran xmat can open it, so `DIR` must be on a local NTFS volume and reached
  directly. Before it creates or reaches anything, xmat refuses (`cli.output.unprotected`, exit code 6) a network path,
  a mapped or substituted drive, junction, mounted folder or symbolic link in any folder above `DIR` (folders that
  OneDrive keeps online are fine), or a folder whose volume is not local NTFS, such as FAT, exFAT or ReFS; give the
  folder's real path instead. It then reads the staging folder's storage, owner and permissions back before it writes
  anything, and refuses the same way unless they keep the output private. While it runs, xmat holds the staging folder
  and every folder above it open, so none of them can be renamed, replaced or turned into a link until the results are
  published or removed. `--device` limits a capture of several devices to one, by the id (`d1`, `d2`, ...) that an
  earlier run reported. With `--fail-on findings`, xmat exits with code 10 when the rules report findings (the results
  are still written).
- `xmat mark-capture-text` creates a new marked `.xmatcap`; it never changes `INPUT`. The input must be an unmarked
  native XMAT capture. `--interpret as-stored` preserves every stored value and marks the copy as literal storage.
  `--interpret legacy-one-layer` first requires every known text value to be valid UTF-8 whose runs of `"` have even
  length, then removes exactly one historical XMAT quote-doubling layer. It never repairs a `.saz`, request file or
  arbitrary SQLite file. `--max-input-mib` defaults to 512 and permits 1 through 2,048. The command validates all known
  tables, rewrites no extension column and can use about twice the largest value plus SQLite overhead while rewriting.
  One Release run on .NET 10.0.14, rewriting a single 64 MiB value, measured a peak working set of 186,519,552 bytes
  (about 178 MiB). It publishes `capture.xmatcap` and `summary.json` (schema `xmat-mark-capture-text/1`) at the root of
  `DIR`. `DIR` has the same link-free local-NTFS requirement as `analyze`. It refuses a non-XMAT SQLite input
  (`capture.repair.input-not-xmatcap`), an invalid native XMAT schema (`analysis.input.schema`), an unsupported marker
  (`capture.format.future`, meaning any `user_version` other than 0 or 1), a marked input
  (`capture.repair.already-marked`), data outside the one-layer domain (`capture.repair.not-legacy-encoding`) or an
  invalid prepared output entry (`capture.repair.output-invalid`); no refusal publishes `DIR`.
- xmat treats its input as untrusted. By default it refuses an input (exit code 3) larger than 512 MiB
  (`analysis.input.too-large`), or one with more than 100,000 requests (a Fiddler archive) or rows in its device and
  connection tables together (an XMAT capture), an archive entry or row over 128 MiB, or more than 256 MiB of data in
  total, unzipped or read (`analysis.input.limit`); the options below change these four limits. These other limits
  are fixed or follow the allowed requests (`analysis.input.limit`): for a Fiddler archive, more than 300,064 archive
  entries of any kind by default (three per allowed request plus 64, and never more than 750,064), a central directory
  over 32 MiB by default (32 MiB per 100,000 allowed requests, at least 32 MiB and at most 80 MiB; the entry count and
  the directory size are checked before anything is unzipped), or a request or response whose headers exceed 16,384
  lines (malformed lines included) or 16 MiB (its first line, the header lines and the empty or whitespace-only line
  that ends them, with their line breaks, but not its body); for an XMAT capture, a database schema with more than 16
  entries, an entry over 64 KiB, more than 256 KiB in total, more than 64 extra columns in a table, or more than 512
  pages, 16 b-tree levels below its root or 256 overflow pages for an entry to read (these and a few other structural
  bounds, such as on the length of names, are checked before SQLite opens the file). The schema may define only the
  tables CaptureDevices, WebProxyConnections and NetworkTracePackets, each with its row id and its known columns in
  their order and with their types, then extra columns that are untyped, TEXT or INTEGER and declare nothing else; any
  other schema object, such as another table, an index, a view or a trigger, and any constraint, default or generated
  column are rejected (`analysis.input.schema`). So is a table or column name that is an SQLite keyword unless it is
  quoted, a rule stricter than SQLite's own. xmat needs CaptureDevices and WebProxyConnections and does not read
  NetworkTracePackets. Every column of both tables counts: 8 bytes for each row's id and each integer value, and the
  UTF-8 length of each text value; a column of any other type is rejected too (`analysis.input.schema`). An extra
  column may be NULL, which counts nothing; a NULL in a known column is rejected (`analysis.input.malformed`).
  WebProxyConnections may also hold, among its extra columns, the optional client process columns that XMAT writes
  (`ClientProcessName` TEXT, `ClientProcessId` INTEGER, `ClientProcessStartTime` TEXT and `ClientProcessStatus` TEXT;
  see [Capture files](capture-files.md#process-information)), its optional response columns (`ResponseTrailers`
  TEXT and `ResponseBodyTruncatedAt` INTEGER; see [Capture files](capture-files.md#streamed-responses)) and
  `HeadersUninspectable` INTEGER, which records each session's header history (see
  [Capture files](capture-files.md#header-history)), and `HarMetadata` TEXT, the sensitive bounded `xmat-har/1`
  claims/availability sidecar (see [HAR 1.2 import and export](capture-files.md#har-12-import-and-export)). One of them
  spelled or typed otherwise is rejected (`analysis.input.schema`). NULL or unreadable process and response values are
  read as missing: a session without usable process information counts as unknown, as in a capture saved without these
  columns, and one without response columns has no trailers and a complete body. Nonempty `HarMetadata` is opaque for
  `.xmatcap`, query and CSV copy but must pass bounded schema/token/string checks before HAR or SAZ interpretation.
  Redacted sharing omits it without interpretation. In `HeadersUninspectable`, `-1` is an unknown history, `0` no known
  loss, and NULL or any other value uninspectable; a capture saved without the column has an unknown history. A Fiddler
  archive whose directory records are missing, inconsistent or span several disks is rejected with
  `analysis.input.malformed`; single-disk ZIP64 archives are supported. These limits bound the capture data that
  xmat reads, not its exact memory use, and how many calls fit depends on the data: typical Xbox Live traffic stores
  about 5.6 KB per call, so about 45,000 calls fit in the default 256 MiB. For a capture that only these limits
  refuse, raise them, up to their maximums, or use the GUI; the GUI applies the header and schema checks too, but they
  do not bound how much memory it uses. HTTP bodies are analyzed as stored: compressed or chunked bodies are never
  decoded. A Fiddler archive's start lines and headers are read as Latin-1, one character per byte, or as UTF-8 for a
  message whose XMAT encoding flag says so (see [Capture files](capture-files.md)); a header name may contain an
  apostrophe, as HTTP allows. A malformed HTTP header line in a Fiddler archive is skipped instead of refusing the
  archive, and its session's header history is uninspectable, so `--format sanitized-saz` leaves it out; the XMAT
  captures and Fiddler archives that `xmat export` writes keep each session's header history. The run reports the
  warning `analysis.input.malformed-header` once. The header limits cover the sanitized exports that were
  tested, not every archive that can be written: XMAT can record messages whose headers exceed them and export them in a
  plain or sanitized Fiddler archive; xmat refuses such an archive (`analysis.input.limit`) and the GUI does not import
  it, rather than truncating it. A request whose request line, other than a `CONNECT`'s, names an absolute `http`,
  `https` or `ftp` URL with a valid host name or address and a port from 1 to 65535 takes its host and port from that
  URL, as HTTP requires, whatever its `Host` header says; analysis still names its service by its `Host` header when
  the request has a well-formed one, even an empty one, and by the URL's host otherwise. Any other request line, such
  as a path, leaves the scheme unknown, and analysis keeps the request's path rather than making up a URL. A request
  with neither such a URL nor a usable `Host` header (missing, empty, whitespace-only or on a malformed line) is kept
  without a host, and the GUI's Block and Bypass actions do not apply to it. xmat analyzes such a request with an
  empty host and its path only, as it does a request with such a URL whose `Host` header is empty or whitespace-only,
  and reports either as an unknown service (`service-<n>`). A session flag `x-clientip` without a value is malformed
  (`analysis.input.malformed`). A frame whose non-empty request line or status line has no second field (the URL or
  the status code) is skipped like an incomplete frame, one without its request or its metadata, with the warning
  `analysis.input.incomplete-frame`. The other frames are still analyzed; when no frame is left, there is nothing to
  analyze (`analysis.no-data`, exit code 3) and nothing is published. A request whose time is unknown, such as a timer
  that Fiddler never set, or earlier than 1601 is read but not analyzed, as the rules compare calls by their time.
- HAR input is strict UTF-8 JSON with at most 64 nesting levels and 100,000 entries. Duplicate object keys, invalid
  UTF-8 or surrogate escapes, a URL over 64 KiB, a property name over 256 UTF-8 bytes, a JSON number over 1,024 bytes,
  a non-body scalar over 1 MiB, or a reconstructed request/response head plus decoded body over 16 MiB is refused.
  Detection streams past an optional initial UTF-8 BOM and JSON whitespace within the input limit. One entry may
  contain at most 262,144 JSON tokens and one file 4,194,304, counting keys, containers and scalars, including skipped
  fields and `log.creator`. Before a retained token is allocated, it is charged 64 bytes plus a conservative
  UTF-16/byte payload estimate against the 128 MiB entry budget. A retained number whose text is not its canonical
  decimal form, such as one with an exponent, costs 256 bytes of fixed overhead plus its length. The bounded serialized
  sidecar, decoded bodies and operational heads are checked before materialization against the independent 128 MiB
  entry and 256 MiB aggregate retained-data limits. The
  first input, token, entry, message or retained-data bound reached refuses the file; the
  limits do not guarantee capacity for 100,000 maximum-sized entries. String limits use unescaped UTF-8 units. Stored
  metadata gets 1,024 generated envelope tokens beyond the unchanged 262,144-token claims cap; encoded JSON, UTF-16
  storage and writer scratch have separate bounds. Invalid or over-limit stored metadata refuses HAR or SAZ export.
  Response `content.text` is already HTTP-decoded HAR content: base64 is decoded once, plain text is transcoded to
  UTF-8, and XMAT never decompresses it again. Request `postData.text` is UTF-8 text; params-only data stays unavailable
  rather than becoming invented form bytes. The private `_xmat.requestBody` form is strict base64 captured entity
  octets and cannot appear with standard post data. Header arrays retain order, casing and duplicates in the sensitive
  `xmat-har/1` sidecar; operational heads remove stale framing/coding fields only when the represented body is decoded.
  Body payloads are stored once in session body columns; the sidecar keeps their shape, representation and encoding
  choices. `status: 0` remains unavailable. Empty protocol versions use synthetic HTTP/1.1 only in the operational
  head and stay unknown in the sidecar. Missing phase fields make timing unavailable; missing MIME and invalid
  advisory `content.size` claims stay unknown. Compatibility normalization reports `analysis.input.har-normalized`;
  unusable phase timings report `analysis.input.har-timing-unavailable` and remain unavailable. Skipped `ws`/`wss`
  entries report `analysis.input.har-websocket-skipped`; `pages` and `pageref` are dropped together with
  `analysis.input.har-pages-dropped`.
- Before hashing or reading an XMAT capture, xmat opens the same guarded file identity that SQLite reads immutable.
  A `-journal`, `-wal` or `-shm` file or a WAL-mode database is refused as
  `analysis.input.live-database`; a location for which Windows cannot provide a normalized final path is refused as
  `analysis.input.location-unsupported`; and a file already open for writing is
  `analysis.input.unreadable` (all exit code 3). Sidecars created after admission are never consumed. The SHA-256 and
  analyzed rows come from that one guarded file even if an alias is retargeted.
- `--max-input-mib`, `--max-data-mib`, `--max-record-mib` and `--max-records` set the four input limits of one run, in
  MiB (1,048,576 bytes) or records: the input's size (512 by default, at most 2,048), the data that xmat holds in total
  (256 by default, at most 512), one archive entry or row (128 by default, or the data limit when that is lower; at
  most 128, and never more than `--max-data-mib`) and the requests or rows (100,000 by default, at most 250,000). Each
  takes a whole number of ASCII digits from 1 to its maximum, at most once; any other value, or a record limit above
  the data limit, is a usage error (`cli.usage.invalid-value`, or `cli.usage.duplicate-option` for a repeated option;
  exit code 2) whose message names the option, with its range for an invalid value or both options for a record limit
  above the data limit, but never the value. A lower `--max-data-mib` alone also lowers the record limit; a
  `--max-record-mib` that was given is never lowered. `--max-records` is an upper bound, not a guaranteed capacity: a
  Fiddler archive with fewer requests can still exceed the data limit or the archive limits above. The JSON output and
  `summary.json` report the effective values in `limits`. An XMAT capture's file may be as large as `--max-input-mib`,
  and SQLite may read values as large as `--max-record-mib` plus 1 MiB. Raising the limits lets xmat read larger
  captures, but it needs more memory and time: in testing with the limits at their maximums, xmat used up to about
  2.4 GiB of memory and took up to about 28 seconds on the test machine, depending on its load. These are observations,
  not bounds. The maximums, like the 750,064-entry and 80 MiB archive ceilings above, are policy ceilings, not a
  guaranteed capacity or a bound on memory use, so still run xmat with time and memory limits. The limits do not
  change the rule budget below, so a larger capture can still stop with `analysis.rules.work-limit`, nor the fixed
  limits above.
- An XMAT capture stores each session's request and response bodies in its row as base64, which takes 4 bytes for every
  3 (a 32 MiB body takes about 42.7 MiB), so its rows count about a third more than their bodies against the record
  and data limits. The default record limit of 128 MiB holds a row with a request body of up to 32 MiB, the most the
  proxy reads, and a response body at the largest capture limit, 40 MB (see
  [Streaming and large responses](web-proxy.md#streaming-and-large-responses)), with room for its headers and other
  values. A row can be larger: a Web Request or Web Response script can give a buffered message a larger body, and
  captures from other XMAT versions or other tools can hold larger bodies. xmat refuses a row over 128 MiB, the most
  that `--max-record-mib` allows; the GUI opens it. The limits on the whole capture apply as well (512 MiB
  of file, 256 MiB of data and 100,000 rows), so xmat can refuse a capture whose rows each fit: three rows with the
  largest bodies already exceed the 256 MiB data limit. Raise these limits with the options above, up to their
  maximums, or use the GUI. Reading a capture is not the same as analyzing it: a capture that xmat reads can be
  exported, but `xmat analyze` can still stop at the rule budget below (`analysis.rules.work-limit`).
- `--process` and `--exclude-process` choose the sessions to analyze by the client process that sent them, with the
  same rules as the process filter of a capture tab in the GUI. Each takes one selector and may be given again, up to
  64 times each: an image name such as `game.exe` or `game*.exe` (`*` and `?` are wildcards, case does not matter and
  `.exe` is optional) or a process id such as `4321`. A session is analyzed when it matches a `--process` selector (or
  there is none) and no `--exclude-process` selector. Sessions without process information, such as those in captures
  recorded before XMAT stored it, in Fiddler archives without `x-ProcessInfo` and from Xbox consoles or other remote
  devices, are unknown: they never match a selector, so `--process` leaves them out and `--exclude-process` alone keeps
  them. The selectors only choose what is analyzed and reported; the input is never changed. An empty selector, one
  longer than 260 characters or with a path separator, a colon or a control character, a process id of 0 and more than
  64 selectors for one option are usage errors (`cli.usage.invalid-value`, exit code 2) whose message never repeats the
  value; the other options still take one value (`cli.usage.duplicate-option`). When the selectors leave no session,
  there is nothing to analyze (`analysis.no-data`, exit code 3), and the JSON output still reports the counts.
- `xmat export` writes the sessions that its selectors choose to a new `FILE`, through the operation that the GUI's
  exports use: an XMAT capture (`.xmatcap`, with the original rows, ids and any extra columns), a Fiddler archive
  (`.saz`), an HTTP Archive (`.har`) or an explicitly requested sanitized SAZ/HAR. The format otherwise follows `FILE`'s
  extension, and one that does not agree with it is a usage error. It reads `INPUT` with `analyze`'s reader and
  limits and never changes it, but equal limits do not mean equal codes: the reader's diagnostics keep their
  `analysis.*` codes, except that an input over a limit is `export.input.limit`, as is a Fiddler archive of devices
  whose [network shaping](web-proxy.md#network-shaping) histories together exceed its limits, and session data that
  cannot be exported is `export.input.invalid-http` (an HTTP message that a sanitized archive cannot rewrite, or start-line
  or header text that a Fiddler archive can store neither as Latin-1 nor as UTF-8, such as an unpaired surrogate) or
  `export.input.invalid-body` (a stored body or value that is not valid data), all with exit code 3. A sanitized
  archive needs a capture whose text format is known: an unmarked XMAT capture is refused before anything is written
  (`capture.text.ambiguous-export`, exit code 3); export a copy marked with `xmat mark-capture-text` instead. An
  `.xmatcap` export is marked only when its input is a marked capture or a Fiddler archive. `--process`
  and `--exclude-process` work as for `analyze`; `--host` and
  `--exclude-host` take a host or host/path pattern (as the Block and Bypass lists do, the default `--host-mode glob`)
  or, with `--host-mode exact`, the host exactly as the capture list shows it; `--status` and `--method` take exact
  values. A glob compares the host and, for a pattern with a path, the path and query as the proxy forwards them
  (canonical: `/a/../b` is `/b`). Either the captured Host or the host the proxy connects to can match, the latter in
  its network spelling: the target's host for an absolute target (`GET http://host/path`), otherwise the Host, with
  IDN names in `xn--` form and IPv4 in dotted decimal (`0177.0.0.1` also matches `127.0.0.1`). Exact mode ignores
  these spellings, and exported rows keep their captured values. Each of these is repeatable, and a session must
  match every option that was given and no exclusion; glob
  hosts, like process selectors, are limited to 64 values of 260 characters each, while exact hosts, statuses and
  methods are literal sets of any size. An empty `--status=`, `--method=` or exact `--host=` selects the sessions
  shown without one, and `--match-none` selects nothing, so the JSON shows the counts without writing a file. xmat
  never replaces a file: an existing `FILE`, or `FILE` naming the input, is a conflict (`export.output.exists`,
  `export.output.is-source`, exit code 5), and so is a destination that another program keeps locked while xmat
  publishes (`export.output.locked`). The file is staged privately, in a folder next to it that only the current
  user can open, and published whole with that access. Failure or cancellation before publication leaves no output;
  a cleanup failure after publication exits with code 7 and can still report `export.output.published` as `true`. Where
  Windows cannot restrict access to that folder (storage without Windows permissions, such as FAT drives or some network
  shares), xmat publishes nothing (`export.output.unprotected`, exit code 6). A selection with no session to write
  publishes nothing (`export.no-eligible-rows`, exit code 3), and one that cannot be written publishes nothing
  (`export.write.failed`, exit code 6).
- HAR export preserves a valid imported phase-timing tuple. Native sessions have only start and completion times, not
  HAR `send`/`wait`/`receive` phases, so the default `PreserveOrRefuse` policy fails atomically with
  `export.har.timings-unavailable`. `--allow-lossy-har-timings` is accepted only when the effective output format is
  `har` or `sanitized-har`; it writes explicit zero placeholders for unavailable standard phases, reports
  `export.har.timing-compatibility`, and keeps XMAT's elapsed total only as a qualified `_xmat` claim. Valid HAR tuples
  remain unchanged. Native response bodies are already transfer-decoded; HAR export content-decodes supported
  gzip/x-gzip, deflate and Brotli exactly once, then writes standard base64 resource content. Unsupported, malformed,
  truncated or over-limit content fails atomically with `export.har.content-unavailable`. A request body uses standard
  `postData.text` only when its stored bytes are lossless UTF-8 with compatible coding; otherwise its current bytes use
  private `_xmat.requestBody` and the run reports `export.har.request-body-private`. Derived HAR writes
  `content.mimeType: "x-unknown"` when MIME is unavailable, without adding an HTTP `Content-Type`. Semantic body
  content is reconstructed from session bytes, never source JSON escaping or a body marked omitted. Unknown
  unavailable-body reasons refuse interpretation without being echoed; sanitized status-zero output never copies a
  source MIME claim. Unavailable bodies retain a valid known HAR content-size claim, marked in
  `_xmat.availability`; unknown size is `-1`. Every XMAT-written HAR entry includes `_xmat.headerHistory`:
  `uninspectable` for an uninspectable stored state and `unknown` otherwise. Import honors only `uninspectable`; absent,
  `unknown` and `noKnownLoss` values become unknown because HAR heads are synthesized.
- HAR export writes an imported unknown protocol version as `""`. SAZ needs a parseable start line, so it writes
  synthetic HTTP/1.1, preserves an XMAT metadata marker that the version was unobserved, and reports the counted warning
  `export.saz.synthetic-http-version`. Plain and sanitized SAZ use the same marker; neither presents it as observed.
  JSON reports expose `syntheticHttpVersionSessions` and reason `sourceHarVersionUnknown`.
- A sanitized archive's sessions whose header history is unknown, such as those of a Fiddler archive from another tool
  or of a capture saved before XMAT recorded the history (see
  [Capture files](capture-files.md#sessions-with-an-unknown-header-history)), are sanitized from the data that is
  stored, and a published archive that holds any reports the warning `export.sanitization.header-provenance-unknown`
  once, on standard error too: "Header history is unknown for N exported sessions. Earlier processing may have
  discarded context needed to recognize secrets. Sanitization inspected the data available; review the archive before
  sharing." N counts the exported sessions, not those that the selectors left out or that were skipped, and so does
  `sanitization.unknownHeaderProvenanceSessions` in the JSON output. The warning doesn't change the exit code, so an
  export that otherwise succeeds exits with code 0. A run that publishes nothing never reports it, and ordinary exports
  carry header history without it: SAZ keeps the exact state, while HAR preserves `uninspectable` and writes the other
  states as `unknown`. Sanitized HAR never copies source cookies, comments, pages, `pageref`, server/connection fields
  or extension objects; only XMAT-generated availability and header-history fields and sanitizer-produced bytes are
  written.
- Exact rule evaluation has one work and live-memory budget shared across all selected devices, consoles, endpoints
  and rules, and never samples, truncates or publishes partial findings. Analysis uses safety budgets, not a fixed
  duration limit. In testing, one regular 1 Hz polling key completed at 75 minutes but exceeded the budget at
  90 minutes and two hours. Budget exhaustion fails analysis with `analysis.rules.work-limit` (CLI exit 3, no
  results published; GUI error). A pattern in a hand-edited API map or rules file that the linear-time regular
  expression engine cannot run, such as one with a backreference, falls back to the backtracking engine: one such
  match taking more than 100 ms, or such matches taking more than 5 seconds in total in a run, also fails analysis
  with `analysis.rules.work-limit`. These two limits measure time, so whether a run reaches them depends on the
  machine and its load; the installed patterns never fall back. The budget bounds rule evaluation, not xmat's total
  time or memory use, so in automation run xmat with time and memory limits.
- Neither `analyze`'s JSON output nor its published files contain captured content (hosts, URLs, headers, bodies, Xbox
  user ids, IP addresses, device names or client process names and ids) or local paths such as the input's; the only
  paths in them are artifact paths relative to `DIR`, such as `summary.json`. They hold rule names, levels and counts,
  service labels, ordinal device and console ids, the SHA-256 of the input and the validated `--process` and
  `--exclude-process` selectors. The input is never modified. An exported `FILE` holds the selected sessions
  themselves, so treat it like the capture it came from.
- Once session selection completes, JSON output adds `analysisInterpretation` (including measured zero counts when the
  selection is empty), a data-only composition of the selected stored sessions:
  fixed intervention-kind counts (including distinct `None` and `Unknown`), actual converted/skipped counts, captured
  elapsed-time sample counts and their intervention composition, and managed observation/distinct-send counts.
  `interventionExclusion` is `none`: analysis does not exclude sessions based on intervention kind.
  A measured zero is a real captured sample; missing or invalid timestamps are counted separately and never made zero.
  When a selected SAZ session has no recorded response, analysis counts it as selected but skips service-call
  conversion, just as for a native capture. Earlier versions could use a placeholder time and count an extra call,
  so totals and findings for those archives can change.
  Captured elapsed time can include local responses, configured delays and pauses and is **not server latency**.
- `xmat replay` sends requests from a capture again, like Fiddler's Reissue, and `xmat compose` sends one new request,
  like Fiddler's Composer. Both send from this PC, the way the GUI's request composer does: directly, unless `--proxy`
names an upstream proxy or `--managed-proxy` selects a running XMAT capture route, and never through the system's or
the environment's proxy settings (so, unless you select XMAT's own proxy, XMAT's capture, scripts and host lists do
not apply and the replays are not captured), without
  cookies of their own, without a client certificate unless `--client-cert` names one, without answering an
  authentication challenge unless `--windows-auth` is given, without decompressing
  responses, and with Windows' certificate validation. `replay` reads
  `INPUT` exactly as `analyze` does, with the same limit options and `analysis.input.*` errors. `--request` selects
  requests by the number the GUI shows in its `#` column: `all`, or numbers and ranges such as `1,5,9-12` (at most
  10,000 numbers). A
  number given on its own must exist (`replay.request.not-found`) and be an HTTP or HTTPS request without a protocol
  upgrade, recorded with its request body (`replay.request.unsupported`); a range or `all` skips CONNECT tunnels,
  WebSocket handshakes, replays that XMAT recorded without their request body (`X-XMAT-Request-Body-Not-Kept`) and
  other traffic with the warning `replay.request.skipped`. Unless `--request all`, a selected number that more than one
  request has is refused (`replay.request.ambiguous`), whether the requests are on one device or on several; in a
  capture of several devices, `--device` limits the selection to one of them. Each selected request is sent once per
  `--repeat` (1 by default, at most 1,000), all of them in turn before the next round, in capture order; `--parallel`
  sends up to that many at a time (1 by default, at most 16), and `--parallel` times `--max-response-mib` may not
  exceed 1,024 MiB. A run makes at most 10,000 sends (`replay.plan.too-large`), which xmat checks before it prepares
  any request, counting every selected request, including any that a range or `all` would skip; each send can
  follow up to `--follow-redirects` redirects, so with `--follow-redirects 10` a run makes at most 110,000 HTTP
  requests.
- `replay` and `compose` have no `--preview` or `--dry-run`. The GUI composer's **Review before send** is another way to
  present the same send, which asks one question about the checked request before anything is sent; the command
  line's consent flags (`--allow-unsafe-methods`, `--allow-origin-change`, `--allow-connect-to`, `--allow-proxy`,
  `--allow-client-cert`, `--allow-windows-auth`, `--allow-managed-proxy` and `--allow-raw`) are unchanged.
  `xmat save-request` and `xmat curl` send nothing, but neither is a preview of a send: neither takes a send's route,
  redirect, timeout or response-limit options, and neither shows the plan that a send of the request would check.
  Agent Access's [`xmat_preview_replay`](agent-access.md#replay-preview) checks a supplied candidate without sending it,
  as an MCP tool only: it adds no preview or dry-run flag to the command line.
- `xmat replay-routes [--instance ID]` lists, in `managedReplayRoutes`, the captures of running desktop XMAT instances
  that managed replay can send through, each with its `instanceId`, `captureId`, `runId` and `proxyUrl` (where the
  capture's proxy listens, for reference only: managed replay never connects to it); `--instance` lists only that
  desktop instance's captures. A capture is listed while its proxy runs on a writable Web Proxy device and listens on a
  loopback or wildcard address, at most 64 per instance; read-only captures, the `XMAT Replays` tab and network traces
  never are, and listing starts, configures and trusts nothing. Each start of a capture's proxy is a new run, with a
  new `runId`.
- **Managed replay** (`--managed-proxy CAPTURE_ID --allow-managed-proxy` on `replay` or `compose`) selects an
  already-running XMAT capture listed by `xmat replay-routes`. It currently supports parsed HTTP/1.1 requests to literal
  loopback-IP HTTP origins only, such as `http://127.0.0.1:8080/` or `http://[::1]:8080/` (a host name, `localhost`
  included, is refused with `replay.managed-route.scope`); `auto` uses HTTP/1.1. The CLI-to-capture connection uses an
  authenticated local pipe, and in-process replay uses a private in-memory connection. Neither connects to the
  capture's advertised TCP listener. The capture can still contact the permitted origin over TCP.

  The capture's current scripts, rules, recording and shaping apply. Supplied headers and bodies, including explicit
  credentials, are visible to that capture. Managed forwarding rejects changes to the approved origin, authority or
  method. Capture scripts remain trusted code, not sandboxed code. Stop, rebind, shutdown or lease loss cancels the
  managed route without direct or legacy-TCP fallback; this cannot undo requests already received by the origin. The
  binding authenticates the XMAT capture, not the HTTP origin: use fixtures you control.
- The desktop composer's **Running XMAT capture** picker and the Replay menu's **Reissue through capture** submenu are
  parameter editors for `request.compose` and `request.replay`; they use the same in-process route and separate consent.
  `request.managed-replay-routes` remains the standalone `xmat replay-routes` listing capability, not a GUI command.
- Managed replay does not yet cover: pausing a composed or reissued request once to edit it before it is sent
  (Fiddler's Shift+Execute and Reissue and Edit); sending or releasing
  requests through Agent Access; HTTPS; HTTP/2 and HTTP/3; CONNECT and protocol upgrades such as WebSocket; Raw mode
  (`--raw`); connect-to endpoints; client certificates; and Windows authentication. Agent Access exposes observation,
  not stream-opening, sending or release authority. `--managed-proxy` with `--proxy`, `--connect-to` or `--raw` is a
  usage error (exit code 2). With `--client-cert`, `--windows-auth` or `--http-version 2` the run is refused with
  `replay.managed-route.unsupported`, a request whose URL names the capture's own listener with
  `replay.managed-route.loop`, and a run whose route had already ended when the run was admitted with
  `replay.managed-route.invalid` (exit code 3; nothing is sent).
- A managed send is one logical send: one item of `replays`, with its `managedSendId` (32 hexadecimal digits) and its
  `redirects`. The capture records each request of the send that it admits, the first and each redirect followed, as
  a session of its own, a hop, numbered from 0, that names the send; a send that follows two redirects is one item of
  `replays` and three sessions of the capture. When the capture refuses a hop, the send fails without a response, with
  `replay.managed-route.refused` and `managedRefusal`: `unsupported` (CONNECT, an upgrade or a version other than
  HTTP/1.1), `scope` (a target that is not an HTTP origin named by a loopback IP address), `changed` (a script or rule
  changed the method, the origin or the `Host` that the replay approved, or left the request without one `Host`),
  `loop` (the target is the capture's own listener) or `rejected` (the capture could not read the request, which was
  malformed or over a limit). A request refused before the capture's scripts run gets no session. A later refusal
  completes the hop's session with XMAT's own `403 Managed Replay Refused`, or `508 Loop Detected` for `loop`. The
  replay learns of a refusal from the capture, never from a status code, so a `403` that the origin or an
  AutoResponder rule sends is reported as a response like any other.
- A GUI logical row keeps its selected destination/run, `managedSendId` and refusal only for the current application
  session. Physical capture-hop IDs survive native and SAZ saves, but reopening a saved Replays row does not restore its
  logical destination/link. XMAT never reconstructs that correlation from names, URLs or timestamps and does not claim
  deduplicated combined counts after reopening.
- A managed send fails with `replay.managed-route.closed` once its capture stops, restarts or rebinds its proxy, the
  desktop XMAT exits or the CLI loses its route, and with `replay.managed-route.busy` when the capture, or the desktop
  XMAT for all of its captures, still carries 16 managed connections, counting those of every run, a second after it
  first refused the hop's connection as busy. The hop asks again for its connection during that second, which never
  sends anything twice, and the send's timeout or cancellation still ends it sooner. A managed send never falls back
  to another route. If managed-route invalidation cancels a run, its run-level diagnostic is
  `replay.managed-route.closed`. The CLI exits 130 and publishes no replay result files. Caller cancellation remains
  `replay.cancelled`. Neither outcome rolls back requests already received by the origin or capture observations
  already recorded. The capture's archive export, sanitized or not, flags each hop's session
  `x-xmat-managed-replay` (`send:ID;hop:N`), and Agent Access reports it as `managedSendId` and `managedHop` (see
  [Agent Access](agent-access.md#investigation-and-sql)). No output, archive or log holds the route's token.
- `xmat replay-routes` and a run with `--managed-proxy` that cannot acquire its route exit with code 4, publishing
  nothing: `replay.route-broker-unavailable` (no desktop XMAT, or its window, answered in time),
  `replay.route-broker-disconnected` (it closed the connection), `replay.route-broker-incompatible` (it is another
  release of XMAT), `replay.route-broker-identity-invalid` (the pipe's server is not the desktop XMAT that registered
  it), `replay.route-broker-invalid-request` and `replay.route-broker-invalid-response` (a malformed request or answer),
  `replay.route-broker-failed` (the desktop XMAT could not answer), `replay.managed-route-not-found` (no running capture
  has that id, or its proxy restarted while xmat acquired the route), `replay.managed-route-ambiguous` (two desktop
  instances list that capture) and `replay.route-discovery-failed` (any other failure). Once a run holds its route, a
  send whose connection the desktop XMAT cannot open fails with the same `replay.route-broker-*` code as one item of
  `replays` instead (normally exit code 12, with the results published); a cancellation of the whole run remains a
  cancellation.
- **Generic `--proxy URL --allow-proxy` is different.** It connects to a network proxy over TCP and provides no XMAT
  capture/run binding. Pointing it at XMAT does not turn it into managed replay. It still does not fall back to direct
  on failure. For HTTPS, an intercepting proxy controls the subsequent origin connection; XMAT's live proxy currently
  accepts origin certificates without validation. Direct replay's TLS assurances therefore do not apply end-to-end
  through that interception.
- xmat checks each HTTPS server's certificate as Windows does, with two limits that every send of `replay` and
  `compose` shares, Raw mode's included. Revocation is not checked (`NoCheck`), so a revoked certificate can pass when
  the rest of its validation succeeds. And no certificate is downloaded: validation never fetches an issuer certificate
  from a URL in the server's certificate and fetches no revocation data, so a server must send every intermediate
  certificate that this PC does not already have in its certificate stores or cache. Windows' automatic root update
  may still ask Windows Update about an unknown root.
- Edits apply to every selected request before anything is sent: `--method`; `--header "NAME: VALUE"`, which replaces
  every header of that name or adds it (repeat it for more headers; the value must be printable ASCII or tabs, and
  `Host`, `Content-Length` and connection headers cannot be set); `--remove-header`; `--body-file`, whose bytes
  replace the body (at most 64 MiB, read before anything else happens); `--unconditional`, which removes `If-Match`,
  `If-None-Match`, `If-Modified-Since`, `If-Unmodified-Since` and `If-Range` so the server cannot answer 304 or 412;
  `--url`, which replaces the whole URL of a single selected request (`replay.edit.url-needs-one-request` otherwise);
  and `--origin`, which sends every selected request to another scheme, host and port with its path and query, for
  example to replay captured traffic against a local test server.
- `--form NAME=VALUE`, `--form NAME=@FILE` and `--form-string NAME=VALUE`, each repeatable and kept in command-line
  order, make the body a `multipart/form-data` form in place of `--body-file` or `--empty-body`, for `replay`,
  `compose`, `save-request`, `curl` and `code`. `--form NAME=@FILE` sends that file's bytes, read once when the run
  starts, under the file's own name, never its folder; `--form-string` is always text, so a value that starts with `@`
  is sent as it is. Nothing else is ever read as a file: a captured or typed `@` is just text, and so is
  `<@INCLUDE ...@>` everywhere but in a `--body-file` that `--expand-includes` expands (see below).
  `--form-type N=TYPE` gives the N-th part, counting `--form` and `--form-string` together, a media type such as
  `text/plain; charset=utf-8`. Text is always sent as UTF-8, so a `charset` must say so; a file part without a type is
  `application/octet-stream`. A NAME is 1 to 256 printable ASCII characters (on the command line it cannot hold `=`).
  A file name's bytes that are not ASCII, and any `%` in it, are sent percent-encoded (RFC 7578, never `filename*`),
  which a server may or may not decode.
- A form has at most 128 parts and at most 64 MiB in all, its framing included. xmat measures it before it reads any
  file, refuses a file that cannot fit before reading it (`replay.multipart.too-large`), and refuses a missing or
  unreadable file or a value that is not valid Unicode (`replay.multipart.file-not-found`, `.file-unreadable`,
  `.invalid-text`), all before it creates anything (exit code 3); `curl` and `code` check `--include-sensitive` before
  they read any of them. The form's random boundary appears nowhere in its parts (`replay.multipart.boundary-collision`
  after five tries). Its `Content-Type: multipart/form-data; boundary=...` replaces every `Content-Type` header, so
  `--header Content-Type` and `--remove-header Content-Type` cannot be used with a form, and the method is never
  changed. xmat sends and writes nothing (exit code 3) when a request's `Connection` header nominates `Content-Type`,
  which sending would drop with the boundary (`replay.multipart.content-type-dropped`; `--remove-header Connection`
  removes the nomination), or when a request file left out the header block that the form's `Content-Type` needs
  until `--clear-headers` supplies it (`replay.multipart.headers-omitted`). A form completes a body that a request
  file left out, as `--body-file` does. A captured `Content-Encoding` is kept as it is: the form is not encoded with it.
- `--expand-includes` makes the `--body-file` a template, as Fiddler's composer writes one, for `replay`, `compose`,
  `save-request`, `curl` and `code`: each `<@INCLUDE *PATH*@>` token is replaced by the bytes of the file at `PATH`,
  and each `<@INCLUDE base64 *PATH*@>` token by their Base64; every other byte is sent as it is. Without
  `--expand-includes`, a token is text like any other, also in a `--body-file`, and no file is read for it.
  - Only the files that `--allow-include FILE` names are read: `--expand-includes` needs `--body-file` and at least one
    `--allow-include`, which repeats, once for each file, at most 16 times; `--allow-include` needs
    `--expand-includes`. A token matches its `--allow-include` in any case, and the file is opened by the
    `--allow-include` spelling, never the token's. `save-request` takes `--expand-includes` only with
    `--include-sensitive`, since a template keeps no body, and `compose --raw` takes neither option. These, and an
    `--allow-include` that no token could name or that names a file again, are usage errors (exit code 2).
  - A token is exactly `<@INCLUDE *PATH*@>` or `<@INCLUDE base64 *PATH*@>`, with that case and spacing, and every
    `<@INCLUDE` of the template, in any case, must start one. `PATH` is the full path of a local file: `X:\` and then
    folder and file names, each separated by one backslash, at most 260 characters, its folder at most 240 and its file
    name at most 160. No name is empty, `.` or `..`, ends with a dot or a space, holds a control character, C0 or C1,
    or any of `"*/:<>?\|`, or is a reserved device name such as `CON` or `nul.txt`, and a shared, device or relative
    path is never one. A template is UTF-8 text of at most 64 MiB, as every `--body-file` is, with at most 128 tokens
    that name at most 16 files.
  - xmat reads the `--body-file` first, as it always does, then checks the whole template before it reads any included
    file: text that is not UTF-8 (`replay.include.invalid-text`), an `<@INCLUDE` that is not a whole token
    (`replay.include.malformed`), no token (`replay.include.no-tokens`), too many tokens or files
    (`replay.include.too-many`), or a token whose file no `--allow-include` allows (`replay.include.unauthorized`).
    Then it reads each file once, in the order in which the template first names them, only as a regular file on a
    local NTFS or ReFS drive, reached without a junction, symbolic link or other reparse point anywhere on its path, by
    the full names of its folders and itself rather than a short 8.3 alias such as `PROGRA~1`, and while nothing else
    can write it: `replay.include.not-found`, `replay.include.unsupported-file` or `replay.include.unreadable`
    otherwise. The resolved body is at most 64 MiB, with each use of a file counted, a base64 use as 4 bytes for every 3
    or part of 3: a file that cannot fit is refused before it is read (`replay.include.too-large`). Each refusal is
    exit code 3, before anything is sent, reserved or created, and its message names no path, token or content. `curl`
    and `code` check `--include-sensitive` before they read anything.
  - A file's bytes are data: a token in them is not resolved. Every request of the run, every number of a sequence and
    every repeat sends, saves or exports exactly the resolved bytes, and nothing reads the files again. The JSON
    output's `options` says whether `--expand-includes` was given (`expandIncludes`) and how many files
    `--allow-include` allowed (`allowIncludes`), never which.
- Every selected request is checked before the first one is sent, and nothing is sent when one fails a check (exit
  code 3). A request that is not valid after the edits, for example one with a header value that is not ASCII, which
  the HTTP stack cannot send, fails with `replay.request.invalid`. Unless you allow it, xmat
  refuses to send a method other than GET, HEAD and OPTIONS, which can change data on the server
  (`replay.policy.unsafe-method`; `--allow-unsafe-methods` allows it), or captured headers, such as credentials, to
  another origin than the one they were captured or saved for (`replay.policy.origin-change`; `--allow-origin-change`
  allows the origins that `--url` or `--origin` name: `replay` takes it, `compose` only with `--request-file`, and
  `save-request`, `curl` and `code` only with `--include-sensitive`). Redirects are returned, not followed,
  unless `--follow-redirects N` follows up to `N` of them (0 by default, at most 10), and only within the origin that
  was sent to: a 303 continues as GET (a HEAD stays a HEAD) and a 301 or 302 to a POST continues as GET, both without
  the body, as browsers do, while a 307 or 308 keeps the method and the body. A redirect to another origin is never
  followed, whatever the options, so a server never decides where the headers and body of a request go next; nor is
  a redirect from HTTPS to HTTP, to anything other than HTTP and HTTPS, to a URL with credentials, or without exactly
  one usable `Location`. With `--follow-redirects 0`, a redirect is the result as it is, without a code; otherwise a
  redirect that is not followed is the result, with the code `replay.redirect.origin-change`,
  `replay.redirect.insecure`, `replay.redirect.unsupported`, `replay.redirect.limit` or
  `replay.destination.scoped-ipv6`. A scoped redirect is not followed, so that redirect is the result with the scoped
  code.
- An initial HTTP or HTTPS destination whose IPv6 address has a zone identifier is refused as
  `replay.destination.scoped-ipv6` (exit code 3):
  `IPv6 zone identifiers are not supported for sending requests or exporting cURL commands.` This applies to capture
  and request-file destinations, typed URLs, sequences, `--url` and `--origin`, including numeric, named or unknown
  zones, `%25` spellings and explicit zone zero. xmat checks every initial destination before output reservation,
  client-certificate lookup or sender creation; one replayable scoped destination refuses the whole eligible plan,
  while a selected row that replay already skips for another reason remains skipped. A typed numeric zone or interface
  alias that an earlier version could send is therefore no longer sent. Percent escapes in paths and queries are
  unaffected. A request-file omission is reported before the scoped-destination refusal, for both sending and cURL
  export.
- A captured request goes to its target when the target is an absolute HTTP or HTTPS URL, and otherwise to its captured
  scheme, host and port, with the target as its path; a target that only looks like such a URL, such as
  `http://b.test\x`, also goes to its captured host and port. xmat reads only a captured request's destination, within a
  limit: at most 8,192 characters (UTF-16 code units) of its target, from the first character, leading whitespace
  included, through the one that ends the host and port, and, when the target is not such a URL, at most 8,192 each of
  the captured scheme, host and port. A destination that is malformed or exceeds the limit makes the request malformed
  (`replay.request.malformed`, exit code 3), even with `--url` or `--origin`, before output reservation; it never falls
  back to the captured host and port. One such replayable request refuses the whole plan, before any scoped destination
  does, while a request that replay skips for another reason is still skipped. The limit is for captured requests only:
  it does not apply to the rest of their URLs, or to `--url`, `--origin`, `--target`, `--proxy` or `--connect-to` values
  or a request file's URL.
- A URL's host must have the ASCII form that xmat connects to and sends: an IP address, a host name in ASCII, or an
  international host name that xmat can convert to ASCII, which it sends in its IDNA (punycode) form. xmat converts a
  name as .NET's URL parser does, which does not convert every name that IDNA allows. An international name that xmat
  cannot convert, such as one with a label longer than 63 characters once converted, one with a character that IDNA does
  not allow, or one with a label of 30 Chinese characters, which IDNA does allow, is not a URL that xmat takes, wherever
  it comes from, and nothing is sent or saved: `--url` and `--origin` refuse it as any other invalid value
  (`cli.usage.invalid-value`, exit code 2), a request file as `replay.request-file.invalid`, and a captured request as
  `replay.request.invalid` (exit code 3). This is xmat's requirement for a request's host, not a statement about DNS or
  IDNA: xmat does not check a host name in ASCII against DNS's rules, and an international name that it refuses may
  still have an IDNA form.
- Wherever xmat compares origins (a redirect, a changed origin, the requests of a `--connect-to` run), two URLs are of
  one origin when their schemes and ports are the same and so are their hosts, compared both as written, ignoring case,
  and in their canonical ASCII (IDN) form. So `ασ.example` and `ας.example`, which differ only in a Greek final sigma,
  are two origins, as DNS has them, and so are an IPv6 address with two zones, or with one zone written two ways, such
  as `[fe80::1%25A]` and `[fe80::1%25a]`: a zone is data, compared exactly as written, whatever its characters, so a
  request file's scoped URL is its own origin. A host name that has no canonical form is of no origin, so a redirect to
  it is not followed; a request's own URL with such a host is refused before any origin is compared, as above.
- A request that carries one of Fiddler's control headers, `Fiddler-Host`, `X-OverrideHost`,
  `X-IgnoreCertCNMismatch` or `X-OverrideGateway`, is refused (`replay.request.control-header`): xmat never acts on
  a captured header, so a capture never chooses where its requests go or which certificate is accepted. Remove the
  header (`--remove-header`) to replay the request.
- `--http-version` chooses the HTTP version: `auto` (the default) sends HTTP/2 to an HTTPS server that offers it and
  HTTP/1.1 otherwise, as before; `1.1` and `2` ask for exactly that version, and a request that cannot be sent with it
  fails (`replay.send.failed`) rather than go out with another. `2` needs HTTPS URLs (`replay.http-version.https-required`).
  Unless `--windows-auth` is given, xmat never answers an authentication challenge, such as NTLM or Negotiate, with
  your Windows credentials: the challenge is the result.
- `--connect-to IP:PORT` connects to that endpoint instead of the address of the URL's host, as Fiddler's
  `Fiddler-Host` does, for example to send a request for a production host name to a test server. The endpoint is a
  numeric address and a port (`IPv4:PORT` or `[IPv6]:PORT`, without a zone; the port is 1 to 65535); a host name, a
  URL or another form is a usage error (exit code 2). The URL, the `Host` header, the TLS server name and the
  certificate check stay those of the URL, so the endpoint must present a certificate that is valid for the URL's
  host, and xmat never accepts another. It needs HTTPS URLs (`replay.connect-to.https-required`) that share one origin
  (`replay.connect-to.origin-count`), refuses unspecified, multicast and broadcast addresses
  (`replay.connect-to.target-denied`), and sends nothing without `--allow-connect-to` (`replay.policy.connect-to`),
  whatever the address: the requests, with their headers and body, go to that endpoint. Redirects within the origin
  go there too. When the endpoint cannot be reached, the send fails (`replay.send.failed`); xmat never falls back to
  the URL's host, a proxy or a name lookup.
- `--proxy URL` sends every request through that upstream HTTP proxy, as Fiddler's gateway does: an `http://` request
  goes to the proxy whole, and an `https://` one through a `CONNECT` tunnel, with TLS to the server inside it. `URL` is
  `http://HOST` or `http://HOST:PORT`, with or without a final `/`: `HOST` is an ASCII host name (an international one
  in its `xn--` form) or an IP address, an IPv6 one in brackets without a zone, and `PORT` is 1 to 65535, 80 by
  default. For the proxy only, anything else is a usage error that never repeats the value (exit code 2): a user name
  or password, a path, query or fragment, another scheme (HTTPS and SOCKS proxies included), a host name that ends
  with a dot or whose last label is a number, or an address in another form, such as `127.1` or `0x7f.0.0.1`. Every
  request of the run goes through the proxy, a loopback URL included, and so does every redirect that is followed;
  `--proxy` cannot be used with `--connect-to` (`replay.proxy.connect-to`). The proxy is a trusted recipient of the
  whole request: it receives the whole of every `http://` request, its `Authorization`, `Cookie` and other headers and
  its body included. For HTTPS, the unencrypted CONNECT request exposes the destination host and port and, when
  supplied, User-Agent information that may identify the application/title, SDK or device. If the proxy intercepts
  HTTPS with a certificate this PC trusts, it also receives the whole request and it—not XMAT—decides whether the
  server is genuine. XMAT's own proxy does not check servers' certificates. xmat checks the server's certificate as it
  does without a proxy, so a proxy that intercepts HTTPS with a certificate that this PC does not trust fails the send.
  Use only a proxy that you trust with the requests' credentials: xmat sends nothing without `--allow-proxy`
  (`replay.policy.proxy`). An HTTP 407 on a send through the proxy, whether it answers the request, the `CONNECT` of
  its tunnel or comes inside the tunnel, fails the send without a response or status, with
  `replay.proxy.auth-required`, which means: HTTP 407 (Proxy Authentication Required) was received. XMAT does not
  authenticate to proxies and did not retry the request. A proxy that answers the `CONNECT` of an `https://` request
  with a status other than 200 or 407 fails the send with `replay.proxy.tunnel-failed`, and one that cannot be reached
  fails it with `replay.proxy.unreachable`; xmat never falls back to sending directly.
- `--client-cert THUMBPRINT` offers a certificate from your Personal certificate store (`Cert:\CurrentUser\My`) to a
  server that asks for a client certificate, as Fiddler can. `THUMBPRINT` is the certificate's SHA-1 thumbprint, 40
  hexadecimal digits without spaces. A client certificate identifies you to the server that receives it, so xmat sends
  nothing unless `--allow-client-cert ORIGIN` names the run's one origin (`replay.policy.client-cert`). `ORIGIN` is
  `https://HOST` or `https://HOST:PORT` (443 by default), with or without a final `/`. `HOST` is a host name (an
  international one in either form) whose last label, once in ASCII, is not a number, an IPv4 address written as four
  decimal numbers, or an IPv6 address in brackets without a zone. For both options anything else is a usage error that
  never repeats the value (exit code 2). Two origins are the same when their hosts, in ASCII, and their ports are; a
  host that ends with a dot is another origin. The run's URLs must be HTTPS (`replay.client-cert.https-required`), each
  with an origin that a certificate can be allowed for (`replay.client-cert.origin-invalid`, for example an IPv6
  address with a zone, or a host name whose last label is a number once in ASCII, such as `127。1`), and share that one
  origin (`replay.client-cert.origin-count`). `--client-cert` cannot be used with `--proxy` (`replay.client-cert.proxy`);
  with `--connect-to` the endpoint must still prove that it is the URL's host.
- Only after every check and permission passed does xmat open the store, read-only, and look for the certificate, valid
  or not. It refuses one when:
  - the store cannot be read (`replay.client-cert.store-unavailable`), or no certificate, or more than one, has that
    thumbprint (`replay.client-cert.not-found`, `.ambiguous`);
  - its properties cannot be read (`.metadata-unavailable`);
  - it is a certificate authority's (`.ca`);
  - it is not allowed for client authentication (`.not-client-auth`) or digital signatures (`.key-usage`);
  - its key is not RSA or ECDSA (`.unsupported-key`, which includes a key for RSA-PSS only), or this PC has no private
    key recorded for it (`.no-private-key`).

  xmat itself never asks for a PIN, a smart card or consent. Before it sends anything, it uses the key once, silently,
  to sign a fixed value; a key that cannot be used that way, such as one that needs a PIN or a smart card, is refused
  (`replay.client-cert.key-unavailable`). During the TLS handshake xmat asks Windows to use the key silently as well,
  which has not been verified for every key storage provider, such as smart cards: one could still ask then. An ECDSA
  key in a CryptoAPI provider and a key in a CryptoAPI provider that cannot sign SHA-256 hashes, such as the older
  "Microsoft Enhanced Cryptographic Provider", are refused as `key-unavailable` too. xmat never changes the store or the
  certificate. Each of these refusals is exit code 3, and nothing is sent.
- The certificate is sent only to a server that asks for one, and only after that server showed a certificate that
  this PC accepts for the allowed origin: the same check that xmat makes on every HTTPS server, made before the
  certificate leaves. A server whose certificate is untrusted or names another host never receives it. TLS sessions are
  never resumed, so every connection checks the server again. A server that does not ask for a certificate receives
  none, and the send goes on without it. A redirect is followed only within that one origin. An expired certificate is
  offered as it is: the server decides.
- `--windows-auth` answers the server's `Negotiate` and `NTLM` challenges with the Windows credentials that xmat runs
  with, as Fiddler's Composer can. Windows authentication: XMAT answers the origin's challenge with the Windows
  credentials that it runs with, which may be a service or machine account's; Negotiate may fall back to NTLM, which a
  recipient can relay or attack offline; a DNS attacker can steer the Kerberos service name through CNAMEs, while HTTPS
  still proves the host. So xmat sends nothing unless `--allow-windows-auth ORIGIN` names the run's one origin
  (`replay.policy.windows-auth`). `ORIGIN` is written as for `--allow-client-cert`, and anything else is a usage error
  that never repeats the value (exit code 2). Before anything is sent, a run with `--windows-auth` is also refused when
  it uses `--proxy` (`replay.windows-auth.proxy`) or `--connect-to` (`replay.windows-auth.connect-to`); when its URLs
  are not HTTPS (`replay.windows-auth.https-required`), not each of an origin that it can be allowed for
  (`replay.windows-auth.origin-invalid`) or not of one origin (`replay.windows-auth.origin-count`); with
  `--http-version 2` (`replay.windows-auth.http2`); or when a request has an `Authorization` header of its own, even an
  empty one or one that its `Connection` header names (`replay.windows-auth.authorization-header`). With
  `--client-cert` too, the run needs both permissions, each for its one origin, and the certificate's checks come
  first.
- With `--windows-auth`, xmat answers only the allowed origin's `Negotiate` and `NTLM` challenges: a `Basic`, `Digest`
  or any other challenge, and a 407's `Proxy-Authenticate`, are the result. It never sends credentials before the
  server asks, asks for exactly HTTP/1.1 (`auto` becomes `1.1`, and the output says so), follows a redirect only within
  the allowed origin, and sends on connections of the run's own, closed when the run ends, so no other request uses a
  connection that it authenticated. The `Authorization` header that Windows authentication adds while a request is
  sent is removed from it after each hop, so `request.http` and `replays.saz` show the request as xmat built it, without
  that header. In each response, `WWW-Authenticate` and `Proxy-Authenticate` keep only the scheme names of their
  `Negotiate`, `NTLM` and `Kerberos` challenges, without their tokens; other challenges stay as received, and a value
  that is not a well-formed challenge list is left out.
- Each request waits for its response up to `--timeout` seconds (30 by default, at most 600) and keeps a body of up to
  `--max-response-mib` (16 by default, at most 512). HEAD, 1xx, 204 and 304 responses have no body, whatever their
  `Content-Length` says. A request without a complete response is a result too: its
  `outcome` is `failed` (`replay.send.failed`), `timedOut` (`replay.response.timeout`) or `tooLarge`
  (`replay.response.too-large`, which keeps the status and headers but not the body). Once every request was sent,
  xmat publishes `DIR` with `summary.json` (schema `xmat-replay/1`) and, for each send, `replays/NNNNN/request.http`
  (the request as xmat built it) and `replays/NNNNN/response.http` (the response, with the chunked framing removed)
  whatever the responses were. Unlike the output of `analyze`, these files hold captured content, including
  credentials and cookies from the capture: `DIR` is private to your account as for `analyze`, so keep it that way.
  The exit code is 12 when a request got no complete response; otherwise, with `--verify`, it is 11 when a response
  differs from the response captured for its request in its status code or body. Bodies are compared without their
  chunked framing and gzip, deflate or Brotli content coding, each decoded up to 64 MiB (or `--max-response-mib` if
  that is smaller); a body that does not decode within that size is compared as received. Headers are not compared,
  since dates, request ids and cookies differ on every response. A request is not verified when no response was
  captured for it (its captured status is not a number) or when the GUI recorded its captured response without its
  body (`X-XMAT-Response-Body-Not-Kept` on an empty body; the header on a body that was kept changes nothing): its
  `verify` is null, its `verification` says why (`capturedResponseMissing` or `capturedBodyNotKept`), and the run warns
  `replay.verify.skipped`. The JSON output and `summary.json` hold only request
  numbers, ordinal device ids, outcomes, status codes, durations, sizes, codes and the options that are numbers or
  switches, never URLs, methods, headers, bodies or the `--body-file` path. Cancelling a run publishes nothing, but
  requests already sent stay sent.
- `--verify-diff` verifies as `--verify` does (the verdicts and exit codes are the same) and also writes, for each
  verified send, `replays/NNNNN/diff.json`: how the replayed response differs from the captured one. It holds both
  status codes; for each side how its body was compared (`basis`: `plain`, `decoded`, or the stored bytes when the
  coding is not decoded, `unsupportedCoding`, `malformedCoding` or `decodedLimit`; `framing`; and `end`, whether
  decoded content is proven to be all of it, `complete`, `incomplete`, `unproven` or `notApplicable`); and the body
  differences as text (hunks of lines with three lines of context, each line with its break), as JSON values (each
  changed, added or removed value with its path and both values as written, numbers exactly; or why there is no JSON
  view), or as bytes (the lengths and the differing ranges, with excerpts of up to 16 bytes). A detail is `complete`,
  `limited` (its `limitations` say why: a side examined only in part, an end not proven, or a limit reached) or
  `unavailable` (no body differences, for example when they would not fit). Each side is examined up to 4 MiB, a
  detail shows at most 64 Ki characters, 256 JSON changes or byte ranges and 128 text hunks, and a `diff.json` is at
  most 256 KiB. JSON values are compared only when both sides are whole UTF-8 documents without a member name that
  appears twice in one object; text that is equal except for its charset or byte order mark, and JSON whose values
  are equal except for whitespace, member order or escapes, say so. `diff.json` holds captured content, as the
  request and response files do, and is published privately with them. Only `replay` takes `--verify-diff`.
- `--save-saz` (`replay` and `compose`) also publishes `replays.saz`, a Fiddler archive with each send as a session,
  which the GUI's import, `xmat analyze` and `xmat replay` read. It is a transcript of what xmat sent and got, not a
  capture of the wire. A request names its final URL in full, in ASCII (an international host name in its IDN form,
  an IPv6 address without its zone), with the `Host` that was sent, the headers of `request.http`, one line each, and
  its body. A `compose --raw` send is saved normalized instead: its
  target in that absolute form, `Host` written as that URL's authority whatever `Host` the request had, its other
  fields without the spaces around their values, and a chunked body decoded, with `Content-Length` in place of its
  `Transfer-Encoding`; only its `request.http` holds its exact bytes. A response has the head and body of
  `response.http`. A
  response larger than `--max-response-mib` keeps its head, followed by `X-XMAT-Response-Body-Not-Kept` with the size
  that the response declared (unverified) or `unknown`, and no body, so a replay of the archive does not verify it. A
  request without a complete response has no response. A session's number is its send's id, and sessions come in the
  order the sends completed, which `--parallel` can change. Session flags name the send: `x-xmat-replay-id`,
  `x-xmat-replay-of` (the request number), `x-xmat-replay-device`, `x-xmat-replay-sequence`, `x-xmat-replay-outcome`
  (`completed`, `failed`, `timed-out` or `too-large`), `x-xmat-replay-code`, `x-xmat-replay-redirects`, for a send
  that was not direct, `x-xmat-replay-transport` (`connect-to`, `managed` or `proxy`, never the endpoint, the proxy or
  the capture), for a managed send, `x-xmat-replay-managed-send` (its `managedSendId`, which its capture's sessions
  flag as `x-xmat-managed-replay`) and, when the capture refused its last hop, `x-xmat-replay-managed-refusal` (its
  `managedRefusal`), for a send that could offer a client certificate, `x-xmat-replay-client-certificate-configured`
  (`true`; never the certificate, nor whether the server received it) and, for a send that could answer with Windows
  authentication, `x-xmat-replay-windows-auth-configured` (`true`; never whether the server asked or authentication
  succeeded). The archive
  is completed only when the run publishes `DIR`; a run that publishes nothing removes it with the staging folder. It
  holds captured content, as the request and response files do, and is published privately with them. xmat reads it
  back only within its input limits (`--max-input-mib`, `--max-record-mib` and the others below), refusing a larger
  one (`analysis.input.limit`).
- A capture that the GUI saved can include its replays as a device named `XMAT Replays`: `xmat analyze` reports it
  like any other device, and `xmat replay` can select its requests. Their numbers can repeat those of another device,
  so a selected number may need `--device` (`replay.request.ambiguous`).
- An XMAT capture without XMAT's text-format marker, as earlier versions saved them, holds text that an older XMAT may
  have changed: adjacent double quotation marks may be original data or may have been added when it was stored (see
  [Capture text markers](capture-files.md#capture-text-markers-and-marked-copies)). `replay`, `save-request`, `curl`
  and `code` use such a capture's text only as stored, and only with `--accept-stored-text`, which covers this run's
  `INPUT` alone. Without it, they refuse before they select or prepare any request (`replay.capture-text.ambiguous`
  for `replay`, `capture.text.ambiguous-export` for `save-request`, `curl` and `code`, exit code 3), send and publish
  nothing, and reserve no output; or make a marked copy with `xmat mark-capture-text` and use that. With it, the run
  warns `capture.text.ambiguous`. `--url` and the other edits change the selected request, not where its text came
  from, so an unmarked `INPUT` needs the flag with them too. The flag changes nothing for a marked capture, a Fiddler
  archive, a `--request-file` or a `--url` request; `compose`, which reads no capture, does not take it (exit code
  2).
- `xmat compose --sequence START-END` sends one request per number, like Fiddler's sequential requests: every `#`
  in `--url` is replaced by each number from `START` to `END` in turn, so `--url "https://localhost:5001/item/#?page=#"
  --sequence 08-11` sends `/item/08?page=08` up to `/item/11?page=11`. A `START` with a leading zero pads every number
  to its width; wider numbers are never cut. `START` and `END` have 1 to 15 digits, `START` is at most `END`, and a
  sequence has at most 10,000 numbers (exit code 2 otherwise). The numbers change only the path and query: a `#` in
  the scheme, host or port is refused (exit code 2), and every number must keep the URL's scheme, host and port
  (`replay.sequence.invalid`). Write `%23` for a `#` that the URL should keep. The numbers times `--repeat` count
  toward the 10,000 sends of a run (`replay.plan.too-large`, exit code 3), which xmat checks before it builds any
  request, and so does the length of the URLs that the sequence makes: together they may not exceed 16,777,216
  characters, for example 10,000 URLs of up to about 1,600 characters. The requests are planned in ascending order,
  round after round; with `--parallel` they can reach the server in another order. Each send's `sequence` in the
  JSON output is its number.
- `xmat save-request` saves requests as request files (`xmat-request/1`) and sends nothing: the requests that
  `INPUT --request SPEC` selects, the request of a `--request-file`, or a new request with `--url`, after the same edits
  as `replay`. It publishes `DIR/summary.json` (schema `xmat-save-request/1`) and `DIR/requests/NNNNN.json`, one file
  per request, at most 10,000 of them (`replay.plan.too-large`, exit code 3, checked before any request is built).
  A scoped IPv6 URL is retained exactly as data, including its zone spelling; saving or loading the file never grants
  permission to send it, and a later replay is still refused.
- A request file is a template by default. It keeps the HTTP version, the method when it is `GET`, `HEAD`, `OPTIONS`,
  `POST`, `PUT`, `PATCH`, `DELETE` or `TRACE`, and an empty header block or body only when there is none. It leaves out
  the URL, every header name and value, any other method and the body, and its `omitted` member lists what it left out.
  `--include-sensitive` saves everything instead, captured credentials and cookies included: such a file is as private
  as the capture. A request whose origin an edit changed is then saved only with `--allow-origin-change`
  (`replay.policy.origin-change`, exit code 3), since its file's URL becomes the origin that a later change needs consent
  for. The JSON output and `summary.json` give, for each file, its profile, what it leaves out, and how many header and
  query parameter names the sanitized export would treat as secret: never a name or a value. A body is never inspected,
  only counted (`bodyBytesNotInspected`).
- `xmat compose --request-file FILE` sends a request file's request. A request file is data: it never grants consent
  and carries no transport option but its HTTP version, which `--http-version` overrides. xmat reads it as untrusted: at
  most 96 MiB, a body of at most 64 MiB, at most 256 headers of at most 256 KiB together, and nothing but the members of
  `xmat-request/1` (`replay.request-file.invalid`, `.unsupported`, `.not-found`, `.too-large` or `.unreadable`, exit code
  3). With a file, `--url`, `--method`, `--header`, `--remove-header` and `--body-file` edit its request, and these
  supply what the file left out: `--url` the URL, `--method` the method, `--clear-headers` an empty header block, which
  `--header` and `--remove-header` then edit, and `--body-file` or `--empty-body` the body. Adding a header never
  supplies a header block that the file left out. A request that still leaves anything out is never sent
  (`replay.request.incomplete`, exit code 3). The file's URL is the request's origin: changing it needs
  `--allow-origin-change`, which compose takes only with `--request-file`. The JSON output's `input` gives only the
  file's kind (`request-file`) and SHA-256.
- `xmat compose --raw FILE --target ORIGIN --allow-raw` sends the request in `FILE` as its exact bytes (Raw mode, like
  the Raw tab of Fiddler's Composer but constrained): one HTTP/1.1 request to one HTTP or HTTPS origin, on a connection
  of its own, without the normalization that every other send gets. `--target` is that origin, `http://HOST` or
  `https://HOST` with an optional `:PORT`; a path, query, fragment or user information is a usage error. `--raw` itself
  selects HTTP/1.1.
  - The file is the whole request. Its size is checked first, at most 64 KiB + 65 MiB (`replay.raw.input-too-large`);
    it is read once, never past that size, and only those bytes are used; it cannot be read: `replay.raw.file-unreadable`.
    Its path never reaches the output, and the JSON output's `input` gives only its kind (`raw-file`) and SHA-256.
  - xmat checks the request before anything is resolved, connected or sent, and refuses it with exit code 3 and one of
    these codes; for a fault in the head, standard error names its line number:
    - `replay.raw.input-too-large`: a head over 64 KiB, a request line over 16 KiB, more than 256 field lines, a
      method over 64 characters, a body over 64 MiB, more than 1 MiB of chunk framing, or a chunk line over 8 KiB;
    - `replay.raw.invalid`: anything but ASCII with CRLF line ends, a folded line, a line before the request line,
      other than single spaces in the request line, or a field that is not `NAME: VALUE`;
    - `replay.raw.method`: a method that is not a token of 1 to 64 characters, `CONNECT`, or a standard method written
      in another case (`get`);
    - `replay.raw.target`: anything but a path (origin-form), or an absolute URL followed by a path whose scheme and
      authority are the target origin's, written as xmat writes them: the scheme and the host in lower case (an
      international name in its `xn--` form, an IPv6 address in brackets) and the port, which may be left out only
      when it is the scheme's default; a fragment, user information, `*` or an authority alone is refused;
    - `replay.raw.version`: anything but `HTTP/1.1`;
    - `replay.raw.duplicate-field`: a field name that appears twice, in any case;
    - `replay.request.control-header`: a Fiddler control header;
    - `replay.raw.host`: not exactly one `Host` naming the target origin, in any case, with its port, which may be left
      out only when it is the scheme's default; with an absolute URL as the target, `Host` must be exactly the
      authority written there;
    - `replay.raw.connection`: `Connection` other than exactly `close`, or `Keep-Alive`, `Proxy-Connection` or `TE`;
    - `replay.raw.expect` and `replay.raw.upgrade`: `Expect`, `Upgrade`, `HTTP2-Settings` or a WebSocket field;
    - `replay.raw.trailer`: a `Trailer` field, a chunk extension or a trailer field;
    - `replay.raw.framing`: a `Content-Length` that is not the body's length (digits only, no leading zero),
      `Transfer-Encoding` other than exactly `chunked`, both of them, incomplete chunks, or bytes after the body;
    - `replay.raw.body-not-allowed`: a body for `HEAD` or `TRACE`;
    - `replay.raw.target-denied`: a `--target` IP address that no request may be sent to: an unspecified (`0.0.0.0`,
      `::`), multicast or limited broadcast (`255.255.255.255`) address, or an IPv4-mapped IPv6 form of one. Private
      and loopback addresses are allowed: Raw mode is meant for servers that you own or may test. A `--target` host
      name is checked when it is looked up, once its send has begun: when every address it resolves to is denied,
      that send fails with `replay.raw.target-denied` and is recorded like any failed send (exit code 12), rather
      than refused before anything is sent.
  - `--fix-content-length` first replaces the value of the request's one `Content-Length` with the body's length, as
    Fiddler's Fix Content-Length does; it needs exactly one `Content-Length` and no `Transfer-Encoding`
    (`replay.raw.fix-content-length`). The file itself is never changed.
  - Consent: without `--allow-raw`, nothing is sent (`replay.policy.raw`, exit code 3). The checks refuse what xmat
    can see as ambiguous, but they do not prove how a front end, proxy or load balancer between xmat and the server
    reads the request: those can read it differently from the server behind them, and it can affect other users'
    requests on a back-end connection that they share. `Connection: close` binds only xmat's own connection. Use Raw
    mode only with servers that you own or may test. A method other than `GET`, `HEAD` and `OPTIONS`, and `GET` or
    `OPTIONS` with a body, also needs `--allow-unsafe-methods` (`replay.policy.raw-unsafe`): a server that does not
    expect a body may read it as another request.
  - Raw mode sends no proxy, client certificate, Windows authentication or automatic cookies and credentials: only the
    fields in the file. It follows no redirect, retries nothing, and never sends HTTP/2, `Expect`, an upgrade or
    `CONNECT`. Its one transport option is `--connect-to`, for an HTTPS target only, with `--allow-connect-to`. With
    `--raw`, `--url`, `--method`, `--header`, `--remove-header`, `--clear-headers`, `--body-file`, `--empty-body`,
    `--form`, `--form-string`, `--form-type`, `--request-file`, `--sequence`, `--proxy`, `--allow-proxy`,
    `--client-cert`, `--allow-client-cert`, `--windows-auth`, `--allow-windows-auth`, `--allow-origin-change`,
    `--expand-includes`, `--allow-include`, `--http-version` other than `1.1` and `--follow-redirects` other than `0`
    are usage errors (exit code 2), and so are `--target`, `--allow-raw` and `--fix-content-length` without `--raw`.
    `replay`, `save-request` and `curl` take none of these four options.
  - Over HTTPS, xmat offers only `http/1.1` (`replay.raw.alpn` when the server chooses another protocol), never
    resumes a session and offers no client certificate. It checks the server's certificate as every send does, without
    a revocation check and without downloading a certificate (see above).
  - xmat reads one HTTP/1.x response within Raw mode's limits (`replay.raw.response-invalid`), with a body framed by
    `Content-Length`, `chunked` alone (`replay.raw.response-coding` otherwise) or the end of the connection. A body that
    the connection ends cannot be proven complete, and one that ends early is `replay.raw.response-incomplete`.
    `response.http` is the normalized response: a chunked body decoded, with `Content-Length` in place of its
    `Transfer-Encoding` and `Trailer` fields; its trailer fields are counted but their values are not kept.
  - `replays/NNNNN/request.http` is the request's exact bytes, the attempted request, whatever happened to it. The
    send's `requestWrite` says how much of it xmat handed to the connection: `none`, `partial`, `complete`, or
    `uncertain` when a write failed or was interrupted; `requestBytesWritten` counts those bytes. Neither proves what
    the server received, and `complete` does not either.
- `xmat curl` exports requests as cURL scripts and sends nothing: the requests that `INPUT --request SPEC` selects,
  the request of a `--request-file`, or a new request with `--url`, after the same edits and completions as
  `save-request`. Each script is a PowerShell 7 file that runs the `curl.exe` of Windows (in `System32`) with arguments
  that make curl send what xmat sends over HTTP/1.1: the same request line, `Host`, header lines in the same order and
  body bytes. Two things differ: a header value that is not ASCII, which xmat does not send, goes out as its UTF-8
  bytes, and an empty value as `Name:` rather than `Name: `.
  A script holds its request as captured, credentials, cookies and body included, so `curl` needs
  `--include-sensitive`: without it, xmat refuses before it reads any input or creates anything
  (`replay.curl.consent-required`, exit code 3). A request whose origin an edit changed also needs
  `--allow-origin-change` (`replay.policy.origin-change`, exit code 3). xmat publishes `DIR/summary.json` (schema
  `xmat-curl/1`), `DIR/scripts/NNNNN.ps1`, one script per request, and `DIR/bodies/NNNNN.bin` for each body that is
  not empty, at most 10,000 scripts (`replay.plan.too-large`, exit code 3, checked before any request is built). The
  JSON output and `summary.json` give, for each script, its body's size, the HTTP version it asks for, whether it needs
  a `curl.exe` with Unicode support, and how many header and query parameter names the sanitized export would treat as
  secret: never a name or a value.
- Before output reservation, cURL preparation retains every prepared script request and its decoded body in addition
  to the source and drafts already held for the run. The existing cumulative input limits and 10,000-script ceiling
  bound those inputs, but the 512 MiB maximum data setting is not a bound on total process memory. No peak-memory figure
  has been measured for this path.
- A request that curl is not known to send the same way is refused (exit code 3): a request file that asks for HTTP/2
  only (`replay.curl.unsupported`; pass `--http-version auto` or `1.1` to export it), a URL with a `#`
  (`replay.curl.unsupported`), HEAD with a body (`replay.curl.head-body`), a URL and headers too long for a Windows
  command line (`replay.curl.arguments-too-large`), a Fiddler control header (`replay.request.control-header`), a
  request that still leaves anything out (`replay.request.incomplete`) and an invalid request
  (`replay.request.invalid`), such as one with a header value that is not well-formed Unicode, or a scoped IPv6
  destination (`replay.destination.scoped-ipv6`). The scoped-destination check happens before staging or script
  production. `--http-version 2` is a usage error, and so are the options that only sending uses: `--repeat`,
  `--parallel`, `--timeout`, `--max-response-mib`, `--follow-redirects`, `--connect-to`, `--allow-connect-to`,
  `--proxy`, `--allow-proxy`, `--client-cert`, `--allow-client-cert`, `--windows-auth`, `--allow-windows-auth`,
  `--sequence`, `--allow-unsafe-methods`, `--verify`, `--verify-diff` and `--origin` (`cli.usage.unsupported-option`,
  exit code 2).
- A script needs PowerShell 7.2 or later on Windows. It refuses to send unless `curl.exe` is at least version 8.21.0
  and, when the URL or a header is not ASCII, supports Unicode. It runs curl without a configuration file (`-q`) and
  with only `SystemRoot`, `windir`, `SystemDrive`, `TEMP` and `TMP` in its environment, so no proxy, CA bundle or other
  curl setting from your profile or environment applies. It reads its body from `../bodies/NNNNN.bin` next to it and
  sends nothing unless that file still has the exact length and SHA-256 that the script holds. That check only catches
  a body file that changed apart from its script: whoever can change the script can also change its URL, headers, body
  file, length and hash, so keep scripts and body files as private as the capture. Its exit code is
  curl's, or 1 when the script refused or failed before curl finished; when it fails or is interrupted, it stops the
  curl that it started, and an interrupted script leaves `$LASTEXITCODE` at 1 in the PowerShell session that ran it.
- A script asks curl for exactly HTTP/1.1 when the request is exported with `--http-version 1.1`, or from a request
  file that asks for `1.1`. With `auto`, curl chooses the version itself, which need not be the one that xmat would use
  (xmat sends HTTP/2 to an HTTPS server that offers it). The rest is curl's own behavior, not xmat's: curl trusts the
  certificates that Windows trusts and also checks that the server's certificate was not revoked, which xmat does not,
  so a certificate whose revocation Windows cannot check fails in the script; it follows no redirect; it has no overall
  time limit and no limit on the size of a response, unlike `xmat replay` with `--timeout` and `--max-response-mib`;
  and it writes the response body, and any error, to the console.
- `xmat code` exports requests as programs and sends nothing: the requests that `INPUT --request SPEC` selects, the
  request of a `--request-file`, or a new request with `--url`, after the same edits and completions as
  `save-request`, in the language that `--language` names: `powershell`, a PowerShell script; `csharp`, a C#
  file-based app; or `python`, a Python program. A program sends its request once with its language's own HTTP
  client, never `curl.exe`: PowerShell and C# with .NET's `HttpClient` over a `SocketsHttpHandler`, and Python with
  `http.client`. Over HTTP/1.1 it sends what xmat sends: the same request line, `Host`, header lines in the same order,
  a repeated name's values in their order joined as xmat joins them, and body bytes, with `Content-Length` from the
  body; only an empty value can go out as `Name:` rather than `Name: `. Over HTTP/2 it sends the same method, path,
  fields and body. A program holds its request as captured, credentials, cookies and body included, so `code` needs
  `--include-sensitive`: without it, xmat refuses before it reads any input or creates anything
  (`replay.code.consent-required`, exit code 3). A request whose origin an edit changed also needs
  `--allow-origin-change` (`replay.policy.origin-change`, exit code 3). xmat publishes `DIR/summary.json` (schema
  `xmat-code/1`), `DIR/code/NNNNN.ps1`, `.cs` or `.py`, one program per request, and `DIR/bodies/NNNNN.bin` for each
  body that is not empty, at most 10,000 programs (`replay.plan.too-large`, exit code 3, checked before any request is
  built). The JSON output and `summary.json` give `options.language`, the `runtime` that the programs need (`name` and
  `minimumVersion`), and for each program its body's size, the HTTP version it asks for and how many header and query
  parameter names the sanitized export would treat as secret: never a name or a value.
- `code` prepares every request before it reserves output, and refuses, publishing nothing (exit code 3), a request
  that the language's code is not known to send as xmat sends it: for Python, HTTP/2 only, which its `http.client`
  cannot send, and `auto` to an `https` URL, where xmat sends HTTP/2 to a server that offers it (both
  `replay.code.unsupported`; pass `--http-version 1.1`); a URL with a `#` (`replay.code.unsupported`); HEAD with a
  body (`replay.code.head-body`); a body over 64 MiB (`replay.code.body-too-large`, checked before the body is
  copied); HTTP/2 only to an `http` URL (`replay.http-version.https-required`); a Fiddler control header
  (`replay.request.control-header`); a request that still leaves anything out (`replay.request.incomplete`); a scoped
  IPv6 destination (`replay.destination.scoped-ipv6`); and an invalid request (`replay.request.invalid`), such as one
  with a header value that is not ASCII. `--language` is required and takes exactly `powershell`, `csharp` or `python`
  (`cli.usage.missing-option`, `cli.usage.invalid-value`); `--language python --http-version 2` is a usage error, and
  so are the options that only sending uses, as for `curl` (`cli.usage.unsupported-option`, exit code 2).
- A PowerShell program needs PowerShell 7.4 or later (`pwsh -File code\00001.ps1`; Windows PowerShell refuses it), a C#
  program the .NET 10 SDK (`dotnet run --file code\00001.cs`, which builds it first), and a Python program Python
  3.10 or later (`python code\00001.py`); nothing else is installed or needed. A program reads its body from
  `../bodies/NNNNN.bin` next to it, whatever the current folder, and sends nothing unless that file has the exact
  length and SHA-256 that the program holds; it then sends those bytes and never reads the file again. That check only
  catches a body file that changed apart from its program: whoever can change the program can also change its URL,
  headers, body file, length and hash, so keep programs and body files as private as the capture. A program writes the
  response's status code and then its body to standard output, and exits with 0 once it has a response, whatever its
  status, with 2 when its body file does not match (Python: 1), and with another nonzero code when it fails.
- A program connects directly: it uses no proxy, whatever the environment or Windows says, keeps no cookies of its
  own, follows no redirect, decompresses no response and offers no client certificate or Windows credentials. It asks
  for exactly HTTP/1.1 with `--http-version 1.1`, or from a request file that asks for `1.1`; PowerShell and C# send
  exactly HTTP/2, never falling back, with `2`, and negotiate as xmat does with `auto`. PowerShell and C# check the
  server's certificate as xmat's sender does: a chain that Windows trusts, for the URL's host name, without a revocation
  check. Python trusts only the root certificates of the Windows `ROOT` store that are valid for server
  authentication, and checks with OpenSSL, not Windows: a chain must end at one of those roots, so an intermediate
  authority never becomes a trust anchor, and missing intermediates are never fetched; the host name is always
  checked; revocation is not. That is not Windows' chain or revocation policy, so a certificate can pass in one and
  fail in the other. Trust and key-log settings of the environment (`SSL_CERT_FILE`, `SSL_CERT_DIR`,
  `REQUESTS_CA_BUNDLE`, `CURL_CA_BUNDLE`, `SSLKEYLOGFILE`) change nothing. .NET's `HttpClient` gives up after 100
  seconds, and Python after 100 seconds without progress; no program limits the size of a response.
- `xmat doctor --for analyze` checks what `xmat analyze` needs and writes nothing: the analysis rules (`data.rules`),
  the API map (`data.apimap`) and the English strings (`localization.en-us`) installed next to `xmat.exe`, and a 64-bit
  process (`runtime.64-bit`). A missing or damaged file fails its check with a code such as `analysis.assets.rules` and
  exits with code 4, and `xmat analyze` reports the same code as its error and exits with code 4 before it creates
  anything.
- Commands, options, values and doctor targets that xmat does not know, including those planned for later releases,
  are usage errors (exit code 2). Error messages name only commands, options and values that xmat knows: an unknown
  word on the command line is never repeated, since it could be a path or a secret.
- Offline `analyze`, help/version and doctor never construct the GUI or read/write its settings/logs. Explicit `agent`
  commands have the separate policy/lifetime contract below. The options
  `--proxy-guard` and `--telemetry-sample` are reserved for the GUI and rejected (exit code 2).
- Ctrl+C or Ctrl+Break cancels a run. xmat checks for cancellation while it works and just before each attempt to
  publish the results, which is the single rename of the staging folder to `DIR`. A run cancelled at one of these
  checks publishes nothing, removes its staging folder and exits with code 130. An attempt that has passed its check
  can still complete if Ctrl+C arrives at that moment: `DIR` is then complete and the run reports its result as usual
  (exit code 0 or 10). A run whose analysis had already ended with an error keeps that error's exit code, and if the
  staging folder cannot be removed the exit code is 7, whatever else happened. A second Ctrl+C ends xmat at once.
  Closing the console window, logging off or shutting down cancels too, but Windows ends xmat a few seconds later. If
  xmat is killed, delete the `.xmat-staging-*` folder it leaves next to `DIR`.
- `xmat compose --raw` is the one exception: a raw send that began is always recorded. A cancellation before the first
  raw send began publishes nothing, as above (exit code 130, `cli.cancelled`). Once a raw send began, a cancellation
  ends the sends in flight as cancelled (`replay.send.cancelled`), starts no further send, and publishes the sends
  that began, and only those: `summary.json` and the JSON document then have the status `cancelled`, those sends'
  items, files and `replays.saz` sessions, and the errors `replay.cancelled` and `cli.cancelled-after-send`, with
  exit code 130. A run whose sends all ended before the cancellation keeps its outcome (exit code 0 or 12) and is
  published. Either way, publication (the sessions of `replays.saz` and the archive's completion, `summary.json`, the
  removal of the work folder and the rename) then runs on a finalization of its own, which the cancellation does not
  stop but bounds: if it has not finished 30 seconds after the cancellation arrived, even in the middle of a send's
  session, nothing is published and the run exits with code 130 (`cli.cancelled`). A write that fails, of a send's
  files or session or of the publication, publishes nothing either, even if the run was cancelled meanwhile (exit code
  6). In both cases the JSON document has no `cli.cancelled-after-send`. A second Ctrl+C during the finalization still
  ends xmat at once, and after a console close, logoff or shutdown Windows still ends xmat a few seconds later: `DIR` is
  then complete or absent, and the `.xmat-staging-*` folder can remain next to it.

## Output

While standard output is open, every run that xmat completes writes exactly one JSON document (schema `xmat-cli/1`)
to it. Offline diagnostics contain no captured data; agent confirmations can include policy-projected host metadata
and explicit local output paths. For example, from PowerShell:

```powershell
$result = .\xmat.exe analyze capture.saz --out results | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { $result.errors | Format-Table code, message }
```

An abridged result:

```json
{
  "schema": "xmat-cli/1",
  "command": "analyze",
  "runId": "4f1c0e2a9b7d4c3e8a5f6b7c8d9e0f1a",
  "status": "succeeded",
  "exitCode": 0,
  "input": { "kind": "saz", "sha256": "..." },
  "storedText": { "semantics": "notApplicable", "policy": "notNeeded" },
  "limits": { "maxInputMib": 512, "maxDataMib": 256, "maxRecordMib": 128, "maxRecords": 100000 },
  "processFilter": { "applied": true, "include": [], "exclude": [],
    "counts": { "total": 4, "included": 4, "hidden": 0, "unknown": 4 },
    "devices": [ { "id": "d1", "total": 4, "included": 4, "hidden": 0, "unknown": 4 } ] },
  "devices": [ { "id": "d1", "consoles": [ { "id": "c1", "calls": 4, "findings": [
    { "rule": "XR049Rule", "service": "presence_service", "level": "Warning", "count": 1 } ] } ] } ],
  "totals": { "calls": 4, "findings": 1 },
  "artifacts": [ { "kind": "summary", "path": "summary.json" } ],
  "cleanup": { "state": "completed" },
  "warnings": [],
  "errors": []
}
```

`status` is `succeeded`, `findingsFound`, `mismatchFound`, `requestsFailed`, `cancelled` or `failed`. `warnings` and
`errors` hold stable codes, such as `analysis.input.not-found`, with fixed messages
(`export.sanitization.header-provenance-unknown` also states a count), and `artifacts` lists what was
published. `analyze` publishes only when the run completes successfully: status `succeeded`, or `findingsFound` with
`--fail-on findings`; otherwise `artifacts` is empty. `replay` and `compose` publish once every request was sent,
whatever the responses were (status `succeeded`, `mismatchFound` or `requestsFailed`). Once its command line is valid, `analyze` reports the effective input limits in `limits`, even when it fails,
and its process selection in `processFilter`: `include` and `exclude` hold the validated `--process` and
`--exclude-process` selectors (empty when none was given). `analysisInterpretation`, when available, has
`selectedSessions`, `byIntervention`, `convertedSessions`, `skippedConversionSessions`, `durationSamples`
(`meaning: capturedElapsedTime`, measured and missing/invalid counts with each intervention composition),
`managedObservationSessions`, `distinctManagedSendIds` and `interventionExclusion: none`. Once xmat has read the
sessions, `applied` is `true` and
`counts` holds the sessions read (`total`), analyzed (`included`) and left out (`hidden`), and how many of them had no
process information (`unknown`), with the same counts for each device in `devices`; before that, `applied` is `false`
and `counts` is `null`. `summary.json` holds `schema` (`xmat-analysis/1`), `command`, `runId`, `version`, the same
`input`, `limits`, `processFilter`, `analysisInterpretation`, `devices` and `totals`, and the run's `warnings`.
Instead of the analysis fields,
`doctor` reports `target`, `checks` (each with its `id`, `status` and, when it failed, its `code`), `environment`
(`framework`, the .NET runtime, and `architecture`, the process architecture such as `x64`) and `capabilities` (each
with its `id`, `status` (`supported`, `planned`, `guiOnly` or `policyException`) and `slice`); `help` reports
`commands`, each with its `name`, `status` (`supported`), `usage` and `capabilities` (the ids of the capabilities that
the command provides); and `--version` reports `version`.

Agent commands add an `agent` object with their policy, configuration, instance, confirmation, or lifecycle result.
These fields may include installation/output paths and host metadata; the offline analysis summary privacy contract
does not describe interactive MCP data sharing.

`export` reports an `export` block and keeps `artifacts` empty: `format`; for HAR, `harTimingPolicy`
(`preserveOrRefuse` or `zeroPlaceholder`); `input` (`kind` and `sha256`); `limits`; `selection`, which
counts instead of repeating the values: `device`, `host` (`mode`, and how many `include` and `exclude`
values were given, `include` being `null` without `--host`), `statuses` and `methods` (counts, or `null` when not
given) and `matchNone`; `processFilter` as for `analyze`; `syntheticHttpVersionSessions`; `syntheticHttpVersionReason`;
`counts` with `total`, `matched` (by the filters), `selected`, `eligible`, `exported`, `unavailable`,
`skippedIncomplete` and `noRecordedResponse` (sessions without a recorded response, part of `skippedIncomplete`),
and the same counts per device in `devices`; `sanitization` (`redactedValues`, `omittedBodies`, `omittedHeaders`
and `unknownHeaderProvenanceSessions`, the exported sessions whose header history is unknown) for a sanitized
archive; `har` (`timingCompatibilitySessions` and `privateRequestBodies`) for HAR output; and `output`
(`published`, `bytes`, `sha256`). Fields that the run did not reach are `null`.

Instead of the analysis fields, `replay` and `compose` report `options` (`repeat`, `parallel`, `timeoutSeconds`,
`maxResponseMib`, `followRedirects`, `unconditional`, `verify`, `verifyDiff`, `allowUnsafeMethods`, `allowOriginChange`,
`httpVersion` (the version that the run asks for: `--http-version`, or else the request file's, and `1.1` for `auto`
with `--windows-auth`), `connectTo`, which says whether `--connect-to` was given but never its endpoint,
`allowConnectTo`, `proxy`, which says whether `--proxy` was given but never its URL, `allowProxy`, `managedProxy`,
which says whether `--managed-proxy` was given, `allowManagedProxy`, `clientCertificate`,
which says whether `--client-cert` was given but never its thumbprint, `allowClientCertificate`, which says whether
`--allow-client-cert` was given but never its origin, `windowsAuth`, which says whether `--windows-auth` was given,
`allowWindowsAuth`, which says whether `--allow-windows-auth` was given but never its origin, `saveSaz`, and `raw`,
`allowRaw` and `fixContentLength`, which say whether `--raw`, `--allow-raw` and `--fix-content-length` were given but
never the file or the `--target` origin), for a run with `--managed-proxy`, `managedProxyRoute` (the route that it
acquired: `instanceId`, `captureId`, `runId` and `proxyUrl`, as `xmat replay-routes` lists them), `replays` (one per
send, in order, each with its `id`, `device` and `request` (null for `compose`), `sequence` (the number that
`--sequence` put in the URL, otherwise null), `iteration`, `outcome`, `status` (null without a response),
`durationMs`, `responseBytes`, `redirects`, `transport` (`direct`, `connect-to`, `managed` or `proxy`, as the send was
configured), `httpVersion` (the version asked for: `auto`, `1.1` or `2`), `responseVersion`
(the version of the response, such as `1.1` or `2`, null without one), `authHeaderSchemeObserved` (with
`--windows-auth`, the `Authorization` label that the send's final request carried, `Negotiate` or `NTLM`, and otherwise
null: a header label only, which proves neither that authentication succeeded nor which package was negotiated, while
null does not prove that none was used), `raw` (whether the send was a `compose --raw` send), `requestWrite` and
`requestBytesWritten` (a raw send's write state, `none`, `partial`, `uncertain` or `complete`, and the bytes of its
request that xmat handed to the connection, which prove nothing about what the server received; null for other sends),
`responseFraming` (a raw send's response framing, `content-length`, `chunked`, `close` or `none`, null without a
response and for other sends), `managedSendId` and `managedRefusal` (a managed send's identity, which its capture's
hops record, and why the capture refused its last hop; null for other sends, and `managedRefusal` also for a send that
was not refused), `code`, `verify` (null without `--verify`, otherwise its `result`, `match` or `mismatch`,
its `differences`, a list of `status` and `body`, and its `detail`, null without `--verify-diff`, otherwise the `state`
of its `diff.json` and, once published, its `file`), `verification` (what verify made of the send, also when it did
not compare it, as two fixed words: its `state`, `notRequested` without `--verify`, `match`, `mismatch` or
`notVerified`, and its `reason`, `none` for the others and, for `notVerified`, `sendIncomplete` when the send got no
complete response, `noBaseline` without a captured request, `capturedResponseMissing` when no response was captured,
`capturedBodyNotKept` when the captured response was recorded without its body, or `unknown`; `verify`, the totals and
the exit codes do not depend on it) and, once published, its `files`) and `totals` (`replays`,
`completed`, `failed`, `matched` and `mismatched`); `replay` also reports `input` and `limits` like `analyze`.
`summary.json` of a replay holds `schema` (`xmat-replay/1`), `command`, `runId`, `version`, `status` (as in the JSON
output: `cancelled` only for a `compose --raw` run published after a cancellation), the same fields, and the run's
`warnings` and `errors`. [Agent Access](agent-access.md#replay-results) can read a published `summary.json` with
`xmat_open_replay_summary`, as descriptive rows only.

For native captures, analyze reports `storedText.semantics` as `literal` or `ambiguousUnmarked`; SAZ input reports
`notApplicable`. Its policy is `notNeeded`. An unmarked native capture is still analyzed as stored and adds the warning
`capture.text.ambiguous`. `replay`, `save-request`, `curl` and `code` report `acceptStoredText` in `options`, whether
`--accept-stored-text` was given, and, in a run that published, the same `storedText` in the JSON output and in
`summary.json`: `ambiguousUnmarked` with the policy `acceptedAsStored` for an unmarked capture used as stored,
`literal` for a marked capture, and `notApplicable` for a Fiddler archive, a request file or a `--url` request, each
with the policy `notNeeded`. Once a capture is admitted, its input kind, SHA-256 and read warnings are reported even
when output reservation then fails. A run that published nothing reports no `storedText`.

On standard output, `mark-capture-text` reports these fields under `markCaptureText`: `limits.maxInputMib` and
`interpretation`, and `input` (`kind`, `sha256`) once the input's kind and SHA-256 are known. A published run also
reports `source` (`userVersion`, `semantics`), `output` (`file`, `sha256`, `userVersion`) and integer `counts`
(`tables`, `rows`, `valuesExamined`, `valuesChanged`). A failed run never reports `source`, `output` or `counts`. Its
summary uses schema `xmat-mark-capture-text/1` and places the same fields at the root. Cancellation reports
`capture.repair.cancelled` while the shared publication boundary can report `cli.cancelled`; an unexpected operation
failure reports `capture.repair.internal`.

If xmat cannot produce this document (an internal error), it writes a fixed fallback document instead, with only
`schema`, `command`, `runId`, `status`, `exitCode`, `artifacts`, `cleanup`, empty `warnings` and the error
`cli.internal.output`. The run keeps its exit code: 7 stays 7, and a run that published `DIR` keeps 0 or 10 and lists
its artifacts, so its results are in `summary.json`. Only a run that published nothing and would have succeeded, such
as `help`, `--version` or a passing `doctor`, exits with code 70 instead.

## Exit codes

| Exit code | Meaning |
|---|---|
| 0 | Success |
| 2 | Usage error: an unknown command, option or doctor target (including those planned for later releases), a missing or invalid value, or no folder to create `--out` in |
| 3 | Invalid input or nothing to analyze or export: the input is missing, unreadable, unsupported, corrupt or over a safety limit, `--device` names no device, the process selectors leave no session, `export` has no session to write, HAR phase timings/content are unavailable under the selected policy, capture-text marking refuses the input or interpretation, or sanitized export reads an unmarked XMAT capture (`capture.text.ambiguous-export`; nothing is published); for `replay` and `compose` also a selection, edit, sequence, `--body-file`, `--expand-includes` (`replay.include.*`) or `--form` body, HTTP version, connect-to endpoint, proxy, client certificate or Windows authentication that cannot be used, a managed route that cannot carry the run (`replay.managed-route.unsupported`, `replay.managed-route.scope`, `replay.managed-route.loop`, `replay.managed-route.invalid`), a Fiddler control header, a `--raw` file or request that Raw mode refuses, or a request that needs `--allow-raw`, `--allow-unsafe-methods`, `--allow-origin-change`, `--allow-connect-to`, `--allow-proxy`, `--allow-client-cert` or `--allow-windows-auth` for its origin (nothing is sent); and for `replay`, `save-request`, `curl` and `code` an unmarked XMAT capture without `--accept-stored-text` (`replay.capture-text.ambiguous`, `capture.text.ambiguous-export`; nothing is sent or published) |
| 4 | A prerequisite is missing or damaged (including analysis data), Agent Access is disabled or unavailable, a required acknowledgment or decision is missing, independent launch is unavailable, or `replay-routes` or `--managed-proxy` cannot list or acquire a usable desktop replay route (`replay.route-broker-*`, `replay.managed-route-not-found`, `replay.managed-route-ambiguous`, `replay.route-discovery-failed`; a send that fails on a route that its run holds is a failed request instead, exit code 12) |
| 5 | Conflict: `--out` already exists; `export`'s `--out` names the input or is locked (`export.output.locked`); `capture`'s `--out` is locked while publishing (`capture.output.locked`); `capture`'s listening address or port is unavailable (`capture.listen.unavailable`); an agent policy changed concurrently; or agent shutdown is blocked or stale |
| 6 | The operation failed, for example the output could not be written, or `--out` is not on a local NTFS volume reached without a network path, substituted drive or link (`cli.output.unprotected`), or an `export`/`capture` output is on storage without Windows permissions (`export.output.unprotected` or `capture.output.unprotected`) |
| 7 | Cleanup failed: a staging folder could not be removed (overrides the other codes, cancellation included) |
| 10 | `--fail-on findings` and the rules reported findings |
| 11 | `--verify` (or `--verify-diff`) and a replayed response differs from the captured one (the results are published) |
| 12 | A replayed or composed request got no complete response (the results are published) |
| 70 | Internal error, for example a process selection that does not match the analyzed sessions (`analysis.process-filter.consistency`), or a `help`, `--version` or passing `doctor` run whose JSON document could not be produced (`cli.internal.output`) |
| 130 | Cancelled, including managed-route loss: no result files are published, except by `compose --raw` once a raw send began (`cli.cancelled-after-send`) |

## Compatibility

- The JSON on standard output (`xmat-cli/1`) and `summary.json` (`xmat-analysis/1`, `xmat-mark-capture-text/1`,
  `xmat-replay/1`) only grow within their version: a release may add fields, diagnostic codes, commands and
  capabilities, so ignore what you do not know. A change that removes or renames a field, changes its type or meaning,
  or changes what a status value means ships as a new schema version (`xmat-cli/2`, `xmat-analysis/2`,
  `xmat-mark-capture-text/2`, `xmat-replay/2`) together with migration guidance in this document.
- Exit codes keep their meaning: new codes may be added, but a code is never renumbered or reused.
- The command lines of available commands keep working.
- Intentional diagnostic changes from the earlier headless draft: XMAT capture sidecars and WAL mode now report
  `analysis.input.live-database`, unsupported normalized-path locations report
  `analysis.input.location-unsupported`, and writer sharing violations report `analysis.input.unreadable`; each is
  invalid input with exit code 3.
- `analyze --out` now requires link-free local NTFS storage and refuses network, mapped/substituted, reparse-point and
  non-NTFS output locations before analysis.
- Replay and request-export commands now check the shape and protection of `--out` before cURL consent or any capture,
  request-file, body-file or form input is read, but admit that input before reserving output. Invalid input can
  therefore replace an existing-output conflict (exit code 5) with its exit-code-3 diagnostic, including an unmarked
  capture's stored-text decision. If reservation fails after admission, replay, save-request and curl still report the
  admitted input's kind, SHA-256 and read warnings. Initial scoped IPv6 destinations, which earlier versions could
  send, are now refused as `replay.destination.scoped-ipv6`.

## Agent setup and persistent hosts

Initial policy is **disabled, redacted, Inspect and export, backups off**. Run `agent setup` to inspect current/
proposed settings and the cloud/trust disclosure; it changes nothing without `--accept`. Setup proposes enablement;
`--enable false` disables. Omitted data/action/backup choices retain saved values. Obtain the user's consent before
enabling/broadening policy. Settings apply to every eligible current/future client, not one named CLI.

Policy is stored atomically in `%APPDATA%\Microsoft\Xbox Multiplayer Analysis Tool\agent-access.json`, separately
from ordinary application preferences. CLI setup touches only this neutral store and does not restore devices or
initialize proxies, certificates, ETW, logs or WPF. Normal MCP Preferences cannot modify that policy.

Local transport is not local inference: returned data can flow through the local client to its configured cloud
model/provider and histories. Redaction is best effort, not confidentiality or a scripting sandbox. Full control
includes trusted in-process C#. Client confirmations may be accepted by automation. Optional backups are local,
unredacted native captures/file preimages, not complete undo. See the [complete disclosure](agent-access.md#trust-and-data-sharing).
MCP routine controls do not add another XMAT confirmation. Actual data loss/overwrite, new C# activation,
disruptive external or cross-client effects, broad host-list changes and raw exports under Redacted do.
Client-native tool approvals are independent; CLI `setup --accept` and guarded `stop` decisions remain explicit.

`agent config` generates actual install-relative bridge paths and client-compatible registration/JSON/TOML. It
does not edit third-party files, auto-register servers or enable access. The default fallback is headless; `none`
is connect-only, `desktop` launches a visible desktop when no eligible host exists. `/mcp` is client configuration/
status, not a universal action confirmation. Installed `AGENTS.md` and the full guides ship beside the binaries;
agents need an explicit reference or the client's trusted-workspace instruction discovery.

`agent status` only reads bounded same-user process/discovery and saved-policy metadata. `agent start` coordinates
launches per user/elevation, reuses an eligible host, and confirms exact process/instance readiness with a real MCP
handshake. Disabled, starting/stopping, ambiguous or different-elevation presence prevents a launch-around.
It launches only the trusted sibling desktop executable in an explicit internal mode, without shell/PATH lookup
or silent elevation. `agent.ExternalLaunchRequired` means a job/sandbox prohibits independent lifetime: use an
external Windows terminal, not containment workarounds. `agent.StartupTimeout` or cancellation can leave a
starting host; inspect status rather than duplicating it. No existing host is killed.

Persistent hosts survive bridge/client exit. Session-owned live-resource cleanup and private result ownership
remain separate; a new connection does not inherit results/cursors. Disabled headless hosts retain their data and
local presence; explicit local setup can re-enable access for recovery/stop. Modes do not share in-memory state.
`doctor --for agent` checks installed host, bridge, instructions and x64 prerequisites without changing settings.

`agent stop --instance ID` first returns shutdown state/required decisions without stopping. Add explicit
`--accept`, plus required capture save/discard, SQL/script-draft discard acknowledgments and optional Xbox proxy
disable choices. Save individual SQL/script drafts through MCP or the desktop before discarding if needed.
`--overwrite` applies only to explicit `--save-capture`; output defaults to create-only. Stop calls the same MCP
shutdown coordinator, stops/drains captures, performs enabled final backups, persists preferences and observes
process exit. It never uses kill as graceful shutdown. Inspect is limited to sole-client idle headless housekeeping;
broader shutdown needs Full control. Failed recovery/persistence/stale decisions leave the host alive, although
already stopped captures or published files are not automatically undone.

Agent diagnostic codes grow within `xmat-cli/1`: `agent.confirmation-required`, `agent.shutdown-decisions-required`,
`agent.AccessDisabled`, `agent.NotReady`, `agent.Ambiguous`, `agent.WrongElevation`, `agent.ExternalLaunchRequired`,
`agent.StartupFailed`, `agent.StartupTimeout`, `agent.HandshakeFailed`, `agent.shutdown-blocked`,
`agent.policy.PolicyChanged`/`SaveFailed`, `agent.unavailable` and `agent.cancelled`. Inspect structured state before
retrying; transport closure is not proof of process exit or rollback.

## What runs headless

The capability registry (`XMAT/Operations/Capabilities/CapabilityRegistry.cs`) classifies every GUI entry point as
**Supported** (available in `xmat.exe`), **Planned** (with the delivery slice and its owner; it has no command line
until it is available), **GUI only** (presentation only) or **GUI only by policy** (a reviewed exception with its
slice, owner and reason; today only deleting sessions, which stays a confirmed GUI action). Tests fail when a GUI
command, dialog, device or capture type, analyzer or preference is not classified, when non-UI code starts using
GUI-only APIs such as message boxes or the dispatcher, or when the table below no longer matches the registry. See
[Headless Parity](../CONTRIBUTING.md#headless-parity) in CONTRIBUTING.md. The first capture slice (S4) keeps WebSocket
handshakes and reports the frames it observed without their payloads; archiving the payloads is planned separately.
This table describes direct `xmat.exe` commands, not MCP availability. SQL/live capture/scripts and other typed
application actions run through persistent headless or desktop MCP, even where an individual direct CLI command is
planned. Shared stateful dispatch has a separate exact dependency profile; offline bans remain unchanged. Global
authorization and advisory client acknowledgment are separate; trusted automation may acknowledge its own requests.

<!-- xmat-capabilities:begin -->
| Capability | Command line | Headless |
|---|---|---|
| Configure global local-agent policy and client setup (`agent-access.manage`) | `xmat agent setup [--enable true\|false] [--data redacted\|complete] [--actions inspect\|full] [--backups true\|false] [--accept]` | Supported (S9) |
| Take operator ownership of the selected capture/scripts without stopping them (`agent-access.take-over`) | (not available yet) | Planned (S9, XMAT-021) |
| Generate client setup; never edit third-party client configuration (`agent.config`) | `xmat agent config --client copilot\|claude\|codex\|gemini [--launch headless\|desktop\|none] [--instance ID]` | Supported (S9) |
| Launch or reuse a persistent identity-checked local host without enabling access (`agent.start`) | `xmat agent start [--mode headless\|desktop]` | Supported (S9) |
| Inspect bounded local instance presence and saved policy (`agent.status`) | `xmat agent status [--instance ID]` | Supported (S9) |
| Request guarded shutdown through the same MCP application workflow (`agent.stop`) | `xmat agent stop --instance ID [--accept] [--save-capture ABS.xmatcap --overwrite \| --discard-data] [--discard-sql] [--discard-scripts] [--disable-xbox-proxies]` | Supported (S9) |
| Analyze with the LTA rule set, custom rules or other thresholds (`analysis.compatibility`) | (not available yet) | Planned (S1b, XMAT-021) |
| Write the analysis HTML report (`analysis.html-report`) | (not available yet) | Planned (S3, XMAT-008) |
| Analyze network traces (`analysis.network-trace`) | (not available yet) | Planned (S8b, XMAT-021) |
| Analyze Xbox Live service calls (`analysis.xbox-live`) | `xmat analyze INPUT --out DIR [--device ID] [--fail-on findings] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N] [--process NAME_OR_PID]... [--exclude-process NAME_OR_PID]...` | Supported (S1) |
| Import and export Fiddler AutoResponder FARX files without activating rules (`autoresponder.rules.farx`) | `xmat autoresponder import INPUT.farx [--out FILE.json --include-sensitive]`<br>`xmat autoresponder export RULES_FILE [--out FILE.farx --include-sensitive]`<br>`xmat autoresponder export --rules RULES_FILE [--out FILE.farx --include-sensitive]` | Supported (S11) |
| Create disabled response rules from captured sessions or a SAZ archive (`autoresponder.rules.import-saz`) | `xmat autoresponder import-saz INPUT.saz [--out FILE --include-sensitive]` | Supported (S10) |
| Validate AutoResponder rules and test their first-match behavior without sending requests (`autoresponder.rules.offline`) | `xmat autoresponder validate RULES_FILE`<br>`xmat autoresponder test RULES_FILE --url URL [--method METHOD]`<br>`xmat autoresponder test RULES_FILE --saz INPUT.saz`<br>`xmat autoresponder validate --rules RULES_FILE`<br>`xmat autoresponder test --rules RULES_FILE --url URL [--method METHOD]`<br>`xmat autoresponder test --rules RULES_FILE --saz INPUT.saz` | Supported (S10) |
| Export sessions as an HTTP Archive (.har) (`capture-file.export-har`) | `xmat export INPUT --out FILE.har --format har [--allow-lossy-har-timings]` | Supported (S15) |
| Export sessions as Fiddler archives (.saz) (`capture-file.export-saz`) | `xmat export INPUT --out FILE.saz` | Supported (S2) |
| Export sessions as an XMAT capture (.xmatcap) (`capture-file.export-xmatcap`) | `xmat export INPUT --out FILE [--format xmatcap\|saz\|sanitized-saz\|har\|sanitized-har] [--device ID] [--process NAME_OR_PID]... [--exclude-process NAME_OR_PID]... [--host PATTERN]... [--exclude-host PATTERN]... [--host-mode glob\|exact] [--status VALUE]... [--method VALUE]... [--match-none] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]` | Supported (S10) |
| Read network traces (.etl) (`capture-file.import-etl`) | (not available yet) | Planned (S8b, XMAT-021) |
| Read HTTP Archive files (.har) (`capture-file.import-har`) | `xmat analyze INPUT.har --out DIR` | Supported (S15) |
| Read Fiddler archives (.saz) (`capture-file.import-saz`) | `xmat analyze INPUT.saz --out DIR` | Supported (S1) |
| Mark or repair capture text storage (`capture-file.mark-text`) | `xmat mark-capture-text INPUT --out DIR --interpret as-stored\|legacy-one-layer [--max-input-mib N]` | Supported (S10) |
| Read XMAT capture files (.xmatcap) (`capture-file.read-xmatcap`) | `xmat analyze INPUT.xmatcap --out DIR` | Supported (S1) |
| Export sessions as a sanitized Fiddler archive (`capture-file.sanitize`) | `xmat export INPUT --out FILE.saz --format sanitized-saz` | Supported (S2) |
| Export sessions as a sanitized HTTP Archive (`capture-file.sanitize-har`) | `xmat export INPUT --out FILE.har --format sanitized-har [--allow-lossy-har-timings]` | Supported (S15) |
| Save captures (.xmatcap) (`capture-file.save-xmatcap`) | (not available yet) | Planned (S5, XMAT-021) |
| Choose the device and capture method (`capture.add-device`) | (not available yet) | Planned (S5, XMAT-021) |
| Mock proxy responses with ordered rules (`capture.auto-responder`) | `xmat capture --port N --duration-seconds N --out FILE --autoresponder RULES_FILE`<br>`xmat capture --port N --duration-seconds N --out FILE --rules RULES_FILE` | Supported (S10) |
| Pause mock responses for an Exact loopback URL (`capture.break-mock-response`) | `xmat capture --port N --duration-seconds N --out FILE --autoresponder RULES_FILE --break-mock-response URL`<br>`xmat capture --port N --duration-seconds N --out FILE --rules RULES_FILE --break-mock-response URL` | Supported (S10) |
| Pause forwarded responses for an Exact loopback URL (`capture.break-origin-response`) | `xmat capture --port N --duration-seconds N --out FILE --break-origin-response URL` | Supported (S10) |
| Pause requests for an Exact loopback URL (`capture.break-request`) | `xmat capture --port N --duration-seconds N --out FILE --break-request URL` | Supported (S10) |
| Edit and release a paused HTTP message (`capture.breakpoint-edit`) | `xmat capture --port N --duration-seconds N --out FILE --breakpoints FILE` | Supported (S17) |
| Pause stages with a Match rule and decide a frozen snapshot (`capture.breakpoints-v2`) | `xmat capture --port N --duration-seconds N --out FILE --breakpoints FILE` | Supported (S13) |
| Clear captured data (`capture.clear`) | (not available yet) | Planned (S8a, XMAT-021) |
| Delete sessions from a capture (`capture.delete-sessions`) | (none) | GUI only by policy (S11, XMAT). Policy exception: deleting captured sessions is irreversible, so it stays a confirmed action in the capture list; headless runs export the sessions to keep instead |
| Capture an explicit-proxy (generic) device (`capture.generic`) | `xmat capture --port N --duration-seconds N --out FILE [--listen IP] [--root-pfx FILE] [--autoresponder RULES_FILE] [--shape off\|min\|avg\|exc\|broken\|disconnect] [--down-kbps N] [--up-kbps N] [--latency-ms N] [--jitter-ms N] [--body-timeout-seconds N] [--shape-profile FILE]` | Supported (S5) |
| Block or bypass hosts during capture (`capture.host-lists`) | (not available yet) | Planned (S8a, XMAT-021) |
| Capture this PC (`capture.local-pc`) | (not available yet) | Planned (S6, XMAT-021) |
| Shape capture bandwidth and latency (`capture.network-shaping`) | `xmat capture --port N --duration-seconds N --out FILE [--listen IP] [--root-pfx FILE] [--autoresponder RULES_FILE] [--shape off\|min\|avg\|exc\|broken\|disconnect] [--down-kbps N] [--up-kbps N] [--latency-ms N] [--jitter-ms N] [--body-timeout-seconds N] [--shape-profile FILE]` | Supported (S8a) |
| Capture low-level network traces (`capture.network-trace`) | (not available yet) | Planned (S8b, XMAT-021) |
| Filter captured sessions by client process (`capture.process-filter`) | `xmat analyze INPUT --out DIR [--process NAME_OR_PID]... [--exclude-process NAME_OR_PID]...`<br>`xmat export INPUT --out FILE [--process NAME_OR_PID]... [--exclude-process NAME_OR_PID]...` | Supported (S9) |
| Stream responses and limit how much of each response body a capture keeps (`capture.response-streaming`) | (not available yet) | Planned (S8a, XMAT-021) |
| Run capture scripts (`capture.scripts`) | (not available yet) | Planned (S8a, XMAT-021) |
| Stop a running capture (`capture.stop`) | (not available yet) | Planned (S5, XMAT-021) |
| Route one capture through an explicit upstream HTTP(S) gateway without direct fallback (`capture.upstream-gateway`) | `xmat gateway get --instance ID --capture ID`<br>`xmat gateway set --instance ID --capture ID --revision N (--direct \| --upstream-proxy URL [--upstream-credential ID] [--gateway-timeout-seconds N]) --accept`<br>`xmat gateway credentials list`<br>`xmat gateway credentials add --alias NAME --upstream-proxy HTTPS_URL [--credential-stdin]`<br>`xmat gateway credentials remove --credential ID --accept`<br>`xmat capture --port N --duration-seconds N --out FILE --upstream-proxy URL [--upstream-credential ID] [--gateway-timeout-seconds N]` | Supported (S12) |
| Record WebSocket handshakes and report observed frames without their payloads (`capture.websocket-handshakes`) | (not available yet) | Planned (S4, XMAT-021) |
| Archive WebSocket message payloads (`capture.websocket-payloads`) | (not available yet) | Planned (S8a, XMAT-021) |
| Capture an Xbox development kit (`capture.xbox`) | (not available yet) | Planned (S7, XMAT-021) |
| Show or export the existing root certificate; never creates one (`certificate.export`) | (not available yet) | Planned (S5, XMAT-021) |
| Explicit desktop HTTPS certificate/trust setup; Windows consent cannot be automated (`certificate.setup`) | (not available yet) | Planned (S5, XMAT-021) |
| Check what a command needs before running it (`cli.doctor`) | `xmat doctor --for analyze\|agent` | Supported (S1) |
| Ping an Xbox development kit or read its status (read-only) (`device.status`) | (not available yet) | Planned (S7, XMAT-021) |
| Collect debug logs (`diagnostics.logs`) | (not available yet) | Planned (S8a, XMAT-021) |
| Show GDK for Xbox details (`environment.gdk`) | (not available yet) | Planned (S7, XMAT-021) |
| Disable a device's proxy: stop an owned run or recover an attributable one, never a blind reset (`proxy.disable`) | (not available yet) | Planned (S6, XMAT-021) |
| Enable a device's proxy for a bounded foreground session (`proxy.enable`) | (not available yet) | Planned (S6, XMAT-021) |
| Restore an Xbox's proxy when capture ends (`proxy.on-exit`) | (not available yet) | Planned (S7, XMAT-021) |
| Choose the proxy port (`proxy.port`) | (not available yet) | Planned (S5, XMAT-021) |
| Recover proxy settings after a crash (`proxy.recover`) | (not available yet) | Planned (S6, XMAT-021) |
| Check a device's proxy status (`proxy.status`) | (not available yet) | Planned (S6, XMAT-021) |
| Run protected read-only SQL and discover capture schemas (`query.execute`) | (not available yet) | Planned (S9, XMAT-021) |
| Export complete or selected SQL results (`query.export`) | (not available yet) | Planned (S9, XMAT-021) |
| Resolve include tokens in a request body from allowed local files (`request.body-includes`) | `xmat compose --url URL \| --request-file FILE --out DIR --body-file FILE --expand-includes --allow-include FILE [--allow-include FILE]...`<br>`xmat replay INPUT --request SPEC --out DIR --body-file FILE --expand-includes --allow-include FILE [--allow-include FILE]...`<br>`xmat save-request INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR --include-sensitive --body-file FILE --expand-includes --allow-include FILE [--allow-include FILE]...`<br>`xmat curl INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR --include-sensitive --body-file FILE --expand-includes --allow-include FILE [--allow-include FILE]...`<br>`xmat code INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR --language powershell\|csharp\|python --include-sensitive --body-file FILE --expand-includes --allow-include FILE [--allow-include FILE]...` | Supported (S14) |
| Export requests as PowerShell, C# or Python code, without sending them (`request.code-export`) | `xmat code INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR --language powershell\|csharp\|python [--include-sensitive] [--device ID] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE] [--expand-includes] [--allow-include FILE]... [--empty-body] [--form NAME=VALUE\|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]... [--unconditional] [--http-version auto\|1.1\|2] [--allow-origin-change] [--accept-stored-text] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]` | Supported (S16) |
| Compose and send a new request (`request.compose`) | `xmat compose --url URL \| --request-file FILE \| --raw FILE --target ORIGIN --out DIR [--save-saz] [--allow-raw] [--fix-content-length] [--sequence START-END] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE] [--expand-includes] [--allow-include FILE]... [--empty-body] [--form NAME=VALUE\|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]... [--repeat N] [--parallel N] [--follow-redirects N] [--timeout SECONDS] [--max-response-mib N] [--http-version auto\|1.1\|2] [--connect-to IP:PORT] [--proxy URL] [--client-cert THUMBPRINT] [--allow-client-cert ORIGIN] [--windows-auth] [--allow-windows-auth ORIGIN] [--allow-unsafe-methods] [--allow-origin-change] [--allow-connect-to] [--allow-proxy] [--managed-proxy CAPTURE_ID --allow-managed-proxy]` | Supported (S9) |
| Export requests as cURL scripts for PowerShell 7, without sending them (`request.curl`) | `xmat curl INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR [--include-sensitive] [--device ID] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE] [--expand-includes] [--allow-include FILE]... [--empty-body] [--form NAME=VALUE\|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]... [--unconditional] [--http-version auto\|1.1] [--allow-origin-change] [--accept-stored-text] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]` | Supported (S9) |
| List active desktop capture proxy routes for explicit CLI replay (`request.managed-replay-routes`) | `xmat replay-routes [--instance ID]` | Supported (S9) |
| Replay captured requests, as captured or edited (`request.replay`) | `xmat replay INPUT --request SPEC --out DIR [--save-saz] [--device ID] [--repeat N] [--parallel N] [--unconditional] [--verify] [--verify-diff] [--url URL \| --origin URL] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--body-file FILE] [--expand-includes] [--allow-include FILE]... [--form NAME=VALUE\|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]... [--follow-redirects N] [--timeout SECONDS] [--max-response-mib N] [--http-version auto\|1.1\|2] [--connect-to IP:PORT] [--proxy URL] [--managed-proxy CAPTURE_ID --allow-managed-proxy] [--client-cert THUMBPRINT] [--allow-client-cert ORIGIN] [--windows-auth] [--allow-windows-auth ORIGIN] [--allow-unsafe-methods] [--allow-origin-change] [--allow-connect-to] [--allow-proxy] [--accept-stored-text] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]` | Supported (S9) |
| Save requests as request files, without sending them (`request.save`) | `xmat save-request INPUT --request SPEC \| --request-file FILE \| --url URL --out DIR [--device ID] [--method METHOD] [--header "NAME: VALUE"]... [--remove-header NAME]... [--clear-headers] [--body-file FILE] [--expand-includes] [--allow-include FILE]... [--empty-body] [--form NAME=VALUE\|NAME=@FILE]... [--form-string NAME=VALUE]... [--form-type N=TYPE]... [--unconditional] [--http-version auto\|1.1\|2] [--include-sensitive] [--allow-origin-change] [--accept-stored-text] [--max-input-mib N] [--max-data-mib N] [--max-record-mib N] [--max-records N]` | Supported (S9) |
| List, inspect, recover or clean up headless runs (`run.records`) | (not available yet) | Planned (S4, XMAT-021) |
| Validate a capture script without running it (`script.validate`) | (not available yet) | Planned (S8a, XMAT-021) |
| Report navigation and analysis tabs (`view.analysis-navigation`) | (none) | GUI only. Presentation: moves between report views and tabs |
| Breakpoint setup draft (`view.breakpoints-draft`) | (none) | GUI only. Presentation: discards setup changes that were never applied; nothing reaches the capture until Apply |
| Capture tab order (`view.capture-tabs`) | (none) | GUI only. Presentation: changes only the order of the capture tabs |
| Capture viewers (`view.capture-viewers`) | (none) | GUI only. Presentation: filters, timeline and the request, response, WebSocket and packet views |
| Comfort view (`view.comfort`) | (none) | GUI only. Presentation: spacing only |
| Composer history (`view.composer-history`) | (none) | GUI only. Presentation: session-only navigation over rows already in the Replays tab; sends go through request.replay, and headless runs keep no session |
| Control templates (`view.controls`) | (none) | GUI only. Presentation: scroll bar commands inside control templates, and the text menu's Cut, Copy, Paste and Select all |
| Display language (`view.language`) | (none) | GUI only. Presentation: the command line emits stable codes and English diagnostics |
| New look switch (`view.look`) | (none) | GUI only. Presentation: switches between the redesigned and the original appearance |
| Main window (`view.main-window`) | (none) | GUI only. Presentation: hosts the GUI adapters of every capability |
| Messages and questions (`view.messages`) | (none) | GUI only. Presentation: shows the messages and questions of other capabilities' GUI adapters |
| Preferences window (`view.preferences-editor`) | (none) | GUI only. Presentation: edits saved GUI preferences; headless runs take per-run options instead |
| Script editor (`view.script-editor`) | (none) | GUI only. Presentation: editor buffer, save, revert and error navigation; headless scripts are files |
| SQL editor and immutable result views (`view.sql-workspace`) | (none) | GUI only. Presentation: document buffers, completion, history, paging and typed value inspection |
| Appearance themes (`view.theme`) | (none) | GUI only. Presentation: colors only |
| What's new (`view.whats-new`) | (none) | GUI only. Presentation: describes the new look's changes |
| Choose the PC address a console sends traffic to (`xbox.source-address`) | (not available yet) | Planned (S7, XMAT-021) |
<!-- xmat-capabilities:end -->
