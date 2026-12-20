# Web proxy

[Back to README](../README.md) | [Getting started](getting-started.md)

Capture and inspect web requests, responses, and WebSocket messages from a device.
XMAT automates the console proxy setup traditionally described under "Fiddler" in
the GDK documentation.

The toolbar below the selected capture tab spans the traffic and inspector panes.
**Start/Stop Capture**, **Analyze Capture**, and **Clear Capture** apply to that
capture, not to the individual pane or every open capture tab. Pane dividers appear
on hover, while dragging, or when keyboard-focused; their wider grab areas remain
available when the lines are hidden.

## Prerequisites

Check the [device requirements](../README.md#requirements) and start XMAT.
An Xbox kit must be reachable and ready for the reboots required when enabling or
disabling proxying. Generic devices must support a certificate and manual proxy settings.

## Add a device

1. Click the **+** tab and choose a device and the web proxy capture method.
2. Select **Default Xbox console** to use the designated default console without
   entering its IP address, or **Xbox console by address** to enter it.
3. Click **Add capture**. A new device/capture tab opens with an empty connections list.

![Xbox development kit before proxying is enabled](../ReadmeImages/1.png)

The kit shown above runs the June 2021 recovery and is set to the Dev Home experience.

![Adding the default console for web proxy capture](../ReadmeImages/2.png)

### Automatic proxy ports

Open **Edit > Preferences > Web Proxy** to change the available automatic proxy ports.
The example below uses port 8080.

![Web Proxy preferences showing the available proxy ports](../ReadmeImages/3.png)

Changing the automatic range does not change an existing device session's assigned
port or free its reservation. Each open capture keeps its port reserved even while
stopped and after remembered devices are restored.

Only one managed proxy endpoint is supported per device. Adding a known device
selects its existing tab rather than creating a second proxy session. A separate
Network Trace capture and read-only imported captures are still supported.

## Enable console proxying

1. Select the console's capture tab.
2. Make sure the kit is ready to reboot, then click **Enable Xbox Proxy**.
3. Wait for the console to restart, then generate web traffic from an app.

**Warning:** enabling proxying reboots the kit and starts the local proxy immediately.
Proxy settings persist across console reboots and XMAT restarts until you explicitly
disable them.

![Enabling Xbox proxying from the capture toolbar](../ReadmeImages/4.png)

The console's "Fiddler enabled" notification indicates successful proxy setup even
though Fiddler itself is not running.

![Console notification confirming that proxying is enabled](../ReadmeImages/5.png)

**Expected result:** connections populate the capture's connections list.

![Proxied web traffic in the connections list](../ReadmeImages/6.png)

**Stop Capture** stops only the local listener; it does not disable or reboot the
console. **Disable Xbox Proxy** remains available while capture is stopped or after
a failed start, so clearing stale console settings does not require starting a listener.

### Check device settings

**Check Proxy Status** reports the Xbox endpoint instead of treating any nonempty
proxy host as a match. Re-enabling a verified matching endpoint does not rewrite
settings or request another reboot. A different existing endpoint is not overwritten
automatically.

This action is not available for Local PC captures. Generic/manual devices offer
**Proxy Setup Details**, which displays connection instructions rather than querying
device state.

If endpoint verification fails, see [Xbox proxy recovery](troubleshooting.md#xbox-proxy-recovery).

## Change a proxy port

1. Select the device's existing tab and stop capture.
2. Choose **Actions > Change Proxy Port**.
3. Choose an unassigned port from **1 through 65535**. It may be outside the automatic
   range in Preferences.
4. Choose when to apply the change:

| Choice | Behavior |
|---|---|
| **Apply now** | Starts the replacement listener before changing device settings. Xbox proxying is disabled/re-enabled with the required restarts; the console may reboot twice. The popup explains this before consent. Other devices remain stoppable during restarts. |
| **Later** | Saves a pending replacement without changing the device or current assigned port. Both ports stay protected, including after XMAT restarts. Starting/enabling the capture offers the change again; **Discard pending change** keeps the current port. |
| **Cancel** | Closes the popup without accepting a new selection. |

Capture history, filters, and selection are retained. The bottom status bar shows
the selected capture's running/stopped state, assigned port, and pending-change or
device-configuration details. Endpoint confirmation is separate from local capture
activity, so stopping capture does not leave a message claiming it is still running.

**Warning:** canceling an apply prevents later steps, but a console reboot or SDK
operation already requested cannot be undone. An in-flight mutation must settle.

XMAT reports binding, saving, or configuration failures and preserves assignments
needed for recovery rather than silently substituting ports. Once a replacement is
saved and the device may be using it, uncertain activation does not automatically
tear down its listener or revert to the old port. For Xbox, use **Check Proxy Status**
before retrying, stopping, or disabling.

For generic/manual devices, XMAT cannot edit settings remotely. Stop the device/app
using the old endpoint, confirm that in the popup, then update its settings to the
new endpoint shown by XMAT. Different apps can use independently configured generic
listeners, but two global proxy endpoints do not duplicate the same device traffic.

## Native HTTP/3 capture

On a QUIC-capable PC, starting a web proxy capture also opens **UDP on the same numeric port** as the
existing TCP proxy. HTTP/1.1 and HTTP/2 continue to use the TCP listener. Native HTTP/3 requires
Windows 11 or Windows Server 2022 or later, .NET's QUIC support, and UDP connectivity on both the
client-to-XMAT and XMAT-to-origin legs. See Microsoft's [QUIC prerequisites](https://learn.microsoft.com/dotnet/fundamentals/networking/quic/quic-overview#platform-dependencies).
If QUIC is unavailable, XMAT logs a warning and keeps TCP capture available. An occupied UDP port on
a supported PC is a startup error: XMAT rolls back the listener rather than claiming HTTP/3 is running.

**A system HTTP proxy setting or Enable Xbox Proxy alone does not route QUIC through XMAT.**
The client must explicitly connect QUIC to XMAT's address and UDP port while preserving the actual
origin's HTTPS authority (including its port) and TLS server name (SNI). The client must trust the
capture's signing certificate. XMAT does not configure UDP routing, firewall rules, or certificate
trust for this transport; a client that cannot preserve those origin values cannot use native capture.

For example, with a capture on `127.0.0.1:8888`, an HTTP/3-capable curl build can route a request to
XMAT without changing its destination authority:

```powershell
curl.exe --http3-only --noproxy "*" --connect-to "example.com:443:127.0.0.1:8888" --cacert .\xmat-root.pem https://example.com/
```

Use the **public CA certificate in PEM format** for `xmat-root.pem`, matching the CA used by this
capture; never give curl the private signing key. The origin must actually serve HTTP/3. Check
`curl.exe --version` for HTTP/3 support; not every Windows curl build includes it. See the
[curl HTTP/3 guide](https://curl.se/docs/http3.html). For another client PC, replace `127.0.0.1` with
XMAT's reachable address and independently permit the required UDP traffic.

Requests reuse the shared capture, request/response script, body-limit, streaming, save, and analysis
pipeline. The origin leg also uses **HTTP/3 only**: a TCP-only origin produces a captured `502`, not
a silent downgrade. Origin `Alt-Svc` headers remain in the capture but are removed from forwarded
responses so they cannot redirect subsequent requests around the configured capture endpoint.
Other application routing decisions still need to keep targeting XMAT.

Each QUIC connection is restricted to its TLS host and one origin port; a mismatched authority receives
`421`. Missing SNI and bypassed hosts are rejected rather than decrypted or passed through an opaque
QUIC tunnel. Existing SSL policies and live policy rechecks apply. Native QUIC process ownership is
unresolved; process filters do not identify a UDP process. **Native QUIC is not network-shaped**, even
when a shaping profile is selected. MASQUE, WebTransport, HTTP/3 WebSocket upgrades, transparent UDP
interception, and HTTP/3 composer/replay selection are not included.

The [foreground CLI capture](cli.md#foreground-proxy-capture) uses the same native transport when an
explicit `--root-pfx` is supplied; no GUI is required.

## Per-capture upstream gateway

Choose **Upstream gateway…** in a stopped, writable capture tab to leave its egress **Direct** or route it through one
explicit `http://HOST:PORT` or `https://HOST:PORT` gateway. This is a per-capture setting in
`app-settings.json`; it is not saved in `.xmatcap` or `.saz` files, and reopening traffic never restores or activates
networking. Changing it does not start, stop or rebind the capture.

Gateway mode is isolated by construction:

- XMAT never changes Windows or WinHTTP proxy settings, PAC/WPAD, DNS, routes, environment variables, trust stores,
  firewall settings or a device's proxy configuration.
- HTTP, intercepted HTTPS, WS/WSS and TLS-bypass (opaque) CONNECT all use the same run-owned gateway transport.
  Clear HTTP/1.x and `ws://` upgrades carried inside an inspected CONNECT use it too. TLS bypass skips XMAT
  inspection, **not** the gateway.
- An inspected CONNECT sends its `200` before one bounded TLS-versus-clear decision. If the private inspection listener
  then fails, XMAT closes the connection rather than sending another response. Only a bypassed Upstream CONNECT whose
  authority cannot be represented canonically receives `400` before that `200`; an inspected TLS CONNECT still receives
  `200`. Once a clear inner HTTP request arrives, an invalid authority or Host receives `400`, while a non-HTTP scheme
  or an authority mismatch receives `421`, in both Direct and Upstream modes. Direct bypass retains its established
  raw-host and `200`-before-origin-connect behavior.
- Direct CONNECT success initially carries `FiddlerGateway: Direct` before response policy runs, so a script can remove
  it. Upstream omits that field; XMAT never reads it back as routing provenance.
- A gateway failure never retries Direct. Connection, authentication, TLS and tunnel refusal produce a local `502`;
  the 1–60 second gateway connection/TLS-handshake deadline produces `504`, the 64-active-exchange limit produces
  `503`, and a detected loop produces `508`. The configured deadline does not bound a gateway response wait; that
  remains the shared `HttpClient` timeout, matching Direct. If response headers are already committed, XMAT closes
  that stream or connection instead of inventing another response. A failure says only what XMAT observed; it does
  not prove that the gateway or origin received nothing. The gateway, the origin, or the connection between them may
  be the cause.
- AutoResponder replies, block-list rejections and other local answers contact neither the gateway nor the origin.
  No application request is automatically retried.
- Before forwarding HTTP/1.1 or WebSocket requests, both Direct and Upstream routes remove hop-by-hop fields,
  `Proxy-Authorization`, and fields nominated by `Connection`. The captured incoming request remains unchanged, and a
  supplied WebSocket `Origin` remains end-to-end. When an origin refuses a WebSocket upgrade, safe response headers,
  including `Origin`, are relayed without unavailable body metadata. On the private HTTP/1.1 listeners, XMAT observes
  and verifies each bounded raw request head before Kestrel normalization so every wire-level `Connection` nomination
  remains effective; a missing or divergent observation closes the connection before egress. The observer otherwise
  follows Kestrel's accepted HTTP/1.x wire syntax. The deliberate compatibility exceptions are XMAT's documented
  authority and resource limits and ambiguous framing: an intercepted request carrying both `Transfer-Encoding` and
  `Content-Length` is closed without egress. Before an upgrade decision, at most **40,964 bytes** are retained; excess
  pipelined HTTP is refused if the upgrade is declined, while a successful WebSocket upgrade becomes opaque. A
  connection can queue at most **3,276** observed heads under the default 128 MiB budget.
- Existing shaping remains on the client-to-XMAT leg; XMAT does not claim to shape or measure the gateway leg.
- Gateway mode disables native HTTP/3. It also cannot publish a managed replay route or arm Exact loopback URL or a
  loopback-only Match rule. These are explicit compatibility gates, not permission to route either feature Direct.

An HTTPS gateway and an intercepted HTTPS origin use normal Windows chain and hostname validation in gateway mode.
Legacy Direct captures retain XMAT's existing permissive origin-certificate behavior in this layer. Opaque CONNECT
leaves origin TLS validation to the client. Basic gateway authentication is available only through an HTTPS gateway.
**Add…** stores an immutable endpoint-bound credential under the current Windows user using DPAPI and owner-only local
storage in `%LOCALAPPDATA%\Microsoft\Xbox Multiplayer Analysis Tool\GatewayCredentials`; rotation creates another
reference. Local application data is intentional because DPAPI CurrentUser ciphertext is not portable between
machines. User names and passwords never enter capture settings, traffic logs, CLI arguments, MCP messages or
provenance.

The configured endpoint, credential material and timeout are frozen when a run starts. Missing or unusable credentials
and malformed saved configuration block listener startup rather than becoming anonymous or Direct. The gateway is
resolved before connection, the connection callback independently permits only that endpoint, local XMAT listener
cycles and a gateway targeting itself are refused, and a bounded per-run `Via` marker detects returned requests. A gateway can
still conceal external topology, so deadlines and the exchange bound remain safety limits.

Every proxy port reserved by an open XMAT capture is ineligible as a gateway endpoint, even while that capture is
stopped. This conservative rule can reject an acyclic chain between captures in the same XMAT process; the rejection
does not establish that an actual routing cycle exists.

Gateway diagnostics use data-free codes such as `gateway.connect`, `gateway.authentication`, `gateway.tls`,
`gateway.refused`, `gateway.deadline`, `gateway.capacity`, `gateway.loop`, `gateway.response` and `gateway.stream`;
exception text and authentication challenges are not logged as those diagnostics.
Only TLS intercepted-tunnel failures—opening the private TLS connection or writing its first byte—raise the
SSL-failure event; cancellation and cleartext HTTP/1.x or `ws://` failures do not.

Each captured request records only **Unknown**, **NotForwarded**, **Direct** or **Upstream**. The value describes the
attempted/used route, not guaranteed delivery. It contains no endpoint or credential reference and is preserved by
native capture and ordinary or sanitized SAZ export. Historical missing or malformed values read as **Unknown**.

The foreground command has the equivalent `--upstream-proxy URL`, optional `--upstream-credential ID`, and
`--gateway-timeout-seconds N` options. `xmat gateway get|set` changes an existing local Agent Access capture with its
exact revision and explicit `--accept`; it never enables policy or launches a host.

## Network shaping

Choose **Network Shaping** in a capture tab to limit download/upload bandwidth and add latency or jitter.
Changes apply to open connections without restarting capture. The toolbar always shows the current mode.
Rates use decimal kbps (1000 bits/second); **0 means unlimited**. Latency is **added round-trip time**:
half is applied in each direction. Jitter is a bounded RTT variation, not packet reordering.

| Preset | Download | Upload | Added RTT |
|---|---:|---:|---:|
| min | 192 kbps | 192 kbps | 75 ms |
| avg | 1000 kbps | 700 kbps | 50 ms |
| exc | 35000 kbps | 10000 kbps | 30 ms |

These names approximate the bandwidth/latency portions of xbstress presets, **not their packet loss**.
Custom values support 0-1000000 kbps, 0-10000 ms RTT, and jitter no greater than the RTT.
Bandwidth is shared across all connections using that capture's listener, independently per direction.
It is not a separate allowance for every HTTP request or device; use separate listeners when separate budgets
are required. The pacer allows up to about 50 ms of burst credit to absorb timer scheduling delays.

Only the **client-to-XMAT leg** is shaped: HTTP/1.1, intercepted HTTPS including HTTP/2, opaque bypass tunnels
and proxied WebSockets. CONNECT and TLS handshakes also incur latency. XMAT-to-origin traffic is not shaped.
Native HTTP/3 uses UDP and is excluded from all shaping modes, including Broken and Disconnect.
Timestamped queues pipeline latency rather than adding a delay to every sequential read. Each connection
direction keeps a private 64 KiB chunk reserve, so a stalled peer cannot block other connections. Only shaped
connections borrow extra chunks, without waiting, from a 4 MiB pool shared per listener to pipeline latency.
Pipe buffers are separate. Backpressure applies when queues fill.
Disabling shaping wakes waiting transfers and removes pacing/latency from subsequent slices.

[Streamed responses](#streaming-and-large-responses) are shaped as they arrive, without waiting for the
response to finish. The capture prefix limit bounds only the recorded copy; all forwarded bytes use the
shared bandwidth budget, including bytes beyond that prefix.

**Broken** rejects new proxy connections; existing connections continue without shaping. **Disconnect** also
aborts existing proxy connections and rejects new ones until another mode is selected. Neither mode disconnects
the console's network link. UDP, game/peer traffic, traffic outside the explicit proxy, and true packet loss,
corruption, duplication or reordering are not simulated. Use xbstress on a supported development kit or a
separately configured network emulator when those conditions are required.

The default total upload deadline remains **120 seconds**. Slow uploads can exceed it: a 32 MiB body takes
about 1398 seconds at 192 kbps before contention. Stop capture to explicitly set the total deadline to
**1-1800 seconds** in the dialog or use `--body-timeout-seconds` in the CLI. The **30-second inactivity guard**,
32 MiB body limit and 128 MiB aggregate request-buffer budget remain unchanged. Title and server deadlines
are independent. XMAT warns when a maximum-size upload at the configured uplink would exceed the total deadline;
parallel uploads share the bandwidth and can take longer. No deadline is automatically relaxed.

Native captures record profiles and timestamped changes. SAZ export adds an XMAT-specific
`xmat/network-shaping.json` manifest and session flags; sanitized exports retain the same identifier-free history.
Export includes history only for devices whose rows are actually written. Analysis displays a warning because
timing and rate findings can be affected, and CLI summaries include `networkShaping`. The desktop report links to
the recorded history even if you turned shaping off before saving the capture. Importing a capture **never
turns shaping on**. A SAZ combining several listeners retains anonymous histories, not identifying device labels;
other SAZ tools may ignore or discard this extension. History is capped at 4096 changes per live controller; at
the cap, new shaping or Broken changes are refused, but Disconnect and then Off are still accepted and recorded.
Clearing captured data also clears imported/past history, but keeps the currently selected shaping condition
as the start of the new history. An explicit nondefault upload deadline is recorded even when shaping is off.
Changing the upload deadline starts a new history entry, so traffic captured earlier keeps its original deadline.
A capture keeps at most 64 such entries and 16384 changes in total; a change that would exceed either limit is
refused with a message to clear the capture first, and the current condition stays in effect. One Fiddler archive or
analysis holds the histories of all its devices together, within the same limits and 4 MiB: a SAZ export of devices
whose histories together exceed them is refused (`export.input.limit`), and analysis omits them, adding the warning
`analysis.network-shaping.omitted` to `analysis.network-shaped`. Export or analyze one device at a time (`--device`)
to keep them.

Development kits and PC applications must already route their traffic to the explicit proxy. This does not add
a proxy-routing facility to consumer retail consoles or shape an entire RETAIL network connection. Exact
XR-074-05/06 procedures and the required meaning of RETAIL still need confirmation from the certification owner;
these controls are not a claim that those unpublished cases have been satisfied.

The [foreground CLI command and timed JSON schedules](cli.md#foreground-proxy-capture) provide the same core
without changing system settings or requiring a driver.
Developers extending this feature can use the [maintainer guide](network-shaping-design.md).

## Breakpoints

Breakpoints pause matched HTTP traffic until you let it continue or answer it yourself. **Exact loopback URL**
retains one loopback-IP URL and one stage. **Match rule** adds a shared URL/method matcher, optional final-response
status filter, explicit per-capture authorization, request-then-response chaining and snapshot bulk decisions.
Either mode can edit a paused message before releasing it. Streaming responses, opaque tunnels, WebSockets and native
HTTP/3 are excluded.

Only live captures of a generic proxy device can pause traffic. Set them up on the capture's **Breakpoints** tab
while the capture is stopped:

- **Listen on this PC only (127.0.0.1)** makes the capture's proxy listen on 127.0.0.1 from its next start, so only
  programs on this PC can use it. A capture that pauses traffic always listens this way.
- **Pause matching traffic from the next toolbar Start** can use **Exact loopback URL**: one exact `http` or `https`
  URL on a loopback IP address, without credentials, a query or a fragment, such as
  `http://127.0.0.1:8000/sample`. Every method except CONNECT matches. Other URLs follow normal capture policy.
- Choosing a **Match rule** option under **Pause** shares one matcher across the selected stages. Choose URL
  pattern, exact, contains, does-not-contain or bounded non-backtracking regular expression matching and comparison.
  Choose method or `*`, Request, Mock response and/or Forwarded response, optional final response statuses from 200
  through 599, and scope. Exact matches may include queries but reject credentials and fragments.
- Leave **Any HTTP origin** cleared to match literal loopback IP origins only. This never resolves DNS, so `localhost`
  is not a literal loopback origin. Selecting it is an explicit per-capture authorization for HTTP(S) origins
  including DNS names. The capture's proxy still listens on 127.0.0.1 only.
- **Pause** chooses what waits:
  - **Exact loopback URL: requests, before XMAT forwards them**, and only those that policy and AutoResponder would
    forward. For a Match rule, **Request** runs before AutoResponder.
  - **Exact loopback URL: forwarded responses, before the client gets them**. The request has **already been sent**
    to the origin or upstream gateway; this does not prove that the origin received it. The Match rule check box is
    **Forwarded response**.
  - **Exact loopback URL: AutoResponder mock responses, before the client gets them**, including a configured local
    404. The origin is not contacted. The Match rule check box is **Mock response**. A Match rule can chain one
    request pause and one actual mock or forwarded-response pause for the same exchange; it never pauses both
    response sources.

Nothing changes until you choose **Apply**, and **Revert** discards your changes. A Start with changes that are not
applied, including one that applies a port change, leaves the capture stopped until you apply or revert them.

When the applied setup pauses traffic, the toolbar's **Start Capture** reads **Start with Breakpoints**, and that start
arms it. Only the toolbar's Start arms breakpoints: starts through Agent Access or that apply a port change run without
them, so while a port change is pending the button keeps its usual label. A setup that cannot be armed leaves the
capture stopped. While a capture is armed, its toolbar and its tab's name say so and how many requests are paused, so
a pause shows whichever tab is open.

Each pause is a row of **Paused requests**: its request number, stage, method, body size and time left. A chained
exchange gets a fresh decision ID and a fresh 30-second limit at each of its at most two pauses. Select a row, then:

- **Resume** lets it continue unchanged: a paused request goes to the origin once, and a paused response goes to the
  client. Its row in the capture list shows the result.
- **Abort** answers it with `403`. A paused request is not forwarded, and a paused mock response is replaced without
  contacting the origin. A paused forwarded response is replaced with an empty `403`, but **the request was already
  sent to the origin or upstream gateway; abort does not undo earlier effects**.
- **Show request** selects its request in the capture list and shows it on **Request/Response**; a paused response
  shows there only once XMAT sends a response. When the list's filters or search hide the request, XMAT says so and
  leaves them as they are.
- **Resume all** and **Abort all** freeze the currently shown generation and exact pending IDs, then report accepted
  and skipped counts. Pauses admitted afterward, including a chained response pause admitted after a request resumes,
  are not included. Expired and already-decided items are skipped truthfully; cancelling before commit changes
  nothing.

XMAT answers a pause that waits 30 seconds with `504`. At 50 paused requests or 32 MiB of paused messages, it answers
further matches with `503` rather than forwarding them; with 50 paused, the tab says it holds no more. The capture
records these answers, and aborts, as XMAT's own.

Stopping the capture closes every pause without a response: paused requests are never forwarded, and paused responses
never reach the client although their request was already sent to the origin or upstream gateway. When a capture ends,
paused requests are closed without a response; some clients retry them. Treat a resent request as a new one. When
XMAT can no longer show the paused requests, it revokes the breakpoints: until the capture stops, traffic that would
pause is closed without a response, and at the forwarded-response stage each request was already sent.

An upstream gateway keeps Exact loopback URL and loopback-only Match rules ineligible. Apply a Match rule with
**Any HTTP origin** selected to authorize arming. XMAT matches the requested origin, never the gateway endpoint.
The toolbar does not silently start unarmed when a pausing setup is ineligible; it refuses before opening a listener.

Select **Edit and release** to open the paused message as a prefilled strict JSON patch. Edit it, then choose
**Edit and release** again. Method and target changes are available at Match rule request pauses, which run before
AutoResponder; Exact loopback URL request pauses refuse them. Method or origin changes require explicit confirmation;
origin changes strip credentials and revalidate listener, scope, block, bypass, gateway and managed-replay policy.
HTTP/2 client responses do not expose a reason field. Edits cannot change whether the client's response has a body:
XMAT refuses method changes to or from HEAD, a body for a response that has none, and status changes to, from or
between 204, 205 and 304. It refuses any trailer patch when the client or the response uses HTTP/1.0. An edited
target must be an absolute http or https URL, not an IPv6 address with a zone identifier, and Host follows it. A
request paused on its way to such an address can be resumed or aborted but not edited. A
body whose Base64 text is longer than 1 MiB characters is not shown in the patch and is kept unless you choose
**Replace body from file**; the replacement takes its Content-Type and Content-Encoding from the edited headers.
Invalid edits leave the pause and capture row unchanged.
Successful edits become the capture row's effective request or response; the immutable original and effective forms
are stored as edit evidence, and framing is regenerated from the edited body. The row is marked as edited when XMAT
writes an edited response, or when an edited request gets an ordinary origin or gateway reply; a later local reply,
such as a mock or an aborted pause, keeps its own classification.

[`xmat capture`](cli.md) pauses the same traffic in a local terminal with `--break-request URL`,
`--break-origin-response URL`, or `--break-mock-response URL` with `--autoresponder RULES_FILE` (also `--rules`), and the person at
the terminal types each decision, including edits from a patch file. [Agent Access](agent-access.md) only observes:
`xmat_get_breakpoints` reports the state, the stages it pauses at and the pending pauses with each one's stage and
egress, and no tool resumes, aborts, edits or arms them.

## Mock responses with AutoResponder

In a live web capture, open **AutoResponder** to apply a per-rule action to matching
HTTP requests without contacting the origin. Choose **Respond** to send the configured
status, optional headers and body; **Drop** closes without a response; **Reset** resets
the HTTP/1 connection or the matching HTTP/2 stream. Choose how the rule matches URLs under **Match**:
a URL pattern (an absolute HTTP or HTTPS URL where `*` matches any sequence), an exact URL, text that the URL
contains or does not contain, or a regular expression. Then enter a method or `*` and a delay in milliseconds,
and choose **Add rule**. Rules are checked in list order and the first turned-on rule that matches wins.
URL patterns and exact URLs ignore the case of the scheme and host, not of the path. Contains and does-not-contain
rules created in XMAT compare text exactly (ordinal); FARX plain and `NOT:` imports are explicitly labeled
case-insensitive and retain that comparison when edited without changing match mode. Regular expressions are
case-sensitive unless they use an inline option such
as `(?i)`; both see the URL with its scheme and host in lower case. Each rule's check box turns that rule on or off;
clear **Enable AutoResponder rules** to forward every request normally without changing the rules.
**Answer requests that no rule matches with a local 404** stops unmatched requests from reaching their servers
(see `unmatched` below). While rules apply, the tab's name says how many are turned on and whether unmatched
requests get a 404.

The list shows what each rule does. Select one or more rules: **Move up** and **Move down** (or Alt+Up and Alt+Down)
change the order, Space turns them on or off, and **Remove** (or Delete) removes them, after asking when there are
several. **Update selected** replaces the one selected rule without changing its position or its turned-on state.

The starter scenarios fill the editor with a 429 throttling response, 401
authentication failure with a `Basic realm="XMAT"` challenge, 503 service failure, or a 200 response delayed by five
seconds. Adjust the fields before adding the rule. A delay can trigger a client's
timeout but does not itself simulate a disconnect. **Use selected response** starts a new draft for
the captured method and exact URL. Review the URL, headers (especially `Set-Cookie`)
and body before choosing **Add rule**. Incomplete, omitted, truncated, transfer-encoded
or trailer-bearing responses cannot be copied. **Load body file** loads bytes as Base64, so binary bodies
are preserved. Content-Length and connection-specific headers are managed by XMAT.

To make rules from captured sessions, as Fiddler does, select up to 128 sessions and choose
**Create AutoResponder rules** (**rule** for one session) from their context menu, or drag them onto the tab's list of
rules. Each session becomes a rule, turned off, that answers its exact method and URL with the recorded response; review
the URL, headers and body for private data before you turn it on. Sessions without a complete response of at most
1 MiB that can be copied are left out and counted. The new rules are added after the last rule together, or none of
them when that would pass 128 rules. Read-only captures take no rules. A drag of more than 128 sessions is refused, and
the tab says why. When the rules no longer fit in a rule file of 4 MiB, the tab says that **Save rules** cannot save
them; the rules stay as they are.
To drag several sessions, press on one of the selected sessions and drag it; pressing and releasing it without a
drag selects it alone.

**Test the rules** shows which rule would answer a method and URL, or the selected session's, from the rules in the
list as if they were enabled, and says so when they are not. Request scripts, the block list and the server take no
part, and nothing is sent: it reports what `xmat autoresponder test` and Agent Access report for the same rules.

To find out which existing rules would match archived requests, run `xmat autoresponder test RULES_FILE --saz INPUT.saz`.
It prints match indices, actions and predicted statuses, never the URLs, headers or bodies. It neither replays the requests nor creates rules.
To create rule drafts from the archived **responses** instead, run `xmat autoresponder import-saz INPUT.saz`.
It reports only a count. Add `--out FILE --include-sensitive` to save a new private
JSON file containing the exact URLs and response content, not request headers or bodies.
The files are not sanitized: review before sharing, and explicitly set `enabled: true`
only on the rules you want to use. No rule is activated by import. Sessions retain
archive frame order; if any session cannot be converted, no output is written.
Limits: 128 sessions, 8 MiB each for the archive and total expanded data, 2 MiB per entry,
1 MiB per response body, and 4 MiB for the resulting JSON.

Rules apply per capture, run after request scripts and the block list, and do not
apply to bypassed TLS connections or WebSocket upgrades. Mock responses are recorded
in the capture; response scripts do not run on them. Captures distinguish a response
created by an AutoResponder rule (including its rule ID) from a generic proxy-generated
response, and the capture list labels each beside its status (see
[Inspect requests and responses](#inspect-requests-and-responses)). Drop and Reset are
recorded as intervention provenance without fabricating a response status, body or
response timestamp. Terminal actions are exercised for
intercepted HTTP/1.1 and HTTP/2; no HTTP/3 Drop/Reset behavior is guaranteed.
Older captures without this metadata remain unknown rather than being
classified as ordinary origin responses. Rules are not saved with captures
or active after restarting XMAT: use **Save rules** and **Load rules** to reuse them.
**Save rules** asks for a file name, then whether to save every rule's URL, response headers and body, No by default,
for every save. It saves the rules and the unmatched request policy as they were when you chose it, like a request
file: privately, only on a local NTFS drive, and never in place of another file, so choose a new filename. Closing
XMAT while it saves stops the save; a file that was already saved by then stays saved.
Choose a `.farx` name to export for Fiddler Classic. Before the sensitive-data question, XMAT shows a conversion
review with direct, compatibility-limit and preserved-unsupported counts. A native matcher that FARX cannot express
without weakening blocks publication instead of disappearing. The FARX master switch is always off.
Legacy-glob export uses the native matcher's own authority/default-port and missing-slash normalization to generate
an equivalent bounded FARX regex; a result outside that proven subset is reported unsupported.
Executable `Contains`, `Not` and `Exact` patterns with outer whitespace are not trimmed on export: publication is
blocked. An ordinal exact pattern must already equal its canonical absolute URL.
Saved rule files are not sanitized: they can contain credentials, cookies and other sensitive headers and bodies,
including preserved opaque source metadata, so review them before sharing. XMAT has no sanitized rule-template export, and a sanitized SAZ export doesn't cover
rule files.
Bodies are limited to 1 MiB, rule files to 4 MiB, and each set to 128 rules. **Load rules** reads a file from a
local drive, not a network share or a link, and asks before it replaces the rules and the unmatched request policy.
The picker also accepts Fiddler `.farx` files and shows one conversion review before replacement. Plain and `NOT:`
rules keep Fiddler's case-insensitive comparison, while `EXACT:` remains literal and case-sensitive.
An `EXACT:` literal that differs from its canonical HTTP URL stays opaque, because an enabled native conversion could
never match that literal.
FARX import trims outer whitespace, including CR/LF, from its parsing copy of the whole `Match` and records
`farx.note.match-trimmed`, while preserving the original attribute. It then extracts `NOT:` without trimming that
operand again, so leading operand spaces survive and outer trailing space does not. CR/LF left inside the trimmed
copy makes that entry opaque and non-executable; other valid entries still import. A source-enabled opaque entry
remains subject to unresolved-entry preview and activation gating. A native Not with trailing operand whitespace is
not exportable.
Embedded responses preserve body bytes and repeated-header order after connection framing is removed; HEAD sends no body.
An isolated nonzero HEAD/304 representation length without the corresponding body stays opaque rather than becoming zero.
Non-identity or malformed `Transfer-Encoding` stays opaque; XMAT never guesses that FARX body bytes are chunk-framed.
Fixed redirects and status-only actions import as disabled approximations. File/URL actions, substitutions, non-final
actions, non-identity content encodings and newer encoded rules remain disabled opaque records for later re-export,
not executable placeholder rules. XMAT never opens a referenced action path or URL.
An unreviewed native version 4 file carrying FARX preservation metadata gets the same review.
Fiddler's `AcceptAllConnects` value is retained only as source metadata: XMAT never applies it, and FARX export writes it false.
Rebuilding a converted rule keeps its comment and embedded-response description. A stored latency from
`UseLatency=false` stays inactive; if another rule requires `UseLatency=true`, XMAT omits that stale latency and reports
`farx.export.inactive-latency-lost` rather than activating it.
It then turns **Enable AutoResponder rules** off, so loaded rules answer nothing until you review them and enable them;
each rule keeps its own turned-on state. If you leave the tab or switch captures while **Load rules** reads the file,
it stops without asking and changes nothing.
Before review, a source-enabled approximation or unsupported entry makes previews indeterminate and prevents
unattended CLI capture activation. Accepting the GUI conversion review marks that imported set reviewed; approximations
stay disabled and opaque entries remain non-executable. Export consent is not conversion review.

For headless foreground capture, pass the saved rules with
`xmat capture --port PORT --duration-seconds SECONDS --out FILE.xmatcap --autoresponder RULES_FILE`
(or `--rules RULES_FILE`).
The file is validated and staged before the listener starts. The CLI uses the shared matcher and records mock
responses, but does not load GUI scripts or GUI policy state; TLS rules apply only when the explicit CA supplied
with `--root-pfx` is trusted by the client and XMAT can intercept the connection.

Rule files written by this version use format version 4. Every v4 rule requires `matchComparison`:

- `LegacyGlob` and `Regex` allow only `Native`.
- `Exact` allows `Native` (canonical absolute URL) or `Ordinal` (literal, case-sensitive FARX exact text).
- `Contains` and `Not` allow `Native`, `Ordinal` or `OrdinalIgnoreCase`.

Versions 1 through 3 remain readable and imply `Native`; version 1 loads as ordered legacy-glob rules. Method
matching is case-insensitive in every mode. URL path and query text remain case-sensitive unless the rule explicitly
uses `OrdinalIgnoreCase`. Regex patterns are limited to 512 characters and unsupported constructs are rejected.
When the editor updates a rule, its ID and turned-on state are preserved.

The optional `farx` object preserves source state and ordered FARX attributes without making opaque entries executable.
`entries` use zero-based `originalIndex`; a converted or approximated entry names its native `ruleId` and a 64-digit
semantic `fingerprint`, while an unsupported entry has both values null. Optional `noteCode` records a normalization
without changing the entry's disposition or primary reason. `reviewed: false` means a source-enabled
approximated or unsupported entry is unresolved: preview is indeterminate and unattended capture activation is
blocked. Only accepting the GUI conversion review writes `reviewed: true`; export consent does not. Approximations
remain disabled until individually enabled, and unsupported entries can never be enabled. XMAT generates the
fingerprint; the all-zero value below is illustrative.

```json
{
  "version": 4,
  "unmatched": "passthrough",
  "rules": [
    {
      "pattern": "example.test/api",
      "method": "GET",
      "status": 0,
      "headers": "",
      "body": "",
      "delayMilliseconds": 0,
      "bodyIsBase64": false,
      "id": "11111111-1111-1111-1111-111111111111",
      "matchMode": "Contains",
      "matchComparison": "OrdinalIgnoreCase",
      "enabled": true,
      "action": "Drop"
    }
  ],
  "farx": {
    "sourceEnabled": true,
    "acceptAllConnects": false,
    "fallthrough": true,
    "useLatency": false,
    "reviewed": false,
    "fiddlerVersion": "6.0.20262.10021",
    "entries": [
      {
        "originalIndex": 0,
        "disposition": "Converted",
        "reasonCode": "farx.converted.drop",
        "ruleId": "11111111-1111-1111-1111-111111111111",
        "fingerprint": "0000000000000000000000000000000000000000000000000000000000000000",
        "match": "example.test/api",
        "action": "*drop",
        "comment": "imported rule",
        "enabled": "true",
        "latency": null,
        "headers": null,
        "body": null,
        "noteCode": null
      },
      {
        "originalIndex": 1,
        "disposition": "Unsupported",
        "reasonCode": "farx.unsupported.nonfinal-action",
        "ruleId": null,
        "fingerprint": null,
        "match": "example.test/pause",
        "action": "*bpu",
        "comment": null,
        "enabled": "true",
        "latency": null,
        "headers": null,
        "body": null,
        "noteCode": null
      }
    ]
  }
}
```

In versions 2 through 4, omit `unmatched` (or use `"unmatched": "passthrough"`) for normal forwarding.
Choose `"unmatched": "local404"` to return an empty 404 for every eligible request with no matching enabled rule,
even when the list is empty. The capture records `auto-responder-miss` rather than a rule ID.
Disabling AutoResponder also disables this policy. It is not a network block list: opaque TLS and WebSockets are unaffected.

To redirect a client, a version 2, 3 or 4 rule can specify `"redirectPath": "/next"` instead of `status`, `headers` and `body`.
XMAT returns a 302 with that same-origin `Location`; it never fetches the destination. A client that follows it
makes a separate request. Use a single leading slash, no fragment and no substitutions. Saving the rule expands
the shorthand into its equivalent status and header. This path restriction applies to the shorthand, not to
custom response headers on ordinary rules.

## Inspect requests and responses

1. Launch an app on the kit, such as the ATG NetRumble sample.
2. Select a connection to view its request and response.
3. Use **Headers** and **Body** to inspect formatted data and the connection details
   to see request time and duration.

![Xbox services sign-in traffic from the ATG NetRumble sample](../ReadmeImages/7.png)

![Headers, body, and timing for a selected connection](../ReadmeImages/8.png)

**Auto Scroll**, beside the timeline modes, is enabled by default to follow incoming connections. Turn it off
to keep a request in view. While a capture runs, a red dot and **Capturing** appear beside it, and the same dot
leads the capture's tab, so the tabs show which captures are running. In a narrow traffic
pane, both move to a line of their own under the modes. Status codes appear when responses arrive.

When XMAT answered or ended a request in the server's place, the request's status is followed by a label in
secondary text, in both looks: **Mock** (an AutoResponder rule), **Unmatched** (the local 404 for requests that no
rule matches), **Proxy** (a response from XMAT's proxy), **Dropped** or **Reset** (an AutoResponder action without a
response), **Aborted**, **Expired**, **Pause limit** or **Revoked** (how a breakpoint's pause ended), **Edited** (a
breakpoint edit), or **Refused** (a managed replay that XMAT answered locally). The status keeps its own meaning, so a
mock's 503 still shows as a problem, and in a narrow column the label shortens before the status does. Hover the
status, or use a screen reader, for what XMAT did in full. A request without a recorded intervention shows no label; in
a capture saved before XMAT recorded them, the tooltip and screen readers say that it isn't known. Sorting, the status
filters, `status:` searches and copying use the HTTP status alone, and the capture file keeps exactly what it recorded.

### Body previews

The **Body** and **JSON** tabs show one preview of the selected request's or
response's body, prepared in the background so that selecting connections stays
responsive; **Preparing the preview...** shows until it is ready, and a preview that is
no longer needed is cancelled. XMAT decodes one `gzip`, `deflate` or Brotli (`br`)
content encoding, reads text in the charset of the `Content-Type` (or a byte order
mark, or else strict UTF-8), and formats JSON when the content type says JSON. Content
that is not text, or that cannot be decoded, is shown as bytes in hexadecimal. A
preview reads at most 16 MiB of the body, decodes at most 4 MiB, and shows at most
256 Ki characters or 4,096 lines, or 4 KiB as bytes. The JSON tree stops at 2,048
nodes or 64 levels, cuts values at 1,024 characters, and expands only the root of a
single document.

A line above the body says what the preview does not show and why, for example that
only its start is shown, that it is shown as bytes, or that the JSON is cut. An empty
body says that it is empty, and a body that XMAT did not keep (see
[Replay requests](#replay-requests)) says so, instead of showing an empty body. Bodies
in the **XMAT Replays** tab, and the composer's response, are shown as the HTTP stack
delivered them: their chunked framing is never removed a second time.

### HAR availability and decoded content

A `.har` import is a read-only diagnostic view, not a reconstruction of wire traffic. HAR response content is already
de-chunked and decompressed by its producer. XMAT records whether each imported body is available, present-empty,
missing or represented only by form parameters, and whether its bytes came from UTF-8 text, HAR base64 or XMAT's
private request-body field. The request and response panes use normalized operational heads so they do not decode a
HAR body twice or pair decoded bytes with stale transfer/content-coding fields. Exact source claims remain only in the
sensitive capture sidecar and do not make a request safe or authoritative to resend.

An imported response with HAR status `0` has no response head or completion time. Page grouping is not shown: XMAT
drops `pages` and `pageref` together and reports that loss. For full import/export behavior and safety limits, see
[HAR 1.2 import and export](capture-files.md#har-12-import-and-export).

### Filter connections

With **New look** on, the search box at the start of the filter row finds requests as
you type. Words find requests whose host or path contains them, and every word must
be found. Terms use the command line's names:

| Term | Finds |
| --- | --- |
| `status:404`, `status:5xx`, `status:none` | A status code, a class with x for any digit, or requests without a status |
| `host:xboxlive`, `host:*.xboxlive.com` | Hosts that contain the text, or that match a pattern as the Block List matches it |
| `method:POST` | A method |
| `process:SampleGame`, `process:4100` | Processes whose name contains the text, or a process ID |

Start a word or term with `-` to hide what it matches, such as `-status:2xx`. Terms
with the same name find any of them, as does a list such as `status:404,429`; terms
with different names must all match. Quotes keep a phrase together. While anything
filters the list, the box shows how many requests are shown, such as **12 of 340**.
**Ctrl+F** moves to the box and **Esc** empties it. Exporting the visible sessions
exports what the search shows.

Use the **Status**, **Host** and **Method** lists to filter by status code, host, or
method. Each lists the values found in the capture. With **New look** on, pick the
values to show: only requests with a picked value show, and with none picked (**All**),
every request shows. A list that filters looks pressed, and its tooltip says what it
shows, such as **Status: 404, 503**; a value that first appears while a list filters
stays hidden. **Clear filters**, between the lists and **Process**, turns every filter
off and empties the search; it is available while anything filters the list. With
**New look** off, check the box beside a list to turn its filter on; only checked
values show, and **\*** checks or clears every value. Filters combine and update as
traffic arrives.
In the list, a 5xx status shows in red with a cross and a 4xx status in amber with a
warning sign, and its row takes a faint wash of that color. **#** and **Status** stay in
place when the list scrolls sideways. With **New look** off, rows with status codes of
400 or higher are colored red.

When the traffic pane is too narrow for the filters, the new look first shows
**Clear filters** as its icon alone, a funnel with a cross, and then folds the filters
into a **Filters** button with a funnel icon. The button opens a list of the same filters, and
a dot on it shows that a filter is on. The list ends with **Clear filters** and
**Process**. The filters return to their row when it is wide enough again. A process
filter's summary stays in view on its line under the button.

![Filtering connections by host](../ReadmeImages/9.png)

![Combining host and status-code filters](../ReadmeImages/10.png)

With **New look** on, every column header other than **#** has an info icon at its
right end. Select it to see how that column's values are spread over the connections
the list shows: the six most common values, largest first, with counts and percentages,
then the rest in one row. The selected connection's value is highlighted. Select a
status, host or method to set that filter to the value, or a process to show only that
process; **Scheme** and **Path** have no filter. While capturing, the counts hold still
while the summary is open; open it again to count new connections. Select the icon
again, press Esc or click outside the summary to close it. Selecting the rest of the
header still sorts the list by that column.

From the keyboard, Tab reaches the header icons as one stop, and Left and Right move
between them. Enter, Space or Alt+Down opens the summary with focus on its first value:
Up and Down move through the values, Enter chooses one, and Esc closes the summary and
returns focus to the icon. Tab from the icons moves on to the list.

### Filter by process

Through a PC proxy, other programs on the PC, such as browsers, chat apps, updaters
and Windows services, send their traffic through XMAT too. The **PROCESS** column
shows the program that opened each connection on this PC, by image name and process
id, such as `Game.exe (1234)`. It shows **Resolving…** while XMAT looks the program
up, **Remote device** for traffic from a console or another device, and **Unknown**
when the program could not be identified, for example because it had already exited,
or when the capture was recorded before XMAT stored this information. XMAT stores the
image name, never the program's path.

To focus on one program:

- Right-click a request or a timeline bar and choose **Show only "Game.exe"**, or
  **Hide "Name"** to hide that program. **Show all processes** clears the process
  filter.
- Or select **Process** in the filter bar and enter image names or process ids,
  separated by semicolons, under **Show only** and **Hide**. Names ignore case, `*`
  and `?` are wildcards (`game*.exe`), and `.exe` is optional; a number is a process
  id. The filter applies shortly after you stop typing, or when you press Enter or
  **Apply**. **Hide svchost.exe** hides Windows' service host processes.

While a process filter is set, a line under the filters shows **Process filter: N/M;
H hidden; U unknown** and **Show all processes** (the original look shows them at the
end of the filter bar): the sessions that the process filter shows out of all sessions
in the tab, how many it hides, and how many have no process information. Sessions without
process information appear only while **Show only** is empty. A session whose program
is identified after it appears is shown or hidden at that moment, without reloading
the list. The process filter combines with the status, host and method filters, and
**Show all processes** leaves those filters unchanged.

The process filter only hides sessions: XMAT still forwards and records all traffic
from every program, and saving, the **File** exports and analysis use the full capture
unless you choose otherwise: analyze only the filtered sessions (see
[Live trace analysis](live-trace-analysis.md)), or right-click a request and choose
**Export Visible Sessions...**, which exports what every filter of the list shows, or
**Export Selected Sessions...** (see
[Capture files](capture-files.md#export-selected-or-visible-sessions)). Each capture tab has its own process
filter, which [clearing the capture](#clear-a-capture) keeps and which is not saved.
The timeline follows the process filter, but not the status, host and method filters.

### Traffic overview

With **New look** on, the traffic overview between the filters and the timeline sums up
the connections that every filter shows, the same ones as the list: how many requests
there are, with a line of requests per second over the capture; how many fall in each
status class, in the timeline's colors (2xx, 3xx, 4xx, 5xx, and **No status** for
requests without a status yet); and the three busiest hosts. While a capture runs, it
updates once a second, and the line ends at the last full second, whose rate shows
beside **Requests**. Hover over a status class or a host for its count and share.
Select a status class (in the bar or its legend) or a host to set the **Status** or
**Host** filter to it alone; select it again to clear that filter. From the keyboard,
Tab moves to the status classes and to the hosts, the arrow keys move within them, and
Enter selects. In a narrow pane the busiest hosts go first, then the status becomes a
line of text with successes and errors, and last the line of requests per second goes,
so the status isn't cut off. The arrow at the overview's top right hides it,
and **Show overview** brings it back in every capture tab; XMAT remembers the choice.

### Capture timeline

Bars are colored by response status: 2xx, 3xx, 4xx, 5xx, or no status yet. With
**New look** on, a bar's label starts with its status code. Hover over a bar for its
URL, status, time and duration. The connections list shows the same requests and
works with the keyboard and screen readers.

The Waterfall and By Host views retain complete capture history, including gaps
between capture sessions. Only visible request bars, host labels, and time-axis ticks
are rendered, so scrolling into older history does not rebuild the entire timeline.

Incoming changes are combined into at most ten timeline refreshes per second. This
limits presentation only, not request capture or storage. Scrolling, resizing,
switching modes, and stopping refresh the visible timeline without waiting for the
live-update cadence. Stopping displays final response statuses and durations even
if no further requests arrive.

With **New look** on, **Volume** shows requests per second as a line instead of
bars. While a capture runs, it shows the last 60 seconds, one point per second, and
moves left once a second; a line along zero means nothing is arriving. After you stop,
or for a saved capture, it fits the whole capture to the width; when there is no room
for every second, each point is the average per second over a step of 2 seconds or
more. The top right shows the last second's rate, or the total and the busiest second.
Hover over the chart for a point's time and request count, and click a point to select
its first request. Like the bars, Volume follows the process filter but not the status,
host and method filters.

### Clear a capture

**Clear Capture** in the capture toolbar, or **View > Clear Captures**, removes the
tab's requests and WebSocket messages; a running capture keeps capturing. Connections
that are still open can add new rows afterwards, and the tab keeps its process filter.

Request and connection numbers keep increasing after clearing; they no longer restart
at 1. This is intentional: data that arrives later on a connection opened before the
clear can never be matched to a newer request with the same number. **Stop Capture**
followed by **Start Capture** starts numbering at 1 again.

Clearing never overlaps saving, exporting, importing or analyzing captures: **Clear
Capture** is unavailable while one of them runs, and if one starts at the same moment,
XMAT reports that another capture operation is in progress and clears nothing.

### Delete sessions

Select sessions in the capture list and press **Delete**, or right-click one and choose
**Delete Selected Sessions**. **Shift+Delete** (**Delete Unselected Sessions**) deletes
the visible sessions that are not selected and keeps the selected ones. Only sessions
that the list shows are deleted: sessions that the Status, Host, Method or process
filters hide stay in the capture. The keys delete only in the capture list, never in
the timeline or the filter boxes.

XMAT asks first, with **Cancel** as the default answer. The confirmation counts the
sessions to delete, the sessions that stay (including hidden ones) and the sessions to
delete that have no complete recorded response. Deleting cannot be undone. With **New
look** on, the question and its red button both say how many sessions it deletes, such
as **Delete 12 sessions**, and the confirmation mentions hidden sessions only when
filters hide some. Sessions that arrive while the confirmation is open, and
sessions that a filter hides by the time you confirm, are kept, and XMAT then reports
how many it deleted and kept.

You can delete sessions while the capture runs. XMAT keeps forwarding the traffic of a
deleted session that is still in progress, but does not record the rest of it. Deleting
never closes or blocks connections on purpose, but deleting a very large number of
sessions can briefly pause the window and delay the handling of requests.

Opened capture files and imported Fiddler archives are read-only, so their delete
commands are unavailable; [export the sessions to keep](capture-files.md#export-selected-or-visible-sessions)
instead. Like clearing, deleting never overlaps saving, exporting, importing or
analyzing captures.

Deleting changes only the capture in its tab. XMAT does not erase files that you saved
or exported earlier, backups of them, or analysis reports that you generated; they still
contain the deleted sessions. Analyses of the capture become historical; see
[Read the Per Endpoint report](live-trace-analysis.md#read-the-per-endpoint-report).

In the capture, XMAT overwrites the stored data of deleted sessions with zeros (SQLite
`secure_delete`), so a capture that you save afterwards does not contain their payloads.
Database pages that the deletion frees entirely can be reused for new sessions, but
pages that still hold other sessions stay allocated, and new sessions, which XMAT
appends, may not reuse their free space. Neither the capture nor a file saved from it
necessarily gets smaller: XMAT never compacts them (no `VACUUM` or incremental vacuum).
XMAT also releases its references to the deleted sessions, but .NET frees their memory
only at a later garbage collection, which XMAT does not force, and the working set that
Windows reports may not shrink even then. Deleting is not a forensic erasure: other
copies of the data, and data that Windows or the storage device still hold, are beyond
XMAT's reach.

## Edit and resend a request

1. Right-click an HTTP request in the connections list and select **Edit and resend**.
2. Edit the method, URL, headers, or body in the composer window.
3. Click **Send** and inspect the new response. The original capture is not modified.

The composer shows the request as fields, in Parsed mode, from which XMAT builds the
request that it sends, as described below. To send exactly the bytes that you prepare
instead, see [Raw mode (prepared bytes)](#raw-mode-prepared-bytes). With **New look** on,
the notice at the top of the window says what matters most in one line, and **Details**
beside it shows the whole notice.

Loaded and imported captures can be resent too. Binary, compressed, and non-UTF-8
request bodies are preserved as editable Base64; text bodies use UTF-8.

The exception is an XMAT capture without the text-format marker (see
[Capture text markers](capture-files.md#capture-text-markers-and-marked-copies)), whose
stored text an older XMAT may have changed. For its requests, **Edit and resend**,
**Replay**, and dragging one into a composer refuse, and nothing opens, is asked, or is
sent. Create a marked copy with `xmat mark-capture-text`, open that copy, and use its
requests instead.

The composer starts with **Direct**, which sends from this PC while bypassing system
proxies and capture scripts. Its always-visible route row can instead select an
**Explicit proxy** or a **Running XMAT capture**. HTTPS certificates are validated where
the selected route supports HTTPS,
redirects are not followed unless you select **Follow same-origin redirects** (see
below), and response cookies are not reused. **Captured headers, including credentials,
are sent to the edited URL.** Host and Content-Length are regenerated, and
connection-only headers are omitted. Methods other than exactly GET, HEAD, and OPTIONS,
in capitals, require confirmation, as does changing the captured origin. The question
names the method, the URL, and any origin that it is about, each shortened when long
and with any character that could hide or reorder text, such as a bidirectional
control, shown as `\uXXXX`; the request is sent with the whole method and URL as you
entered them. CONNECT and WebSocket handshakes cannot be resent.

XMAT sends no request to an IPv6 address with a zone identifier, such as `fe80::1%12` or
`fe80::1%Ethernet`, and exports no cURL command or code for one. A request keeps such a
destination as data: **Edit and resend**, dragging a request into a composer, **Open
request**, and **Save request as** keep its URL, zone included. **Send**, **Copy as
cURL**, **Save as cURL script**, and the rows of **Export as code** refuse it before
anything is asked, sent, copied, or saved; the status line says why, and the request in
the composer stays as it was. To send the request, replace its URL with another
destination: that changes the captured origin, which XMAT asks about as always, and the
request keeps its captured origin.

A request of the **XMAT Replays** tab keeps, as its captured origin, the origin that its
request was captured or saved for, or first sent to, in Parsed and Raw mode alike; a
request file's is the origin that it was saved for. **Edit and resend**, dragging the
request into a composer, and **Load** keep it, and **Reissue** asks before sending such
a request to another origin. It is kept in memory only: in a saved capture that you open
again, a request's origin is that of its own URL.

HTTPS certificates are checked as Windows checks them, with two limits that every
resent or composed request shares. Revocation is not checked, so a revoked certificate
can pass when the rest of its validation succeeds. And no certificate is downloaded:
validation never fetches an issuer certificate from an address in the server's
certificate, and fetches no revocation data, so a server must send every intermediate
certificate that this PC does not already have in its certificate stores or cache.
Windows' automatic root update may still ask Windows Update about an unknown root.

Use **Cancel request** to stop waiting. Sending has a 30-second timeout and a 16 MiB
response limit for each request. Cancelling or timing out cannot undo changes already
processed by the server. To send the request outside XMAT, use **Copy as cURL**, **Save
as cURL script**, or **Export as code** (see below).

Before anything is asked or sent, the composer checks the request in the background, as
it was when you clicked **Send**, and the status line says so. **Cancel request** stops
the check: nothing is asked, sent, or recorded, and the status line says "Not sent:
cancelled before sending." Closing the composer also stops the check: nothing is asked,
sent, or recorded, and the closed composer says nothing further.

To send a request that was never captured, select **Actions > Compose a New Request**.
The composer opens with an empty GET request and works the same way.

Each send from the composer is also recorded in the **XMAT Replays** tab, like the
requests that **Replay** sends (see below). A send that you cancel is not recorded, but
it may already have reached the server, and the status line says so. While a replay, an
analysis, or a capture file operation such as an import runs, the composer does not
send and says so; send again when it has finished.

### Review before send

**Review before send** checks the request as **Send** does, then always asks one
question about what XMAT would send before it sends anything, even for a GET that
**Send** would send without asking. Use any of these:

- Click the arrow beside **Send** (**Send options**) and select **Review before send**.
- Hold **Shift** while activating **Send** (mouse or keyboard).
- Press **Ctrl+Shift+Enter** anywhere in the composer. While an input method is still
  composing text in an editor, the editor keeps those keys; press them again once the
  text is entered.

The question describes the request as XMAT checked it, not the composer's fields as
they are now: the method and the URL, shortened when long and with any character
that could hide or reorder text shown as `\uXXXX`, and, for a URL with `#`, its
numbers and how many requests it sends; that the request may change or delete server
data, and that it would send its supplied headers and body to a different origin,
each only when that applies; the route, which is **Direct**, the endpoint of **Connect
to another endpoint**, the explicit proxy, or the running capture selected when you
started; the HTTP version and whether redirects are followed; the client certificate
or Windows authentication and the one origin that may use it; how the body is made (a
form from **Build form**, bytes held as loaded, decoded Base64, or text) and its exact
size in bytes, 0 included, or that there is no body; and the timeout and the response
limit of each request. It never lists the headers or shows the body. In Raw mode it
is the question that Raw mode always asks, with the timeout and the response limit
added. A request that needs your permission is still asked only once: this question
is also its confirmation.

In the New-look dialog, **Send request** (or **Send requests**) sends the checked
plan; **Cancel** is the default, and **Esc** or closing the question cancels. With
**New look** off, or when XMAT falls back to a Windows message box, choose **Yes** to
send or **No** to decline; **No** is the default. That native Yes/No question requires
an answer rather than offering the New-look dismissal behavior. Declining leaves the
request in the composer as it was, and changes made in the composer while it checks
the request or asks change nothing in what is sent. If the selected running capture
stops or restarts before the request is sent, nothing is sent, and XMAT does not fall
back to **Direct**. Closing the composer while it checks the request sends nothing and
asks nothing; a composer that closes keeps nothing of a request that you did not save.

**Send** itself works as before. Plain **Enter** keeps the focused control's normal
behavior. This adds no unmodified composer-wide Send shortcut.

Review before send is not an in-flight breakpoint. It asks once, before XMAT sends
anything, and changes nothing once the request is on its way; to pause traffic of a
running capture, see [Breakpoints](#breakpoints).

### Composer options

- **Send route** is **Direct** by default. **Explicit proxy** sends through the HTTP
  proxy entered on its compact row. **Running XMAT capture** selects one exact current capture
  run and sends through its private in-process route; see
  [Send through a running capture](#send-through-a-running-capture). Focusing a route's
  field selects that route. Opening a request, loading History or dropping another
  request resets the route to Direct; changing only the route still counts as an edit
  when XMAT asks before replacement. The three route rows stay visible before the
  advanced transport options. At constrained sizes the request editor scrolls vertically,
  while the headers and body keep usable editor floors and their own content scrolling.
  Long capture labels are ellipsized in the closed picker; its tooltip and each popup
  item's tooltip keep the complete displayed label and availability reason. At large
  text sizes, notices, warnings and status details keep their full text in bounded,
  independently scrollable regions, and the footer keeps its send actions right-aligned.
- **Follow same-origin redirects, at most** *N* is off by default; *N* is 1 to 10, and
  10 at first. XMAT follows a redirect only to the scheme, host, and port that the
  request was sent to, and never from HTTPS to HTTP, so captured headers and the body
  never go to another origin. Each redirect followed is another request: after a 303
  it is a GET without the body, but a HEAD stays a HEAD, and after a 301 or 302 that
  answers a POST it is a GET without the body, as browsers send it. XMAT never follows
  a redirect to an IPv6 address with a zone. When XMAT does not follow a redirect, the
  redirect response is the result and the status line says why. Without the option, a
  redirect response is shown as it is.
- **Inspect session** is off by default. When it is selected, XMAT selects the last
  request that the send recorded in the **XMAT Replays** tab once the send has ended,
  also when that request failed or timed out, and also when you cancelled the send
  after some of its requests were recorded. It selects nothing when the send recorded
  nothing (never a request of an earlier send), when the tab or the composer was closed
  meanwhile, or when XMAT stopped the send because it is closing or exiting.
- **HTTP version** is **Automatic** by default, which lets the connection choose the
  version, as before. **HTTP/1.1 only** and **HTTP/2 only** send exactly that version
  and never fall back to another; **HTTP/2 only** needs an HTTPS URL.
- **Connect to another endpoint** is off by default. It sends the request to an IP
  address and port that you enter, such as `192.0.2.10:443` or `[2001:db8::10]:443`,
  instead of the address that the URL's host resolves to, as Fiddler's `Fiddler-Host`
  does; host names and URLs are not accepted. It works with HTTPS URLs only. The URL,
  the `Host` header, and the certificate check stay those of the URL, so the endpoint
  must present a certificate that is valid for the URL's host; XMAT never falls back to
  DNS or a proxy, and redirects followed within the URL's origin go to the same
  endpoint. Sending needs your confirmation, which names the URL's origin and the
  endpoint, together with any other confirmation that the send needs.
- **Explicit proxy** is off by default. It sends every request, and every redirect
  followed, through an HTTP proxy that you enter, as Fiddler's gateway does; see
  [Send through an explicit proxy](#send-through-an-explicit-proxy).
- **Client certificate** is off by default. It offers a certificate from your Personal
  certificate store to a server of the request's origin that asks for one; see
  [Send a client certificate](#send-a-client-certificate).
- **Automatically authenticate with Windows** is off by default. It answers the
  Negotiate and NTLM challenges of the request's origin with the Windows credentials
  that XMAT runs with; see [Authenticate with Windows](#authenticate-with-windows).
- **Edit as raw text...** switches the composer to Raw mode, which sends one HTTP/1.1
  request as the exact bytes that you prepare, and **Edit as parsed (normalized)...**
  switches it back; see [Raw mode (prepared bytes)](#raw-mode-prepared-bytes). In Raw
  mode, **HTTP version** shows **HTTP/1.1 only**, and **Follow same-origin redirects**,
  **Explicit proxy**, **Client certificate**, and **Automatically authenticate with
  Windows** stay off and cannot be selected.

The options are fixed when you confirm or start a send: changing them while it runs, or
while XMAT asks you about it, changes nothing for that send. In the **XMAT Replays**
tab, a request sent with an HTTP version other than **Automatic**, with **Connect to
another endpoint**, with **Explicit proxy**, with **Client certificate**, or with
**Automatically authenticate with Windows** has a note that says so, without the
endpoint, the proxy, or the certificate, with the HTTP version requested and the one
used. The note is kept in memory only.

Fiddler's control headers `Fiddler-Host`, `X-OverrideHost`, `X-IgnoreCertCNMismatch`,
and `X-OverrideGateway` are not applied, and XMAT does not send a request that has one:
in the composer, delete it from the headers. Use **Connect to another endpoint** to send
to another address, and **Explicit proxy** to send through a proxy.

### Send through an explicit proxy

**Explicit proxy** sends every request of a send, and every redirect followed, through
the HTTP proxy that you enter, as Fiddler's gateway does: an `http://` request goes to
the proxy whole, and an `https://` one through a `CONNECT` tunnel, with TLS to the
server inside it. XMAT never sends such a request directly instead, never through the
system's proxy settings, and never with **Connect to another endpoint**: the two cannot
be used together, since the proxy chooses where it connects.

- **The proxy.** Enter `http://HOST` or `http://HOST:PORT`, with port 80 when you leave
  it out, such as `http://proxy.example:8080` or `http://[2001:db8::10]:3128`. `HOST` is
  an ASCII host name or an IP address, an IPv6 address in brackets without a zone. For
  the proxy only, XMAT refuses a user name or password, a path, query, or fragment,
  another scheme, HTTPS and SOCKS proxies included, a host name with non-ASCII
  characters or a trailing dot, a host name whose last label is a number, or an address
  in another form, such as `127.1` or `0x7f.0.0.1`. The status line then says how to
  write a proxy, without repeating what you entered.
- **What the proxy receives.** The proxy is a trusted recipient of the whole request: it
  receives the whole of every `http://` request, its `Authorization`, `Cookie` and other
  headers and its body included. For HTTPS, the unencrypted CONNECT request exposes the
  destination host and port and, when supplied, User-Agent information that may
  identify the application/title, SDK or device. If the proxy intercepts HTTPS with a
  certificate this PC trusts, it also receives the whole request and it—not
  XMAT—decides whether the server is genuine. XMAT's own proxy does not check servers'
  certificates. XMAT checks the server's certificate as it does without a proxy, so a
  proxy that intercepts HTTPS with a certificate that this PC does not trust fails the
  send. Use only a proxy that you trust with the requests' credentials.
- **Your confirmation.** Sending needs your confirmation, which names the proxy and says
  what it receives, together with any other confirmation that the send needs. The send
  goes through the proxy that you confirmed: changing it while XMAT asks, or while the
  send runs, changes nothing for that send.
- **When the send fails.** XMAT never authenticates to a proxy. When an HTTP 407 is
  received, whether it answers the request, the CONNECT of its tunnel, or comes inside
  the tunnel, the send fails without a response, is not retried, and the status line
  says "HTTP 407 (Proxy Authentication Required) was received. XMAT does not
  authenticate to proxies and did not retry the request." A proxy that does not open a
  tunnel to an HTTPS server, or that cannot be reached, fails the send too. The status
  line says what failed in its own words, never with the error message of the proxy or
  of Windows, which can name the proxy.
- **Never kept.** Dragging a request into the composer, **Open request**, and **Load**
  turn **Explicit proxy** off and clear its proxy, so they ask first when you have
  changed it. Request files, the history, and the **XMAT Replays** tab never keep the
  proxy. **Copy as cURL**, **Save as cURL script**, and the rows of **Export as code**
  are not available with it, since curl and the code would send the request directly.

### Send through a running capture

In the composer, select **Running XMAT capture**, then the exact running capture. In a
connections list, **Replay > Reissue through capture** selects the destination first and
then offers Reissue, Reissue unconditionally, Reissue and verify, and every
Reissue several times count. Existing Replay commands remain Direct. The original
selection is copied before sending, so replaying through the source capture adds new
sessions without recursively adding them to the batch. Rows of **XMAT Replays** can be
sources but that tab is never a destination.

The question is separate from generic proxy consent:

> Send through [capture]? Its scripts, rules and capture/export can see your request,
> including supplied credentials and body.

The selected capture/run is acquired before checking and held through that one question
and execution. If acquisition or admission finds a stale run, or the route ends while
the run is prepared or sent, XMAT reports **The selected capture run is no longer
available. No direct fallback was used.** Cancelling still reports cancellation, and a
timeout still reports a timeout. It never silently selects a replacement with the same
name or port. If the selected capture has no free managed replay connection, XMAT asks
again for about one second; if none becomes free, that request is not sent and there is
no direct fallback. If that happens on a redirect hop, earlier hops may already have
reached the server.

The command line selects the same kind of route with `xmat replay` or `xmat compose`
and `--managed-proxy ID --allow-managed-proxy` (see [the command line](cli.md)).

**Managed replay** (`--managed-proxy ID --allow-managed-proxy`) selects an already-running
XMAT capture listed by `xmat replay-routes`. It currently supports parsed HTTP/1.1 requests
to literal loopback-IP HTTP origins only; `auto` uses HTTP/1.1. The CLI-to-capture
connection uses an authenticated local pipe, and in-process replay uses a private
in-memory connection. Neither connects to the capture's advertised TCP listener. The
capture can still contact the permitted origin over TCP.

The capture's current scripts, rules, recording and shaping apply. Supplied headers and
bodies, including explicit credentials, are visible to that capture. Managed forwarding
rejects changes to the approved origin, authority or method. Capture scripts remain
trusted code, not sandboxed code. Stop, rebind, shutdown or lease loss cancels the managed
route without direct or legacy-TCP fallback; this cannot undo requests already received by
the origin. The binding authenticates the XMAT capture, not the HTTP origin: use fixtures
you control.

- **Which captures.** `xmat replay-routes` lists a capture while its proxy runs on a
  writable Web Proxy device and listens on a loopback or wildcard address. Read-only
  captures, the **XMAT Replays** tab, and network traces are never listed, and listing
  never starts a capture, configures a device, or installs trust.
- **In the capture.** Each request of a managed send, the first and each redirect
  followed, is a session of the capture, attributed to the process that sent it (the
  `xmat` command line), and recorded with the send and its place in it. Breakpoints
  pause it like any other request. A script that changes its method, its origin, or its
  `Host` makes the capture refuse it with XMAT's own `403 Managed Replay Refused` instead
  of forwarding it, and a request that targets the capture's own listener gets `508 Loop
  Detected`. A request that the capture refuses before its scripts run, such as a
  CONNECT or an upgrade, gets no session. Exported archives, sanitized ones included,
  flag each such session `x-xmat-managed-replay`.
- **Not yet supported:** pausing a composed or reissued request once to edit it before
  it is sent (Fiddler's
  Shift+Execute and Reissue and Edit); sending or releasing requests through Agent
  Access; HTTPS; HTTP/2 and HTTP/3; CONNECT and protocol upgrades such as WebSocket; Raw
  mode; **Connect to another endpoint**; client certificates; and Windows
  authentication. Agent Access exposes observation, not stream-opening, sending or
  release authority.

Through a running capture, HTTP/2 only, Raw mode, **Connect to another endpoint**, client
certificates and Windows authentication are visibly unavailable. The URL is never
rewritten to make it eligible. cURL export refuses this route rather than translating it
to `--proxy`. **Cancel request** and **Cancel replay** cancel waiting but cannot undo an
origin request.

**Generic `--proxy URL --allow-proxy` is different.** It connects to a network proxy over
TCP and provides no XMAT capture/run binding. Pointing it at XMAT does not turn it into
managed replay. It still does not fall back to direct on failure. For HTTPS, an
intercepting proxy controls the subsequent origin connection; XMAT's live proxy currently
accepts origin certificates without validation. Direct replay's TLS assurances therefore
do not apply end-to-end through that interception. The composer's **Explicit proxy**
works the same way.

### Send a client certificate

**Client certificate** offers a certificate from your Personal certificate store, for
example to test a service that authenticates its clients by their certificates, as
Fiddler can. Client certificate: it is sent only to a server whose certificate this PC
accepts for the origin, and identifies the user to that server.

- **Choosing the certificate.** Select **Client certificate**, then open its list. XMAT
  reads the list in the background each time that you open it, from your Personal store
  opened read-only, and reads only each certificate's public data, never its private
  key. The list shows only certificates that XMAT could offer: ones that say where their
  private key is on this PC, valid for client authentication and digital signatures, not
  a certificate authority's, and with an RSA or ECDSA key. Being listed does not mean
  that the key can be used: XMAT checks that only when it sends. Each entry shows the
  certificate's subject, its issuer, and when it expires, and its tooltip also its
  thumbprint. An expired certificate, or one that is not valid yet, is marked so and can
  still be offered: the server decides whether to accept it.
- **Your confirmation.** Sending needs your confirmation, which names the origin, as
  `https://HOST:PORT`, and the certificate, by its subject, issuer, validity, and
  thumbprint (a long origin, subject, or issuer is shortened), together with any other
  confirmation that the send needs. The send uses the certificate and the origin that
  you confirmed: changing them while XMAT asks, or while the send runs, changes nothing
  for that send.
- **When the certificate leaves this PC.** Only over HTTPS, to one origin per send: the
  scheme, host, and port of the URL. XMAT offers it only to a server of that origin that
  asks for a certificate while it sets up TLS, and only after the server's own
  certificate passes this PC's validation for the origin's host; a server that does not
  ask receives none. XMAT never resumes an earlier TLS session for such a send, so each
  connection checks the server again. With **Follow same-origin redirects**, redirects
  are followed within that origin only.
- **What is refused.** Before anything is asked or sent: an `http://` URL, a URL that is
  not a supported HTTPS origin, and **Explicit proxy**, since a client certificate is
  never sent through a proxy. Then, when you send, before anything is sent: a
  certificate that is no longer in your Personal store or is there more than once, that
  is a certificate authority's, that is not valid for client authentication or digital
  signatures, whose key is neither an RSA nor an ECDSA key (a key restricted to RSA-PSS
  counts as neither), that does not say where its private key is, or whose private key
  cannot be used, and a store or certificate that cannot be read. The status line says
  why, without naming the certificate; `xmat` gives the same refusals as codes (see
  [Command line](cli.md)).
- **No prompt from XMAT.** XMAT itself never asks for a PIN, a smart card, or your
  consent. Before anything is sent, it opens the private key silently and checks it
  with one signature, and refuses a key that cannot be used that way, such as one that
  would need a PIN, a smart card, or your consent; nothing is sent then. It also
  refuses keys that it cannot use silently: an ECDSA key in a CryptoAPI provider, and a
  key in a CryptoAPI provider that cannot sign SHA-256, such as the older Microsoft
  Enhanced Cryptographic Provider. During the TLS handshake, XMAT asks Windows to use
  the key silently as well, which has not been verified for every key storage provider,
  such as a smart card's: one could still ask, for example after a cached PIN expires.
- **Never kept.** Dragging a request into the composer, **Open request**, and **Load**
  turn **Client certificate** off and clear the certificate chosen, so they ask first
  when you have changed it. Request files and the history never keep it, and the **XMAT
  Replays** tab notes only that a certificate was configured, never which one or
  whether it was sent. After the send, XMAT disposes its copy of the certificate; while
  XMAT runs, the TLS layer of .NET and Windows in its process may still hold a
  credential made for it, until that credential is evicted or XMAT exits; only a later
  send that offers the same certificate, after your confirmation and the same checks,
  can use it. **Copy as cURL**, **Save as cURL script**, and the rows of **Export as
  code** are not available with it: XMAT never exports a certificate.

### Authenticate with Windows

**Automatically authenticate with Windows** answers a server's Negotiate and NTLM
challenges, for example to test a service that uses Windows authentication, as Fiddler
can. Windows authentication: XMAT answers the origin's challenge with the Windows
credentials that it runs with, which may be a service or machine account's; Negotiate
may fall back to NTLM, which a recipient can relay or attack offline; a DNS attacker can
steer the Kerberos service name through CNAMEs, while HTTPS still proves the host.

- **Your confirmation.** Sending needs your confirmation, which says so, names the
  origin, as `https://HOST:PORT` (a long origin is shortened), and says that Windows
  authentication uses HTTP/1.1 only for the send, together with any other confirmation
  that the send needs. The send answers only the origin that you confirmed: changing
  the option while XMAT asks, or while the send runs, changes nothing for that send.
- **When XMAT answers.** Only over HTTPS, to one origin per send: the scheme, host, and
  port of the URL, directly, never through a proxy or another endpoint. XMAT answers
  only that origin's Negotiate and NTLM challenges, never Basic or another scheme's,
  and never before the server asks. With **Follow same-origin redirects**, redirects
  are followed within that origin only. With **Automatic**, the send asks for exactly
  HTTP/1.1, and the **XMAT Replays** tab notes **HTTP/1.1 only** as the version
  requested; the **HTTP version** that you chose stays as it is.
- **What is refused.** Before anything is asked or sent: **Explicit proxy**, **Connect
  to another endpoint**, an `http://` URL, a URL that is not a supported HTTPS origin,
  **HTTP/2 only**, and a request that includes its own `Authorization` header, even an
  empty one. The status line says why; `xmat` gives the same refusals as codes (see
  [Command line](cli.md)).
- **What is recorded.** The **XMAT Replays** tab shows each request as XMAT built it,
  without the `Authorization` header that Windows authentication adds, which XMAT also
  removes from the request after each hop. A send that fails keeps no error details. In
  the responses that XMAT records, each Negotiate, NTLM, and Kerberos challenge of a
  `WWW-Authenticate` or `Proxy-Authenticate` header keeps only its scheme name, without
  its data; other challenges stay as the server sent them, and a header value that is
  not a valid list of challenges is left out.
- **Never kept.** Dragging a request into the composer, **Open request**, and **Load**
  turn **Automatically authenticate with Windows** off, so they ask first when you have
  turned it on. Request files and the history never keep it, and the **XMAT Replays**
  tab notes only that it was configured, never whether a challenge was answered.
  **Copy as cURL**, **Save as cURL script**, and the rows of **Export as code** are not
  available with it: XMAT never exports a command or code that answers challenges with
  your Windows credentials.
- **With a client certificate.** **Client certificate** and **Automatically
  authenticate with Windows** can be used together, under the rules of both: HTTPS, one
  origin, no proxy, no other endpoint, HTTP/1.1, and no `Authorization` header of the
  request's own. The confirmation then has both paragraphs, for the one origin.
- **Testing.** XMAT's tests exercise Windows authentication with NTLM only, against a
  server on the loopback address; Kerberos is not exercised.

### Raw mode (prepared bytes)

Raw mode sends one HTTP/1.1 request as the bytes that you prepare in the composer: a
target origin, a head, and a body. It is a constrained mode, not Fiddler's raw wire
format: XMAT checks the request against Raw mode's rules before anything is asked or
sent, sends nothing that breaks one, and adds no field and changes none.

- **Switching.** **Edit as raw text...** turns the request in the editors into Raw
  mode's target origin, head, and body, and **Edit as parsed (normalized)...** turns it
  back into fields. Neither sends anything. The request is prepared in the background:
  **Cancel request**, or closing the composer, stops it and changes nothing. When the
  change loses anything, XMAT lists what and asks first, No by default, and declining
  keeps the request exactly as it was. Going to Raw mode, `Host` is written from the
  URL, `Content-Length` as the body's length, each header line as `Name: value`, and
  the URL's path and query as Parsed mode sends them; header lines that Parsed mode
  leaves out, such as connection-only ones, are left out, and a built form keeps its
  bytes but not its parts. Going back, a chunked body is decoded and sent with
  `Content-Length`, an absolute URL in the request line is not kept, header lines that
  Parsed mode does not send stay in the headers without being sent, and **HTTP
  version** returns to the choice for Parsed mode.
- **When switching is refused.** A request stays in Parsed mode while a part that a
  request file left out is not supplied, with a numbered URL, and with **HTTP/2 only**,
  **Follow same-origin redirects**, **Explicit proxy**, **Client certificate**, or
  **Automatically authenticate with Windows**. Its URL must be an absolute HTTP or
  HTTPS URL of at most 65,536 characters, without a user name or fragment, whose host
  is a DNS name or a whole IP address and whose port is decimal; its method a single
  token; each header line one valid `Name: value`; its body valid as its editor reads
  it; and the request within Raw mode's limits (see below). Preparation also allows at
  most 1,024 distinct candidate field names totaling 256 KiB, before Connection
  nominations are applied. A raw request that is not valid stays in Raw mode, as it is,
  when you edit it as parsed. Each time, the status line says why.
- **Target origin.** Where Raw mode connects, and the name that the server's
  certificate must have: `http://` or `https://`, a host, and a port when needed, such
  as `https://api.example.com:8443`, with no user name, path, query, or fragment. XMAT
  fills it in from the URL, with an international host name in its ASCII (punycode)
  form, and the confirmation shows it in ASCII first, with its Unicode spelling after
  it. `Host` must name this origin, and so must an absolute URL in the request line.
- **Head.** The request line, such as `GET /items HTTP/1.1`, then one `Name: value` line
  per field, in ASCII. Every line break is sent as CRLF, also one typed as LF, and the
  head ends with exactly one empty line. As you type, the composer counts the head's
  bytes and field lines against Raw mode's limits, and the line breaks typed as LF.
- **Body.** The body editor holds the body, which is sent unchanged, line breaks
  included: its text as UTF-8, or its bytes when it is Base64 or uploaded. Its framing
  is the head's own: one `Content-Length` equal to the body's length, or
  `Transfer-Encoding: chunked` with complete chunks, never both. **Fix
  Content-Length** sets the one `Content-Length` field to the body's length in bytes
  and changes nothing else in the head; it needs exactly one `Content-Length` field and
  no `Transfer-Encoding`. **Build form** and **Resolve include tokens** are not
  available: write the body and its framing yourself, or upload its bytes.
- **Rules.** A head of at most 64 KiB, with a request line of at most 16 KiB and at most
  256 field lines; a method of at most 64 characters; a body of at most 64 MiB; and
  chunk framing of at most 1 MiB in all, with chunk lines of at most 8 KiB. No
  trailers, chunk extensions, or `Trailer` field, and no field more than once. HEAD and
  TRACE requests have no body, and a GET or OPTIONS request with a body counts as
  unsafe, with its own warning. `Host`, and an absolute URL in the request line, must
  name the target origin, which must not be, or resolve only to, an unspecified,
  multicast, or broadcast address. `Connection: close` is the only Connection field
  allowed, with no `Keep-Alive`, `Proxy-Connection`, or `TE` field, and there is no
  `Expect` field, protocol upgrade, or WebSocket handshake. CONNECT, and a standard
  method written in another case, are not sent.
- **The question.** XMAT asks before every raw send, No by default. The question says
  how many prepared bytes XMAT sends and to which target origin, and shows the request
  line, the head's size and field lines, and the body's size and framing, never the
  rest of the head. It adds the risk of a method that can change server data or of
  another origin than the request's captured origin, the warning about a GET or OPTIONS
  request with a body, and **Connect to another endpoint** when it is selected. **HTTP
  version** shows **HTTP/1.1 only**, the only version that Raw mode sends, and the
  version that you chose for Parsed mode comes back when you edit as parsed.
- **What Raw mode never does.** It sends on a new connection of its own, directly or to
  **Connect to another endpoint**, which needs an HTTPS target origin, never through a
  proxy. It offers no client certificate, uses no Windows authentication, follows no
  redirect, retries nothing, and adds no cookies or credentials: fields that you write,
  such as `Authorization` or `Cookie`, are part of the prepared bytes. It sends one
  request, without verification or numbered URLs, with the same 30-second timeout and
  16 MiB response limit.
- **What is recorded.** Each raw send that begins gets a row in the **XMAT Replays**
  tab, which shows a normalized view of the request, not its prepared bytes. The row's
  note begins "Attempted request" unless XMAT handed every byte of the request to the
  connection, and says what XMAT wrote, as the status line does: XMAT wrote nothing of
  the request; XMAT stopped after handing part of the request to the connection; XMAT
  could not confirm that every prepared byte was handed to the connection; or XMAT
  handed every byte to the connection. None of these says that the server received
  anything. The note also says when a response ended because the server closed the
  connection, so that it may be incomplete, and when the response's trailer fields
  were read but not kept. **Cancel request** before the send begins sends and records
  nothing.
- **The recording guarantee.** A raw send that began always gets its row, with what
  XMAT wrote, whether it completes, fails, or is cancelled, also by closing the
  composer, and exiting XMAT waits for it. There are two exceptions. When XMAT exits
  without closing its window, as when Windows ends the session, no row is added; the
  **XMAT Replays** tab, kept in memory only, ends with XMAT anyway. And when the tab
  cannot take a send, the run stops: while the composer is open, its status line shows
  that send's result and what XMAT wrote; once it is closed, only the application log
  notes the failure, naming only the error's type, never the request's data.
- **Certificates.** A raw send checks HTTPS certificates as every resent or composed
  request does, with the same two limits; see
  [Edit and resend a request](#edit-and-resend-a-request).
- **When a send fails.** "Could not be completed" means that XMAT could not resolve the
  target's name, connect to it, or set up TLS with it; or that a write of the request
  failed and no complete response followed; or that the connection ended before a
  complete final status line came, even after interim responses or part of a response.
  When the connection ends while XMAT reads a response's body, the response may be
  incomplete, and the status line says so.
- **Not available in Raw mode.** **Copy as cURL**, **Save as cURL script**, and the rows
  of **Export as code**, since curl and the code would build a request of their own, and
  **Save request as**, since a request file holds a parsed request: edit as parsed first.
  Dragging a request in, **Open request**, and **Load** load it in Parsed mode; in Raw
  mode, the request in the editors always counts as edited, so they ask first, and
  declining keeps the raw text exactly.
- **No guarantee.** Raw mode's checks make a request well formed by its rules, not
  safe. A front end and the server behind it can read the same bytes differently, and
  a raw request can affect other requests on a connection that they share. Send raw
  requests only to servers that you own or may test.

### Copy as cURL and Save as cURL script

**Copy as cURL (PowerShell 7)** copies a command, and **Save as cURL script...** saves a
script, that sends the request in the composer with the `curl.exe` that comes with
Windows; XMAT itself sends nothing. **Both hold the full request, credentials and body
included**, as the warning beside the buttons says: anyone who gets the command or the
script can use them.

- **What they need to run.** Windows, PowerShell 7.2 or later, and the inbox
  `%SystemRoot%\System32\curl.exe`, version 8.21.0 or later, never another `curl` on the
  `PATH`. A header value with non-ASCII characters also needs curl's `Unicode` feature.
  The command and the script check all of this first, and refuse, sending nothing, when
  something is missing or when the command line would be longer than Windows allows. A
  refusal or failure gives a nonzero result: the script's exit code, or `$LASTEXITCODE`
  for the pasted command, which never closes PowerShell. When either fails or is
  interrupted, for example with Ctrl+C, it stops the curl that it started, and an
  interrupted command or script leaves `$LASTEXITCODE` at 1 in the PowerShell session
  that ran it.
- **How curl runs.** Without a proxy or a curl configuration file, and with none of the
  proxy, curl or TLS settings of your environment. It never follows redirects. It
  trusts the certificates that Windows trusts and also checks that the server's
  certificate was not revoked, which **Send** does not: a certificate whose revocation
  Windows cannot check fails in the command or script. Unlike **Send**, it has no
  overall time limit and no limit on the size of a response. It writes the response
  body, and any error, to the console.
- **What is sent.** One request, with the method, URL, headers and body as XMAT sends
  them over HTTP/1.1; `Host` and `Content-Length` come from the URL and the body. A
  header value with non-ASCII characters, which XMAT does not send, is sent as its UTF-8
  bytes, and an empty value as `Name:` rather than `Name: `. **HTTP/1.1 only** is sent
  exactly; with **Automatic**, curl chooses the version itself.
- **When they are not available.** In Raw mode, while a part that a request file left
  out is not supplied, for a numbered URL (see below), and with **Follow same-origin
  redirects**, **HTTP/2 only**, **Connect to another endpoint**, **Explicit proxy**,
  **Client certificate**, or **Automatically authenticate with Windows**: each button
  says why. A request with a Fiddler control header, a HEAD request with a body, a URL
  to an IPv6 address with a zone, or a URL and headers too long for one command line
  are refused when you select either button, before anything is asked, copied, or
  saved, and the status line says why.
- **Another origin.** When the URL goes to another origin than the request was captured
  or loaded for, XMAT asks whether to export the request for that origin, which it
  names: every time, before asking about the content, and No by default. Declining
  copies and saves nothing. Allowing it is no permission to send, and a permission to
  send is none to export.
- **Copy as cURL** copies a command to paste into PowerShell 7 with one click. The body
  can be at most 64 KiB; save a larger one with **Save as cURL script**. XMAT never
  clears the clipboard: when nothing is copied, the clipboard keeps what it had.
- **Save as cURL script...** asks where to save the `.ps1` file, then about another
  origin if needed, then whether to save the full request at all, No by default, for
  every script. The body, up to 64 MiB, is inside the script. The script is saved like a
  request file: privately, only on a local NTFS drive, and never in place of another
  file.
- **In the background.** XMAT prepares the command or script without holding up the
  composer. **Cancel request**, or closing the composer, stops it before anything is
  copied or saved. A script that was already saved by then stays saved.

### Export as code

**Export as code**, beside the cURL buttons, opens a menu that copies or saves the request
in the composer as a program in **PowerShell**, **C#**, or **Python**: **Copy as
PowerShell**, **Copy as C#**, and **Copy as Python** copy it, and **Save as
PowerShell...**, **Save as C#...**, and **Save as Python...** save it. The program sends
the request with that language's own HTTP client; XMAT itself sends and runs nothing.
**The code holds the full request, credentials and body included**, as the note at the
top of the menu says before any of its rows is chosen: anyone who gets the code can use
them.

- **What it needs to run.** PowerShell code needs PowerShell 7.4 or later; Windows
  PowerShell refuses it. C# code is a file-based app for the .NET 10 SDK: run it with
  `dotnet run --file`. Python code needs Python 3.10 or later. Nothing else is installed
  or needed. The code writes the response's status code and then its body to the
  console.
- **What is sent.** One request, with the method, URL, headers, and body as XMAT sends
  them: over HTTP/1.1, the same request line, `Host`, header lines in the same order,
  and body bytes, with `Content-Length` from the body; over HTTP/2, the same method,
  path, fields, and body. **HTTP/1.1 only** and **HTTP/2 only** are sent exactly, never
  as another version, and with **Automatic** the code chooses the version as XMAT does.
  Python code sends HTTP/1.1 only.
- **How the code runs.** Directly, never through a proxy, whatever Windows or the
  environment says; it follows no redirect, keeps no cookies of its own, decompresses no
  response, and offers no client certificate or Windows credentials. PowerShell and C#
  code check the server's certificate as **Send** does. Python code trusts only the root
  certificates of the Windows root store, checks the chain with OpenSSL rather than
  Windows, and checks the host name; it checks no revocation and fetches no missing
  intermediate certificate, so a certificate can pass in one and fail in the other.
- **When its rows are not available.** In Raw mode, while a part that a request file
  left out is not supplied, for a numbered URL (see below), through a running capture,
  and with **Follow same-origin redirects**, **Connect to another endpoint**, **Explicit
  proxy**, **Client certificate**, or **Automatically authenticate with Windows**. For
  Python, also with **HTTP/2 only**, and with **Automatic** for an `https://` URL, since
  XMAT would send HTTP/2 to a server that offers it: choose **HTTP/1.1 only**. Each row
  says why. A request with a Fiddler control header, a HEAD request with a body, a URL to
  an IPv6 address with a zone, or a header value with non-ASCII characters is refused
  when you select a row, before anything is asked, copied, or saved, and the status line
  says why.
- **Another origin.** As with the cURL exports, XMAT asks whether to export the request
  for another origin than it was captured or loaded for, every time, No by default.
- **Copy as** copies code that holds its body, of at most 64 KiB; save a larger one with
  **Save as**. XMAT never clears the clipboard: when nothing is copied, the clipboard
  keeps what it had.
- **Save as** asks for a folder and creates a new folder in it, named
  `xmat-code-` with the date, the time, and a random part. XMAT names that folder by its
  whole path when it asks whether to save the full request at all, No by default, for
  every save. The folder holds the program in `code\00001.ps1`, `.cs`, or `.py`, and a
  body that is not empty, up to 64 MiB, in `bodies\00001.bin`, which the program checks
  by its length and SHA-256 before it sends anything, from whatever folder it runs. The
  folder is saved like a request file: privately, only on a local NTFS drive, whole or
  not at all, and never in place of another. Its path is at most 240 characters, so the
  folder that you choose has a path of at most 205; for a longer one, nothing is asked
  or saved.
- **In the background.** XMAT prepares the code without holding up the composer.
  **Cancel request**, or closing the composer, stops it before anything is copied or
  saved. A folder that was already saved by then stays saved.

### Numbered URLs

As in Fiddler's composer, a `#` in the path or query of the URL sends one request per
number. **Send** asks for **Start At** and **End At**, 1 and 1 at first, and every `#`
in the URL is replaced by each number in turn. With **New look** on, the dialog's
button says how many requests the range sends, such as **Send 11 requests**. A leading
`0` in **Start At** pads every number to its width: `http://example.com/#/?a=#` from
`08` to `11` sends `/08/?a=08`, `/09/?a=09`, `/10/?a=10`, and `/11/?a=11`. Only the URL
changes; a `#` in a header or the body is sent as it is. Write `%23` for a literal `#`
in the URL. A `#` in the scheme, host, or port is refused, so numbers never lead to
other hosts.

The requests are checked before anything is sent: the request first, then the run with
the numbers that you chose, each in the background, which **Cancel request** stops. A
request whose text comes from an XMAT capture without the text-format marker, or whose
destination is an IPv6 address with a zone, is refused before XMAT asks for the numbers.
The requests go out one at a time, at most 10,000 of them. When they need confirmation,
one question covers them all and says how many there are. **Cancel request** stops before
the next request: the requests already sent stay in the **XMAT Replays** tab. The
composer shows the last response only.

### Upload a body from a file

**Upload File** replaces the whole body with the bytes of a file, up to 64 MiB. The file
is read once, when you choose it: later changes to it are not sent, and the composer
keeps only its bytes and its name. Headers such as `Content-Type` are not changed.
**Clear body** removes the uploaded body. A file that cannot be read leaves the body as
it was, and so does **Cancel request** during the upload. Fiddler's `<@INCLUDE@>` tokens
are sent as typed, and no file is read for them, until you select **Resolve include
tokens** (see below). To send a `multipart/form-data` form, use **Build form** (see
below).

### Resolve include tokens

**Resolve include tokens...** resolves Fiddler's include tokens in a body typed as text,
and only when you select it: each `<@INCLUDE *PATH*@>` is replaced by the bytes of the
file at `PATH`, and each `<@INCLUDE base64 *PATH*@>` by their Base64; every other byte
stays as typed. Until then, a token is text like any other: it is sent, saved and
exported as typed, and no file is read for it.

- **One question first.** The composer looks for the tokens in the background, then
  shows the files that it would read, in a window of its own in either look: every file
  once, by its full path as the body first spells it, with any character that could hide
  or reorder text shown as `\uXXXX`. The list scrolls, and the window stays within the
  screen, so its buttons always show. **Cancel**, the default, **Esc** and closing the
  window read nothing; only **Read *N* files** reads them.
- **Tokens.** A token is exactly `<@INCLUDE *PATH*@>` or `<@INCLUDE base64 *PATH*@>`,
  with that case and spacing, and every `<@INCLUDE` in the body, in any case, must start
  one. `PATH` is the full path of a local file, such as `C:\data\part.bin`: at most 260
  characters, without `.` or `..`, wildcards, control characters, a name that ends with
  a dot or a space, or a device name such as `CON`; a shared or relative path is not
  one. A body has at most 128 tokens, naming at most 16 files, and is valid Unicode text
  of at most 64 MiB as UTF-8. Otherwise nothing is asked or read, and the status says
  why, naming the token by its number. Tokens that name a file in another case read it
  once, by its first spelling.
- **Files.** After **Read *N* files**, each file is read once, in the background, only
  as a regular file on a local NTFS or ReFS drive, reached without a junction or link
  and by its full names rather than a short 8.3 alias such as `PROGRA~1`, while nothing
  else can write it, and within what is left of 64 MiB for the whole body, a base64 use
  counting 4 bytes for every 3: a file that cannot fit is refused before it is read. A
  file's bytes are data: a token in them is not resolved.
- **The result.** The body becomes the resolved bytes, held as an uploaded file is and
  shown only by its files and size. **Send**, **Save request as** and both cURL
  exports use exactly those bytes, and no file is read again: later changes to the files
  are not sent. **Clear body** removes them.
- **When nothing is resolved.** A file that cannot be read, **Cancel request**, closing
  the composer, or an edit of the body meanwhile resolves nothing: the body stays as
  typed, and the status says why. The button is available in Parsed mode for a body
  typed as text; with **Base64**, a body held as bytes, or in Raw mode, its tooltip says
  why it is not.

### Build a multipart form

**Build form...** builds the body as a `multipart/form-data` form (RFC 7578) from text
and file parts, in the order that you list them, the same way as `xmat` with `--form`.
It opens a dialog that shows the request's method, which a form never changes; for GET
and HEAD, which usually have no body, the dialog says so. Add the parts, then select
**Use form**; **Close** or Esc changes nothing.

- **Parts.** **Add text part** adds the name, type, and value as typed; **Add file
  part...** adds the name and type with the bytes of a file that you pick. **Remove**,
  **Move up**, and **Move down** edit the list. Names can repeat; a form has at most 128
  parts and 64 MiB. A name has 1 to 256 printable ASCII characters, and a type, which
  is optional, is a media type such as `text/plain; charset=utf-8`; each one is
  checked as you type it. A file part without a type is sent as
  `application/octet-stream`, and a text part without one has no `Content-Type`.
- **Text** is sent as UTF-8, without a byte order mark, with its line breaks as typed.
  A type never changes that, so a `charset` in it must be UTF-8. Text that is not valid
  Unicode is refused when you select **Use form**. Text that starts with `@` or holds
  `<@INCLUDE@>` is sent as typed: only **Add file part** reads a file.
- **Files** are read once, when you add them, in the background: later changes to a
  file are not sent, and the composer keeps only its bytes and its name, never its
  folder. A file that does not fit in what is left of 64 MiB is refused before it is
  read. The file name is sent with each non-ASCII byte of its UTF-8, and each `%`,
  percent-encoded, such as `%25` for `%`; a server may or may not decode it.
- **Use form** builds the form in the background and puts it in the composer: the
  body, shown only by its number of parts and size, and its `Content-Type`,
  `multipart/form-data; boundary=` with a random boundary, in the headers in place of
  every `Content-Type` line. The other headers keep their names, values, and order, one
  `Name: value` per line. `Content-Length` is set when the request is sent; a
  `Content-Encoding` header is not changed, so remove it unless the form is encoded
  that way. Nothing is sent.
- **When it fails.** **Use form** changes nothing, and says why, when the form would be
  larger than 64 MiB, a text is not valid, the composer's headers are not valid, or a
  `Connection` header names `Content-Type`, which would drop the form's `Content-Type`
  from the request. **Cancel** stops reading a file or building the form, and changes
  nothing either. After a failure or **Cancel**, the parts stay in the dialog to try
  again, and files are not read again.
- **Closing.** Closing the dialog also stops reading a file or building the form, and
  discards what you changed in the dialog since you last selected **Use form**: the
  composer keeps the form that it last took, if any, and **Build form** opens with that
  form's parts. Closing the composer closes the dialog and releases the form's parts.
- **An edit, not a new request.** The method, the URL, the transport options,
  **Inspect session**, the response, and the parts that a request file left out stay
  as they are: a form does not supply a left-out body or headers, so select **Use this
  body** and **Use these headers** afterward. **Open request** and **Load** ask before
  they replace a request with a form.
- **Editing it again.** While the body is still that form, **Build form** opens with its
  parts, and files are not read again. Editing the method, the URL, or the headers
  keeps them, and does not build the form again. Any other body forgets them: **Upload
  File**, **Clear body**, **Empty body**, **Open request**, **Load**, and a dragged
  request, and so does closing the composer. **Use this body** keeps them.
- **Before it is sent or saved.** While the body is a form, **Send**, **Copy as cURL**,
  **Save as cURL script**, the rows of **Export as code**, and **Save request as**
  refuse when a `Connection` header names `Content-Type`, and change no header: remove
  `Content-Type` from it first.
  Otherwise the form is sent, exported, and saved as its exact bytes, like an uploaded
  file.

### Drag a request into the composer

Drag a request from a connections list onto an open composer to edit and send it there.
One request is dragged at a time: the one you press on, also when several are selected.
CONNECT tunnels, protocol upgrades, and requests recorded without their body cannot be
dragged. The composer loads a copy of the request
as it was when the drag began, clears the previous response, and sends nothing. If you
have edited the request in the composer, it asks before replacing it; in Raw mode, the
request always counts as edited, and the dropped request loads in Parsed mode. A drop
keeps the **HTTP version**, **Connect to another endpoint**, and **Follow same-origin
redirects** as they are, so changing only those asks nothing here; opening a request
file or loading a request from history still asks about them, since both reset them. A
drop resets the route to **Direct** and turns **Client certificate** and **Automatically authenticate
with Windows** off, clearing the proxy, selected capture and certificate, as both of those do,
so it asks first when you have changed any of these options. Only requests dragged from
XMAT can be dropped; text, links, and files are refused, and nothing can be dropped
while the composer sends or reads a file.

### Load a request from history

**History** lists the requests that the **XMAT Replays** tab recorded in this session,
newest first: every send from a composer and every request that **Replay** sent,
including those that failed or were recorded without their body. It keeps the latest
200 and is never saved: it is empty when XMAT starts, and opening a saved capture adds
nothing to it. The list is the same in every composer. Each entry shows its tab and
request number, its time, method, URL, and status, shortened when they are long, with
any character that could hide or reorder text shown as `\uXXXX`. The entry of a
request that Raw mode sent then says "Raw mode", or "Raw mode, attempted request"
unless XMAT handed every byte of it to the connection, followed by what XMAT wrote of
it, in its row's words but without a count of bytes. **Load** loads such a request as
the normalized view that its row shows, in Parsed mode, and the status line says so:
that view can differ from the bytes that XMAT prepared.

- **Load** loads the request in place of the request in the editors, as **Edit and
  resend** would, clears the previous response, and sends nothing. It resets the
  transport options: **HTTP version** to **Automatic**, **Connect to another endpoint**
  off, without an endpoint, the route to **Direct**, without a proxy or capture, **Client
  certificate** off, without a certificate, **Automatically authenticate with Windows**
  off, and **Follow same-origin redirects** off, with *N* back to 10; **Inspect
  session** stays as it is.
  If you have edited the request or changed these options, XMAT asks first, No by
  default. The request is prepared in the background: **Cancel request**, or closing
  the composer, stops it and loads nothing. A body larger than 64 KiB is kept as its
  exact bytes and shown only by its size: **Copy as cURL** and the **Copy as** rows of
  **Export as code** do not copy it, and **Save as cURL script** and the **Save as** rows
  save it whole. **Load** is not available for CONNECT tunnels, protocol upgrades,
  requests recorded without their body, scoped IPv6 destinations, destinations that are
  malformed or exceed the size limit (see [Replay requests](#replay-requests)), or
  requests whose international host name XMAT cannot convert to ASCII (punycode), which
  it never sends; its tooltip says which.
- **Show in Replays** selects the request in its tab, also when it cannot be loaded.
- **Clear history** empties the history in every composer. The requests stay in the
  **XMAT Replays** tab, and a request that you loaded stays in its composer.

A request leaves the history when it leaves its tab, for example when you close the
tab, and once 200 newer requests have been recorded. XMAT looks for the request again
when you select **Load** or **Show in Replays**, and again just before it loads it, so
neither acts on a request that is gone; the status line says so instead. Loading grants
no permission: sending the request, and exporting it for curl, ask as they always do.

### Open and save request files

**Save request as** saves the request in the composer as a request file, without
sending it, and **Open request** opens one in place of the request in the editors. A
request file is JSON in XMAT's `xmat-request/1` format; XMAT suggests the extension
`.xmat-request.json`. It holds one request and its **HTTP version**, and never **Connect
to another endpoint**, **Explicit proxy**, **Client certificate**, **Automatically
authenticate with Windows**, **Follow same-origin redirects**, a range for a numbered
URL, or any permission. It never holds raw text either: **Save request as** is not
available in Raw mode, so edit the request as parsed to save it.

- **A template by default.** Unless you include the captured content, the file is a
  template: it keeps only safe protocol structure, which is the method when it is a
  standard one (GET, HEAD, OPTIONS, POST, PUT, PATCH, DELETE, or TRACE), the HTTP
  version, and that the request has no headers or no body when it has none. It keeps no
  captured URL, header name or value, or body; the file marks those parts as left out.
- **Captured content, by your choice, every time.** Each save asks whether to
  **Include captured content**, which is off. The question lists the header names and
  query parameter names that XMAT recognizes as sensitive, never their values, and the
  size of the body, which XMAT does not inspect; recognizing nothing does not make a
  request safe to share. Each name is shown on its own line, with any character that
  could hide or reorder text, such as a line break or a bidirectional control, shown as
  `\uXXXX`, and a long name cut short; at most 20 names are listed, then how many more
  there are. XMAT never remembers the answer. A file with the captured content keeps
  the whole request, credentials included: share it only as you would share them.
- **Another origin needs its own permission.** When the URL goes to another origin than
  the request was captured or loaded for, saving it with its content needs a separate
  permission for that origin, since the file's URL becomes the origin that later changes
  are checked against. The question names that origin, shortened when long and with any
  character that could hide or reorder text shown as `\uXXXX`; the file keeps the whole
  URL. Including the content never gives that permission.
- **Where files are saved.** XMAT first checks the request and finds the names it
  recognizes, without holding up the composer, then writes the file privately, for your
  account only, and gives it its name once it is complete: only on a local NTFS drive,
  not on a network share or a drive with another file system, such as FAT, and not
  through a link. It never replaces a file: choose another name when one exists.
  **Cancel request**, or closing the composer, before the file is complete saves
  nothing, and while XMAT still checks the request it also asks nothing. If XMAT cannot
  remove its temporary file, named `.xmat-`, a random name, and `.tmp`, it says so:
  delete that file, which can hold part of the request.
- **Opening a file.** The file is read and checked as untrusted data before anything
  changes: a file that cannot be read, is larger than 96 MiB, or is not a valid request
  file leaves the request as it was. So does **Cancel request**, even if the file was
  read by then, and nothing is asked. Opening sets the **HTTP version** from the file,
  turns off **Connect to another endpoint**, clearing its endpoint, **Explicit proxy**,
  clearing its proxy, **Client certificate**, clearing the certificate chosen,
  **Automatically authenticate with Windows**, and **Follow same-origin redirects**,
  with *N* back to 10, clears the previous response,
  and sends nothing. Before it discards your edits, XMAT asks whether to replace the
  current request: edits to the request since it was loaded, even only supplying a part
  that its file left out, and changes to these transport options from what the composer
  started with, the last opened file, or the last request loaded from history set,
  including changes made before you dragged in a request. In Raw mode, the request
  always counts as edited, and the file opens in Parsed mode. Declining keeps everything
  as it was, and no answer is a permission to send. Text in the file, such as Fiddler's
  `<@INCLUDE@>`, is used as it is, and no other file is read. The composer shows only
  the file's name, never its folder, with any character that could hide or reorder text
  shown as `\uXXXX`, and the **XMAT Replays** tab records each send as coming from that
  file name. A file never grants a permission: sending still asks for every
  confirmation that it needs, and the file's URL is the origin that a changed URL is
  checked against.
- **A large body is not shown.** The editor shows a body of at most 64 KiB from a
  request file. A larger body is kept as its exact bytes, which the composer sends and
  saves as they are, and shown only by the file's name and the body's size, never as
  text or Base64. **Copy as cURL** and the **Copy as** rows of **Export as code** do not
  copy it, and **Save as cURL script** and the **Save as** rows save it whole. **Upload
  File** replaces it and **Clear body** removes it.
- **Parts left out.** A template leaves parts out. The composer lists them above the
  editors, and nothing is sent, exported for curl or as code, or saved with its content
  until each one is supplied. Typing in an editor does not supply a part: enter it, then
  select its button, **Use this method**, **Use this URL**, **Use these headers** or
  **No headers**, and **Use this body** or **Empty body**. **Use this body** reads the
  body in the background, and **Cancel request** stops it without supplying anything.
  **Upload File** and **Clear body** do not supply the body either. A part that is not
  valid is not supplied, and the status says why. Saving the request as a template
  keeps the parts that are still left out.

## Replay requests

Right-click a request, or one of several selected requests, and open **Replay**:

- **Reissue** sends the selected requests again, as captured, one after another.
- **Reissue unconditionally** first removes `If-Match`, `If-None-Match`,
  `If-Modified-Since`, `If-Unmodified-Since` and `If-Range`, so the server sends a full
  response instead of 304 Not Modified.
- **Reissue and verify** then compares each response with the captured one, by status
  code and body (without chunked framing or gzip, deflate or Brotli encoding), and lists
  the requests whose response differs; see
  [View verification differences](#view-verification-differences) for how. Headers are
  not compared. A request for which no response was captured, or whose captured response
  was recorded without its body (see the body limit below), is not verified: XMAT counts
  it as not verified, neither matched nor differed, and warns. The header that marks a
  body that was not kept counts only on an empty body: a captured response that has a
  body is compared, whatever its headers say.
- **Reissue several times** sends the selected requests 2 to 100 times, all of them in
  turn before the next round.
- **Reissue through capture** chooses an eligible running capture first, then exposes
  the same four variants and repeat counts. One confirmation covers the frozen batch.
- **Cancel replay** stops a replay that is running.

In the capture list, **R** reissues the selected requests directly, in the list's order,
as **Reissue** does, and **Shift+R** opens the **Reissue several times** counts for them.
Opening the counts sends nothing; choosing one sends as that menu item does, and **Esc**
closes them. Either key asks the menu's question when the menu would ask one. The keys
work only in the list itself, not in its search box, filters or other controls. Holding
**R** reissues once. The keys do nothing while a character is still being composed, or
whenever the menu's items are unavailable, such as while a replay is being prepared or
runs, or when no selected request can be replayed. The menu shows the keys on **Reissue**
and **Reissue several times**: beside them, or under them with **New look** on.
**Reissue through capture** has no keys.

Replays are sent the way the composer sends requests. Methods other than exactly GET,
HEAD, and OPTIONS, in capitals, need confirmation, which states how many requests the
replay sends, repeats included, and how many of them can change server data. So does a
request of the **XMAT Replays** tab that goes to another origin than the one that its
request was captured or saved for, or first sent to (see
[Edit and resend a request](#edit-and-resend-a-request)), and the question says how many
such requests the replay sends. The requests are copied when you choose the menu item,
so the confirmed requests are exactly the ones sent, even if a running capture updates
their rows meanwhile.

A replay in which any request's destination is malformed or exceeds the size limit is
refused whole, before anything is asked or sent, and XMAT says why; so is a replay in
which any request would go to an IPv6 address with a zone. Requests that a replay
skips, such as CONNECT tunnels, do not count. The size limit applies to the destination
only, never to the rest of the URL: at most 8,192 characters (UTF-16 code units) of a
request's target, from its first character, leading whitespace included, through the
one that ends its host and port, when the target is an absolute URL, and otherwise at
most 8,192 each for the captured scheme, host, and port. A request whose destination is
malformed or exceeds the limit cannot be edited and resent, or dragged into a composer,
either. A selection that also has a request of an XMAT capture without the text-format
marker is refused for that first (see
[Edit and resend a request](#edit-and-resend-a-request)).

Each request that was sent appears in the read-only **XMAT Replays** tab, with its
response, or without one when the request failed or timed out. **Replay of** in the
request details shows where it comes from: the tab and request number of the captured
request, or that the request was composed from scratch. This link is kept in memory
only. A managed logical row also keeps, in memory, its destination capture/run, send
correlation and typed refusal, with a configuration note such as **Route: capture
Local test**. The physical rows in the destination capture persist their managed
send/hop IDs through native and Fiddler-archive saves; the logical Replays row's
destination/link does not. Reopening a save therefore does not reconstruct or
deduplicate logical and physical records, and XMAT never guesses correlation from
names, URLs or timestamps. You can inspect and analyze replays like captured traffic, and edit and resend
them. Each row's `Host` header, host, and port are the ones that XMAT sent, in ASCII:
an international host name in its IDN (punycode) form, such as `xn--bcher-kva.example`,
an IPv6 address in brackets without its zone, and the port only when it is not the
scheme's default.

When you cancel a replay, the requests already recorded stay in the tab, and XMAT tells
you how many there are. The request that was being sent when you cancelled is not
recorded, but it may already have reached the server, which may have processed it.

The tab belongs to the replay feature. No capture can have its name, so its rows never
mix with a capture's, in analysis or in saved captures; a loaded or imported tab is
never used for replays, and loads and imports never change the replay tab. While
another tab with that name is open, such as one loaded from a saved capture, replays go
to **XMAT Replays (2)**, and so on.

**File > Save** saves the **XMAT Replays** tab with the other tabs, and opening the saved
capture shows it as an ordinary read-only tab, without **Replay of**. **File > Export**
to a Fiddler archive includes its requests.

The **XMAT Replays** tab keeps at most 256 MiB of request and response bodies, counting
the rows it already has. This limits the bodies it keeps, not XMAT's memory use. A
request whose bodies do not fit still gets its row, with the status, headers, and timing
but without those bodies. A note in the request details says so, and an
`X-XMAT-Request-Body-Not-Kept` or `X-XMAT-Response-Body-Not-Kept` header in the
recorded request or response gives the size of the body that was not kept, so saved
captures and exports never show it as an empty body. A request whose body was not kept
is never sent again, from the GUI or with `xmat replay`. After the replay, XMAT tells
you how many bodies were not kept. Close the tab to make room for new bodies: the next
replay starts a new one.

A send whose response is larger than the response size limit, 16 MiB, also gets its
row, with the status and headers but no body, since the body never came. Its note says
that the response body was not kept, and its `X-XMAT-Response-Body-Not-Kept` header
gives the size that the response declared in `Content-Length`, which XMAT did not
check, or `unknown` when it declared none, as a chunked response does, so the row never
looks like an empty response, also in saved captures and exports. As for a body that
did not fit, the body preview says that the body was not kept, and a replay of the row
with **Reissue and verify** counts it as not verified.

While a replay or a send from the composer is in progress, XMAT does not load, import,
save, or export captures, analyze, start a capture, or close tabs; **Cancel replay**
stops a replay. Exiting XMAT cancels a replay or send in progress and waits for it to
stop before closing. When Windows ends your session, or XMAT restarts itself as
administrator, a replay or send in progress is cancelled without waiting, and nothing
more is recorded.

The command line does the same with `xmat replay` and `xmat compose`; see
[Command line](cli.md).

### View verification differences

**Reissue and verify** keeps how each verified replay compared with the captured
response with its row in the **XMAT Replays** tab, and the note in the request details
says whether it matched. To see how, right-click the row and choose **View verification
differences**, or select it and choose the button of that name in the request details.
The command is available only for rows of verified replays. The window shows what was
compared when that row's replay ran, and only that: opening it sends nothing and
compares nothing again.

- At the top: whether the replay matched, the status code of each response, whether the
  differences shown are complete and, if not, why, and how verify read each body: whether
  it removed the content coding and the chunked framing, whether the decoded content is
  known to be complete, how many bytes it compared, and the charset of the text.
- **Body**: when both bodies read as text, the lines that differ, with up to three
  unchanged lines around them, as in a unified diff. Each line ends with a mark for its
  line break, so lines that differ only in their line breaks show it. Otherwise, the
  offset and length of each run of differing bytes, with up to 16 of its bytes from each
  body in hexadecimal.
- **JSON**: when both bodies are whole, valid, single JSON documents, the values that
  changed, or that only one body has, by path; or, when the values are the same and only
  how they are written differs, how: whitespace, member order, or escapes. Values are
  compared exactly: array order, member names with their case, and numbers as written.
  When a body is not valid JSON, has a member name twice in one object, holds several
  documents, or is not whole, the tab says so instead.

The differences are bounded: at most 64 Ki characters in all, 256 changes, and 128
blocks of lines, and a line, path, or value longer than 1,024 characters is cut and
marked so. When a limit is reached, or a body was not compared in full, the window says
which, rather than showing fewer differences as if they were all. The verdict does not
depend on these limits.

The tab keeps at most 16 MiB of verification differences, including those of earlier
replays, counted by the size of their JSON form, as `xmat replay --verify-diff` writes
it. This limits the differences it keeps, not XMAT's memory use. A replay whose
differences do not fit still gets its row and its verdict; its note and the window say
that its differences were not kept, and after the replay XMAT tells you how many were
not kept. Close the tab to make room.

The differences contain captured content, such as lines of a response body or JSON
values, which can include secrets. XMAT keeps them in memory only, with the rows of the
tab: they are never written to the application log, saved captures or exports, and
closing or clearing the tab discards them. A window open on a row that leaves the tab
then clears what it shows and keeps none of the tab's requests or their differences;
it still names the tab and the request, to say why. You can select and
copy the window's text, as you can a body in the request details: copying puts the
captured content that you copy on the clipboard, where other applications can read it.
[Agent Access](agent-access.md#replay-results) sees only a row's verdict, why it was not
verified, which of the status and body differed and whether the differences were kept, never
the differences themselves.

## Streaming and large responses

Like Fiddler Classic, XMAT buffers each response so a Web Response script can change it,
then forwards it. These responses stream to the device as they arrive instead:

- Event streams (`text/event-stream`), audio and video, while **Automatically stream
  audio, video and event streams** is on (the default).
- Every response with a body, while **Stream all responses** is on (off by default).
  Responses without a body (to `HEAD` requests, and `204` and `304` responses) are still
  buffered, so scripts can change or block them.
- Any body larger than the **Capture limit** (32 MB by default, 1 to 40 MB), including
  one whose `Content-Length` already says it is larger.

Change these settings in **Edit > Preferences > Web Proxy > Streaming** and click
**Save**; new responses use them from then on. Closing the window without saving keeps
the previous streaming settings, and an invalid capture limit or port range saves
nothing.

The capture limit bounds how much of each response a capture keeps, not how much memory
XMAT uses. Capturing a large response currently takes much more memory than the response
itself: in testing, XMAT's memory use peaked at about 1.5 GB while it captured one 40 MB
response, and several large streams captured at once can use several GB. Large uploads
add to that (see [Request body limits](#request-body-limits)).

For a streamed response:

- The capture row shows the status and headers as soon as they arrive, in the color of
  a request that is still waiting for its response, and the response view says that the
  response is still streaming. With **New look** on, the row stays plain and its Status
  column says **Streaming** instead. The body appears when it reaches the capture limit
  or the response ends, and the duration when the response ends, also when the device or
  the server closes it early. A stream that never ends keeps flowing to the device.
- The capture keeps the body only up to the capture limit, and the response view says
  where it was truncated, for example "Capture truncated at 32 MB; additional bytes are
  not captured." XMAT keeps forwarding the rest of the body to the device. A body exactly
  as long as the capture limit is kept whole and isn't marked truncated.
- A Web Response script runs after the response ends, on a copy whose body is what the
  capture kept, so it may be truncated. The copy's changes and **Continue** = `false`
  don't reach the device; XMAT logs a warning when the script made either.
- The device gets the end of the response, and its connection can carry the next
  request, before XMAT records that end and runs the script.
- **Stop Capture** ends a response that is still streaming. Its row keeps the body that
  arrived, up to the capture limit, and the time the stream ended. Its Web Response
  script shares the 5 seconds that the proxy has to stop: when they run out, XMAT cancels
  the scripts that are still running and starts no others, and waits 1 more second for the
  responses still being recorded. If one is still being recorded after that, **Stop
  Capture** fails and you can retry it. A cancelled script's code can keep running,
  because XMAT can't terminate it.

XMAT ends any response when the server sends nothing for 100 seconds.

XMAT keeps the server's framing toward the device. A chunked response stays chunked
for HTTP/1.1 devices, including its trailers; `Content-Length` stays `Content-Length`
(updated when a script changes the body). HTTP/1.0 devices never get chunked responses:
a response that the server sent without a `Content-Length`, buffered or streamed, ends
when XMAT closes the connection. HTTP/2 and native HTTP/3 devices get trailers too, but HTTPS devices that
use HTTP/1.1 can't (the HTTPS engine XMAT uses can't send them), so XMAT also drops the
`Trailer` header for them. XMAT forwards and announces only the trailer fields that HTTP
allows after a body (RFC 9110), such as checksums, and leaves out fields such as
`Content-Length`, `Content-Type`, `Host`, `Authorization` and `Cache-Control`. The
capture records the trailers as .NET's HTTP client received them: it can drop fields
that aren't allowed in trailers and normalize the others, so they may differ from the
server's exact bytes.

XMAT decodes only the `chunked` transfer coding. A request whose `Transfer-Encoding`
doesn't end with `chunked` is malformed and gets `400 Bad Request`; one that applies
another coding before `chunked` (such as `gzip, chunked`) gets `501 Not Implemented`.
Neither is forwarded. A server response that uses another coding is replaced with
`502 Bad Gateway` before any of it reaches the device. A request body without a length
(sent chunked, or over HTTP/2 or HTTP/3 without a `Content-Length`) goes to the server without one
too: with chunked framing when the server uses HTTP/1.1, and in DATA frames when it uses
HTTP/2 or HTTP/3. XMAT answers `Expect: 100-continue` itself once the request's headers check out,
and doesn't forward it; it ignores that expectation in an HTTP/1.0 request, as HTTP
requires. A request with any other expectation gets `417 Expectation Failed`. Captures
store the decoded body without `Transfer-Encoding` and keep trailers apart from the
headers (see [Capture files](capture-files.md)).

When XMAT answers a request itself because it can't pass on the server's response, the
capture records that answer as the device received it: its status, headers and empty
body, with the time XMAT sent it. XMAT answers `502 Bad Gateway` when it can't reach the
server or the server uses a transfer coding that XMAT doesn't decode, and `504 Gateway
Timeout` when the server doesn't answer in time. No Web Response script runs for such an
answer, and XMAT logs the reason (see
[Collect debug logs](troubleshooting.md#collect-debug-logs)). XMAT doesn't capture the
requests that it refuses outright: those it answers with `400`, `417` or `501`, or with
the `413`, `408` or `503` of the [request body limits](#request-body-limits).

## Block or bypass hosts

The **Block List** and **Bypass List** are shared by every capture in the current
session, including imported captures and captures created later. Closing a tab keeps
them; exiting XMAT clears them. Each capture's list tabs edit the same lists, so
changes, including **Clear All**, affect every capture.

1. Right-click a host in the connections list, a timeline bar or By Host label, or
   an analysis Per Endpoint summary row or details header.
2. Add or remove that exact host. **Remove** appears only for an existing exact entry;
   the menu notes any other entry that still matches.
3. Use **Actions > Manage Host Lists...** to open the editors even without a selected capture.

The menu key acts on the focused row, not the selected row.

| List | Effect |
|---|---|
| **Block** | Captures requests but does not forward them. Applies to new requests immediately and wins if a host is in both lists. An already-open bypassed tunnel continues until closed. |
| **Bypass** | Skips inspection for new CONNECT tunnels; open connections retain their mode. This covers TLS and clients that place cleartext HTTP or `ws://` inside CONNECT. Tunnels appear only as CONNECT rows. Scripts and path-based block patterns cannot inspect them. Plain HTTP sent directly to the proxy is never bypassed. This is not the Windows proxy bypass list. |

### Entry rules

- A host entry covers every port, but not subdomains. Use `*.example.com` for subdomains.
- DNS names are case-insensitive, but a final dot matters: `example.com.` and
  `example.com` are different entries.
- IP addresses match by address: `[::1]`, `::1`, and `0:0::1` are one entry. A complete
  IPv6 address such as `2001:db8::1:443` is an address, not a host and port.
- Ports are not allowed: `example.com:443`, `example.com:`, and `[::1]:443` are
  rejected with an explanation.
- Entries containing `*` or `/` are glob patterns, such as `example.com/api/*`.
  A colon in a pattern is literal, not a port filter.
- Path patterns compare the path and query as the proxy forwards them, after its URL
  normalization (`/public/../private/x` becomes `/private/x`).
- A Block entry matches the Host header, or the host the proxy connects to in network
  spelling: the target's host when a request names one (`GET http://host/path`), else
  the Host header, with IDN names in `xn--` form and IPv4 in dotted decimal
  (`Host: 0177.0.0.1` also matches `127.0.0.1`). Bypass entries ignore these spellings.
  Captured requests are still shown and exported as received.
- Write IPv6 patterns without brackets, such as `2001:db8::*` or `::1/api/*`.
  A bracketed IPv6 pattern is accepted but never matches, including one that matched
  HTTP/2 traffic in earlier versions.

Analysis endpoints offer host actions only if every request came from the same
captured host. Synthesized telemetry endpoints (such as `inGameEvents`), endpoints
combining hosts, and older data without host provenance explain why no action is available.

## Request body limits

The proxy buffers complete request bodies so capture scripts can inspect or edit
them. Plain HTTP and intercepted HTTPS (HTTP/1.1, HTTP/2 and native HTTP/3) use the same bounds:

- **32 MiB** maximum body size per request.
- **30 seconds** maximum wait without body data.
- **120 seconds** maximum time to receive a body.
- **128 MiB** aggregate budget for observed request-head storage and temporary
  request-body buffering.

A request exceeding the body-size limit receives **413 Content Too Large**. A body
that exceeds either time limit receives **408 Request Timeout**. If concurrent
request observation or buffering exhausts the aggregate budget, XMAT rejects the
request with **503 Service Unavailable**. Rejected requests are not captured or
forwarded. The aggregate budget is an estimated reservation for temporary
request-head and body staging allocations, not a process-wide memory cap. It can
reserve more than the body length: HTTPS buffering can reserve up to about three
times the body size, while plain HTTP buffering is about twice the body size.
Head-storage reservations are released when the request completes, or when a
WebSocket session ends; body staging reservations are released after assembly.
The budget does not account
for bodies retained while scripts, capture processing, or origin forwarding use
them, Kestrel's connection buffers, or temporary arrays awaiting garbage
collection.

## View WebSocket messages

WebSocket connections through the proxy are captured automatically. Both `ws://`
and `wss://` are supported, including clients that place a cleartext `ws://`
upgrade inside CONNECT. The inner handshake is recorded with its HTTP transport
scheme (`http` or `https`); `ws` or `wss` identifies the WebSocket endpoint.
A CONNECT row changes to `http` only after a valid cleartext HTTP request is
recognized. Bypassed CONNECT tunnels remain opaque.

Inside an inspected cleartext CONNECT tunnel, the inner `Host` and any absolute
request target must agree with the CONNECT authority. A well-formed mismatch
receives a local **421 Misdirected Request**; a malformed authority receives
**400 Bad Request**. Neither reaches an origin. A rejection before the Web
Request policy runs has no capture row; a rejection found when the target is
rechecked after that policy runs is recorded.

1. Open the capture's **WebSockets** tab to see messages in send/receive order.
2. Filter by **direction** (client to server or server to client) or **message type**
   (text, binary, or close).
3. Select a message and inspect its payload as **text**, formatted **JSON**, or
   **hexadecimal** bytes. One preview, prepared in the background with the limits of
   [body previews](#body-previews), fills the three tabs: a text message is read as
   UTF-8, and the **Hex** tab shows at most the first 64 KiB.

Only the most recent messages are retained: up to **5,000 messages or 32 MB of
payload per capture**, whichever limit is reached first. Individual payloads are
captured up to **1 MB**; the preview of a cut payload says so and shows no JSON tree.
WebSocket messages are **not saved to or loaded from `.XMATCAP` files**.

## Stop proxying safely

1. Use **Stop Capture** to stop the local listener. Active proxy connections are
   canceled and new requests are no longer forwarded; captured data is retained
   when stopping and restarting. A response that is still streaming is recorded with
   the part of it that arrived (see
   [Streaming and large responses](#streaming-and-large-responses)). If a GUI replay
   is currently sending through this exact capture, Stop cancels and drains that
   replay first; no separate **Cancel replay** action is required. Export, analysis,
   direct replay and replay through another capture still keep Stop unavailable.
   If cancellation and recording drain exceed their bounded budget, Stop reports
   Busy and a later retry retains the same ownership. Once that replay has drained,
   normal proxy shutdown remains separately retryable: if required streamed-response
   finalization outlasts its grace, Stop reports the failure, leaves the capture open
   and available to Stop again, and a later retry finishes after the work ends. A replay
   cancelled for the requested Stop or destination change reports its recorded/planned
   counts, warns that an in-flight request may be unrecorded, and says that no Direct
   fallback was used; it never claims that the capture already stopped.
2. To restore normal console routing, use **Disable Xbox Proxy**. This reboots the kit.

If stopping takes more than half a second, a progress dialog shows the shutdown
phase and pending capture callbacks or UI updates while the app remains responsive.

**Warning:** a console with proxying still enabled cannot successfully use Xbox
services while XMAT is not proxying for it. Service status checks may become "unknown."

![Console showing unknown service status after the proxy listener stops](../ReadmeImages/11.png)

The **Edit > Preferences > Web Proxy > Prompt to disable Xbox proxy on close**
setting applies immediately to existing tabs. When enabled, closing a device tab
or exiting XMAT (including **File > Exit** and the window close button) prompts for
each reachable console whose proxy is enabled. **Disable proxy** disables proxying and
reboots the console; **Keep proxy** leaves settings unchanged. With **New look** off,
these are **Yes** and **No**. Clearing **Always prompt when closing** in the prompt
turns the setting off. Imported read-only captures do not prompt.

Tabs left open when XMAT exits are remembered and reopened, in the same order, at the
next start. Their connections lists remain empty until proxying resumes.

![Remembered capture tab reopened after restarting XMAT](../ReadmeImages/12.png)

For unexpected exits and Local PC proxy restoration, see
[Troubleshooting](troubleshooting.md#if-xmat-closes-unexpectedly).
