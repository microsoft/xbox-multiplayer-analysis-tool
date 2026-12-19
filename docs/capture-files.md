# Capture files and sanitized export

[Back to README](../README.md)

Save captures for later, import traces from other tools, and export copies for sharing.

## Prerequisites

Open XMAT and select the capture you want to export. Exports also work while a capture
runs: sessions whose response is not complete yet are skipped, and the confirmation
says how many. Loaded and imported web captures are supported.

## Save, load, import, or export

1. Choose the appropriate **File** menu command.
2. Select the source or destination file.
3. Check the resulting capture tab or exported file.

| Menu option | What it does |
|---|---|
| **Save Captures** | Saves all open web proxy and network trace captures to an `.XMATCAP` file |
| **Load Captures** | Opens an `.XMATCAP` file in read-only tabs |
| **Import** | Opens a Fiddler `.SAZ`, HTTP Archive `.HAR`, or network `.ETL` trace in a read-only tab; re-importing the same-named web archive replaces that tab's data |
| **Export Selected Tab...** | Exports every session of the selected web proxy capture to `.XMATCAP`, `.SAZ`, `.HAR`, or a sanitized archive, as chosen in the save dialog |
| **Export Selected Tab Sanitized...** | Exports a sanitized `.SAZ` or `.HAR` copy without changing the original |

You can also drag `.XMATCAP`, `.SAZ`, `.HAR`, or `.ETL` files onto the main window.
**WebSocket messages are not saved to or loaded from `.XMATCAP` files.**

**Expected result:** loaded/imported captures appear in read-only tabs; exports are
written to the selected destination.

### Export selected or visible sessions

In a capture list, right-click a request and choose **Export Selected Sessions...**
(the selected requests) or **Export Visible Sessions...** (every request that the
status, host, method and process filters show). XMAT confirms how many sessions it
will export, then asks for the file; the save dialog's file type chooses an
`.XMATCAP` subset (the original rows, ids and columns), a `.SAZ` archive or a
sanitized `.SAZ`. A file name that does not end in the chosen type's extension is
refused with an explanation and the save dialog opens again; nothing is written. The
completion message reports **Exported N of M sessions**, where M counts the capture's
sessions when the export started, and any sessions it skipped. An existing file is
replaced only after you confirm it in the save dialog and the export completes. XMAT
never replaces a capture open in a tab, including the `.SAZ` an imported tab was read
from or another name for the same file. While an export runs, the capture cannot be
stopped. `xmat export` makes the same exports from the command line (see
[Command line](cli.md)).

An exported file can be opened only by your Windows account, also when it replaces a
file, and so can the temporary folder next to it that XMAT writes it in. On storage
where Windows cannot restrict access (such as FAT drives or some network shares), XMAT
asks before exporting there; if you agree, the file is exported without that
protection and the completion message says so. The answer covers only that export;
`xmat export` never exports there.

A `.SAZ` export also keeps XMAT's own values as session flags: the request number,
connection id, exact request and response times, scheme, request path (with its
query) and client IP address. For a non-CONNECT HTTP or HTTPS request with an
origin-form target (`/path?query`), it writes an absolute request-line URL using
the exported `Host` header, so Fiddler recognizes HTTPS. It does not normalize
the path or query. A missing, duplicated, folded or invalid Host leaves the target
unchanged; XMAT does not guess from the stored host/port columns. CONNECT,
already-absolute targets, `*`, unknown schemes and invalid URLs are unchanged.
The `x-xmat-request-target-form=origin` flag lets XMAT restore the original
origin-form request line. Ordinary exports also record `x-xmat-request-host` and
`x-xmat-request-port` for those rows, preserving the stored columns even when
they differ from the Host header. XMAT's import restores each value whose flag is
present and valid, and otherwise reads the archive as Fiddler wrote it.

A `.SAZ` export writes each message's start line and headers as Latin-1, one byte per
character, unless one of their characters is above U+00FF, such as a `€` that a device
sent in UTF-8. That message's start line and headers are then written as UTF-8, without
a byte order mark, and its `x-xmat-request-header-encoding` or
`x-xmat-response-header-encoding` flag is `utf-8`, so XMAT's import reads back the text
the capture stored. Bodies are written as they are. The flags describe how the archive
stores the text, not how a device sent it, and other tools don't necessarily read them.
Text that neither encoding can hold, such as an unpaired surrogate, is never replaced:
the export fails with an error instead.

### Streamed responses

A response body that passes the capture limit (see
[Streaming and large responses](web-proxy.md#streaming-and-large-responses)) is captured
only up to the limit, and the response pane says where it was truncated: "Capture
truncated at 32 MB; additional bytes are not captured." XMAT keeps forwarding the rest of
the body to the device. The stored headers stay as the server sent them, so a
truncated body can be shorter than its `Content-Length`. Trailer fields that followed a
response body are listed under its headers. `.XMATCAP` files keep both in two optional
columns of the `WebProxyConnections` table: `ResponseTrailers` (the trailer lines) and
`ResponseBodyTruncatedAt` (the body bytes kept; 0 when the body is complete). Captures
saved without these columns load with complete bodies and no trailers. A `.SAZ` export
writes them as the `x-xmat-response-trailers` and `x-xmat-response-body-truncated-at`
flags, which an import restores when they are valid; trailer text that isn't valid
header lines is kept as it is. A sanitized `.SAZ` keeps the truncation but never writes
the trailers (see below). Exports of a running capture skip a response that is still
streaming, as they skip any response that is not complete yet.

### Process information

Web proxy captures on a PC record the program that opened each connection (see
[Filter by process](web-proxy.md#filter-by-process)): its image name, never its path,
its process id and start time, and whether XMAT identified it on this PC or read it
from an imported archive. `.XMATCAP` files keep it in four optional columns of the
`WebProxyConnections` table (`ClientProcessName`, `ClientProcessId`,
`ClientProcessStartTime` and `ClientProcessStatus`). Captures saved without these
columns, `.SAZ` archives without process metadata and traffic from consoles or other
devices show **Unknown** or **Remote device**.

A `.SAZ` export writes each session's program to its metadata as Fiddler does, in
`x-ProcessInfo` (`name:pid`), with XMAT's `x-xmat-clientprocess-starttime` and
`x-xmat-clientprocess-status` flags. **Import** reads `x-ProcessInfo` whatever its
case, keeps only the image name if it includes a path, and treats the result as
imported metadata, not as a program on this PC. A `:pid` suffix counts only when it
is a positive number; a value XMAT cannot use leaves the session without process
information. A sanitized `.SAZ` omits all three flags (see below).

Web proxy sessions also keep a descriptive `Egress` value: `not-forwarded`, `direct` or `upstream`; missing or malformed
historical values read as `Unknown`. It describes the route attempted or used, not proof that delivery completed.
The optional `WebProxyConnections.Egress` column and the `x-xmat-egress` SAZ flag carry only that value. Ordinary and
sanitized SAZ exports preserve it. They never carry a gateway address, credential reference, password or authorization
handle. Gateway configuration itself remains only in per-user application settings, so loading a capture or archive
cannot resolve credentials, configure egress or start networking.

If a new `.SAZ` import fails, XMAT reports the error and removes only the tab created
for that attempt. If re-importing a same-named `.SAZ` fails, the existing tab,
selection, and data stay unchanged. Retry without restarting XMAT; details are in
`application.log` in the application's `Logs` directory.

XMAT checks capture files before reading them and never changes them:

- A `.XMATCAP` file may contain only the tables and columns that XMAT writes, plus
  extra untyped, TEXT or INTEGER columns, which can be empty (NULL). A file with any
  other table, index, view, trigger, constraint or generated column, or with a schema
  larger than XMAT supports, is refused. So is a file that another program has open
  for writing, or one with SQLite journal or write-ahead log files next to it
  (`-journal`, `-wal` or `-shm`): open a clean capture that has been closed or
  exported instead; XMAT leaves those files unchanged. A capture in a location where
  Windows cannot report a normalized path, such as some network shares, is refused
  too; copy it to a local folder first. If loading fails, the open tabs are unchanged.
  While a capture is open, XMAT reads only that file, and other programs can read it
  but not change it. A loaded capture reuses the read-only tab of the same device
  instead of opening a duplicate, and closing the last tab that shows a file releases
  the file. While a network capture is running, a loaded tab for the same device shows
  its new packets only from when the tab opens or reloads; packets that arrive while
  the file loads appear in the running capture's tab, and every packet is still saved.
- A `.SAZ` archive's directory is checked before it is read: an archive that lists
  more than 750,064 files, has a directory larger than 80 MiB, spans several disks or
  has an inconsistent directory is refused.
- Each request or response in a `.SAZ` may have at most 16,384 header lines and 16 MiB
  of header data (its first line, the header lines and the empty line that ends them);
  a larger message stops the import rather than being truncated. Malformed header
  lines and incomplete frames are skipped, and the status bar notes that data was
  skipped. A session whose malformed header lines were skipped keeps only its valid
  lines, and its header history is uninspectable, so a sanitized export leaves its pair
  out (see below). A request whose request line, other than a `CONNECT`'s, names an absolute
  `http`, `https` or `ftp` URL with a valid host name or address and a port from 1 to
  65535 takes its scheme, host and port from that URL, as HTTP requires, even when its
  `Host` header is missing, malformed or names another host; its request line and
  headers are kept as they are. Any other request line, such as one with a path, `*`
  or a `CONNECT`'s target, gives an unknown scheme, shown blank rather than guessed,
  and its request can't be replayed. Earlier versions of XMAT showed the method
  instead for a path, `*` or text that is no URL, `http` for a `CONNECT`, and
  otherwise what .NET read as the target's scheme, such as `file` for a drive or UNC
  path; captures they saved keep it. A request with neither such a URL nor a usable
  `Host` header is imported without a host, and the Block and Bypass actions do not
  apply to it. Analysis names a request that has a host by its `Host` header when it
  has one, even an empty one, and otherwise by that host, and a request without a host
  by an empty host. It analyzes a request named by an empty host, or whose scheme is
  unknown, with its path only.
- A session's client address (its `x-clientip` flag) is kept as written, except that
  an IPv4 address written in its IPv6 form, such as `::ffff:10.0.0.1`, is kept as
  `10.0.0.1`. A session without the flag has the address `0.0.0.0`, and an archive
  with a flag that has no value is malformed and is not imported.
- A message's start line and headers are read as Latin-1, one character per byte, so a
  byte from 0x80 to 0xFF shows as that character rather than `?`, or as UTF-8 when
  XMAT's `x-xmat-request-header-encoding` or `x-xmat-response-header-encoding` flag for
  that message is `utf-8` (see above). Either way, header syntax is checked on the
  bytes. A session whose encoding flag has another value or appears with different
  values, or whose bytes aren't valid UTF-8 under a `utf-8` flag, has an uninspectable
  header history; that message's text stays Latin-1, which keeps every byte. A line of
  such characters alone, such as 0x85 or 0xA0,
  is a malformed header line rather than the empty line that ends the headers. A header
  name may contain an apostrophe, as HTTP allows. Each header line is kept in its order
  and with its name as written, its value without the spaces around it, so a name that
  repeats keeps each of its lines: two `Set-Cookie` lines stay two, though their dates
  hold commas. The import and analysis look a header up with the lines of a repeated
  name joined by commas, as before; replay and `--verify` take the last line of a
  repeated name instead, as in a capture that XMAT recorded. Earlier versions joined
  the lines of a repeated name with commas on import; a capture saved from such an
  import keeps them joined. A time with an offset or `Z` is read as that instant; one
  without, as XMAT's own exports write it, is this PC's local time. A duration is the
  time between two instants, also across a daylight saving change, and exports keep it.
  A time is read as unknown when it is the start of the year 1 without an offset, which
  Fiddler writes for a timer it never set and XMAT's exports for a time they do not
  know, or when it names no instant this PC can show as a local time, such as the first
  hours of the year 1 in UTC, read in a time zone west of UTC. An unknown time stays
  unknown when the capture is saved, exported or reloaded. Analysis and the timeline
  leave out a request whose time is unknown or earlier than 1601, which includes the
  year-1 times that earlier versions of XMAT saved for unknown times.
- XMAT stores each request and response head with the empty line that ends it, and
  Save Captures and Load Captures keep heads exactly. A `.SAZ` export writes each
  stored head unchanged. Characters inside header values, double quotation marks
  included, are kept.

An IPv6 zone identifier in a captured destination is retained as capture data. The
Replays preview shows that retained, escaped and bounded destination and marks it as
unsupported for replay; analysis also keeps the zone in its URL. XMAT does not put a
zone into an HTTP `Host` header, CONNECT target or TLS server name. It refuses to send
any such destination, or to export it as executable cURL, rather than silently choose
another interface. Request-file save and load retain the exact zone spelling as data,
but do not grant permission to send it.

### Header history

Each web session records what is known about its header history, which a sanitized
export relies on (see [Export a sanitized capture](#export-a-sanitized-capture)):

- **No known loss**: XMAT captured the session itself, or the file it came from recorded
  that no header lines were lost when it was stored. This is not proof that none were
  lost before.
- **Unknown**: nothing recorded it, as in captures and archives saved before XMAT
  recorded it and in archives from other tools, such as Fiddler. Earlier processing may
  have dropped header lines without a trace.
- **Uninspectable**: an import left header lines out or couldn't trust how they were
  encoded (see above).

`.XMATCAP` files keep the state in the optional `HeadersUninspectable` column of the
`WebProxyConnections` table: `0` for no known loss, `-1` for unknown and `1` for
uninspectable. A capture saved without the column has an unknown history; NULL or any
other stored value counts as uninspectable. A `.SAZ` export, sanitized or not, writes
the state as the `x-xmat-headers-uninspectable` flag with the same values. An import
reads that flag whatever its case: an archive without it has an unknown history, and a
value other than `-1`, `0` or `1`, or values that differ, count as uninspectable. Header
lines that the import itself leaves out always make the session uninspectable, and a flag never clears an unknown or
uninspectable history.

An XMAT-written HAR stores `_xmat.headerHistory` under the `xmat-har/1` schema. It writes `uninspectable` for an
uninspectable state and `unknown` for both unknown and no known loss. Import honors only `uninspectable`; an absent
field, `unknown` or `noKnownLoss` becomes unknown because HAR heads are synthesized. Any other value or type under the
recognized schema becomes uninspectable, while an `_xmat` object without that schema is ignored. HAR never promotes a
session to no known loss.

Wherever two states meet, the more cautious one wins: uninspectable over unknown over no known loss. Saving and copying
keep each session's state. SAZ export keeps it exactly; HAR export preserves uninspectable and conservatively writes
the other states as unknown. Adding live sessions to a capture never changes the state of the sessions already in it.
A tool that drops XMAT's flags, fields or columns drops this record too: such a session's history is then unknown, even
if it was uninspectable.

### Replays saved by xmat

`xmat replay` and `xmat compose` with `--save-saz` also save their sends as
`replays.saz`, which **Import** opens like any other `.SAZ`. Session flags name each
send, as [Command line](cli.md) lists them. Three say how a send went out, never to
what or with what: `x-xmat-replay-transport` (`connect-to` or `proxy`, never the
endpoint or the proxy) for a send that was not direct,
`x-xmat-replay-client-certificate-configured` (`true`) for a send that could offer a
client certificate, never which certificate or whether one was sent, and
`x-xmat-replay-windows-auth-configured` (`true`) for a send that could answer with
Windows authentication, never whether the server asked or authentication succeeded.
The request of such a send is saved without the `Authorization` header that Windows
authentication added, and the `WWW-Authenticate` and `Proxy-Authenticate` headers of its
response keep only the scheme names of their `Negotiate`, `NTLM` and `Kerberos`
challenges, without their tokens; other challenges are saved as received.

A raw send of `xmat compose --raw` is saved normalized, as other replayed sends are: its
method and HTTP version as sent, with its target in absolute form, the target origin in
ASCII followed by the path and query as sent; `Host` first, written as that origin's
authority whatever `Host` the request had; its other fields without the spaces around
their values; a chunked body's `Transfer-Encoding` replaced by `Content-Length` with the
decoded length; and the decoded body. Only `replays/NNNNN/request.http` holds its exact
bytes, the request as attempted. Its session has two
more flags: `x-xmat-replay-raw` (`true`) and `x-xmat-replay-request-write` (`none`,
`partial`, `uncertain` or `complete`): how much of the request XMAT handed to the
connection, never proof of what the server received.

XMAT keeps the origin that a replayed send inherits, the one that it was captured,
saved or first sent for, only in memory with its row in the **Replays** tab, so that a
later send of it to another origin asks for consent. Saved and exported captures do not
keep it.

## Capture text markers and marked copies

Current `.XMATCAP` files carry SQLite `user_version = 1`, which means XMAT
stored their text literally. This is a storage classification only; it does
not certify that every attempted network byte was transmitted or recorded
without omission. An older or foreign file with marker `0` is
**AmbiguousUnmarked**. XMAT opens it read-only and uses every stored character
unchanged, with a warning: adjacent double quotation marks may be original data
or may have been added by an older XMAT version. Any `user_version` other than
0 or 1 is unsupported and refused before SQLite opens.

| Stored-text source | View and analyze | Import into a live marked session | Sanitized export |
|---|---|---|---|
| Marked (`user_version = 1`) | Proceed without a warning. | Allowed literally. | Allowed. |
| Unmarked (`user_version = 0`) | Preserve the stored text and warn that its historical interpretation is ambiguous. | Refused. | Refused; create and open a marked copy first. |
| Unsupported `user_version` | Refused before SQLite opens. | Refused. | Refused. |
| Unclassified/custom source | Treat as ambiguous and fail closed. | Refused. | Refused; use a marked native capture. |

Replaying a request, saving it as a request file and exporting it as a cURL script
use its stored text too. The GUI refuses them for an unmarked capture; create
and open a marked copy first. `xmat replay`, `xmat save-request` and `xmat curl`
use an unmarked capture's text as stored only with `--accept-stored-text`, for
that run's input alone (see [Command line](cli.md)).

Create a separate marked copy from the command line:

```text
xmat mark-capture-text INPUT --out DIR --interpret as-stored|legacy-one-layer
```

`as-stored` preserves the file's stored values. `legacy-one-layer` is
explicit: it accepts only TEXT values that are strict UTF-8 and whose every run
of `"` has even length, then removes one quote-doubling layer. The source
remains unchanged, extension columns are untouched, and marker 1 is written
only after the selected interpretation succeeds. XMAT never guesses an
interpretation and never applies this repair to a Fiddler archive or request
file.

Versions before capture-text fidelity cannot reliably filter a marked capture
whose device name contains a double quotation mark, so such a tab can appear
empty; open it with the current XMAT version.

## HAR 1.2 import and export

XMAT imports strict UTF-8 HAR 1.2 as read-only web sessions. Header arrays retain their order, casing and duplicates.
HAR supplies decoded text and resource content rather than wire bytes, so XMAT stores a normalized operational HTTP
view and a sensitive `xmat-har/1` sidecar with the original claims, generated availability and conservative header
history. The `_xmat` object carries its `schema`, `headerHistory`, `availability`, optional private `requestBody` and
qualified compatibility `claims`, plus retained source members whose names start with `_`. Those retained members are
untrusted claims carried only when ordinary HAR export re-emits stored claims, never by derived or sanitized output.
The sidecar distinguishes available, present-empty, missing and params-only bodies and records whether bytes came from
UTF-8 text, standard HAR base64 or XMAT's private request-body form. Body payloads are stored once in the session body
columns, not duplicated in the sidecar; the sidecar retains body shape, representation and encoding choices. It is raw
capture content, not authority to replay, configure or send.

Response content is never decompressed again during import. Standard plain text is transcoded to UTF-8; standard
base64 is decoded once. Stale `Content-Length`, transfer framing and content-coding fields are removed from the
operational head when they no longer describe those bytes, while exact source headers remain in the sidecar. A private
`_xmat.requestBody` instead represents transfer-decoded entity octets and keeps a coherent `Content-Encoding` claim.
`status: 0` remains an unavailable response, not an HTTP status line or observed zero latency. Page objects and
`pageref` are dropped together and the imported tab reports that loss.

HAR parsing is atomic and bounded: 512 MiB input, 64 JSON levels, 100,000 entries, 262,144 JSON tokens per entry,
4,194,304 tokens per file, 128 MiB encoded/retained entry budgets, 256 MiB aggregate retained data, 16,384 headers per
message and 16 MiB for each reconstructed HTTP message including its decoded body. Keys, containers and scalars each
cost 64 bytes plus a conservative UTF-16/byte payload charge before allocation. URLs are at most 64 KiB, property names
256 UTF-8 bytes, JSON numbers 1,024 bytes and other scalar strings 1 MiB. A retained number whose text is not its
canonical decimal form, such as one with an exponent, costs 256 bytes of fixed overhead plus its length. The first
bound reached wins; these independent limits do not guarantee that a file can hold 100,000 maximum-sized entries.
String limits use unescaped UTF-8 units. Stored sidecars
may use up to 1,024 additional generated envelope tokens while source claims remain capped at 262,144 tokens. Encoded
JSON bytes, UTF-16 storage and bounded writer scratch are limited separately. Invalid or
over-limit stored metadata refuses HAR or SAZ interpretation; `.xmatcap` copy preserves the bounded opaque value
verbatim without granting provenance. The 512 MiB input and 100,000-entry values are ceilings, not capacity promises:
structural and UTF-16 overhead also consume the 256 MiB retained budget, so the first limit reached wins. For example, a
63.5 MiB HAR with 40,000 small entries can be refused by the retained-data limit.

Common producer differences are normalized per entry and counted: HTTP versions are case-insensitive, an empty version
stays unknown while the operational start line uses explicitly synthetic HTTP/1.1, `postData.text` wins over
simultaneous params, known HTTP/2 pseudo-headers are omitted from the operational head, missing or invalid phase timing
data makes timing unavailable, a missing content MIME type stays unknown, and an invalid advisory `content.size`
becomes unknown while its original claim remains in the sidecar. `ws` and `wss` entries are parsed against every
resource budget, then skipped with a counted warning.

Structural corruption still refuses the whole import: missing required objects or incompatible member types, duplicate
JSON keys, invalid UTF-8 or surrogate escapes, a `log.version` other than `1.2`, non-HTTP/WebSocket URLs, unsupported
body encodings or HTTP version strings, contradictory standard/private request bodies, decoded base64 expansion,
`startedDateTime` without a full ISO 8601 date-time and offset, non-ASCII text after `HTTP/`, C0/DEL or line injection
in operational start/header values, and any resource limit. No earlier entry is published when a later one fails.

Ordinary HAR export preserves a valid imported phase-timing tuple. XMAT-native captures have an elapsed total but no
trustworthy HAR `send`, `wait` and `receive` phases, so export refuses them unless the user explicitly accepts zero
phase placeholders. The output marks those placeholders and keeps XMAT's elapsed value only as a qualified `_xmat`
claim. Native response bodies are already transfer-decoded; export content-decodes supported gzip, deflate and Brotli
once and writes standard base64 resource content. Unsupported, malformed, truncated or oversized content refuses the
whole ordinary HAR export. Binary request bodies use the private `_xmat.requestBody` field and are reported as an
interoperability loss. A stored sidecar whose `claims._xmat` is present but null, non-object, missing the
`xmat-har/1` schema or using another schema refuses HAR export instead of being restamped. `.xmatcap` and CSV copies
keep treating the bounded sidecar as opaque. Export reconstructs semantic body content from the stored session bytes
and sidecar representation, not the source JSON escaping, and never reconstructs a body marked omitted. When content
MIME is unknown, derived HAR writes required `content.mimeType: "x-unknown"` without inventing an HTTP `Content-Type`.
Missing and params-only bodies remain unavailable in derived output: no text is emitted, `bodySize` is `-1`, and
`_xmat.availability` retains the reason. A valid known HAR `content.size` remains as a marked claim; unknown size is
`-1`. Present-empty bodies remain available with zero bytes. Unavailable-body reasons are limited to `missing`,
`params-only`, `status-zero`, `not-kept` and `uninspectable`; unrecognized stored reasons refuse interpretation without
being echoed. An unrecognized or contradictory stored content-size interpretation refuses HAR interpretation without
being echoed; a missing one is derived from the size claim. Sanitized status-zero output always uses
`content.mimeType: "x-unknown"` rather than copying the raw MIME claim.

HAR export restores an unknown imported protocol as `""`. SAZ requires a parseable start line, so ordinary and
sanitized SAZ write synthetic HTTP/1.1 and preserve an XMAT metadata marker that the protocol was unobserved. The
counted `export.saz.synthetic-http-version` warning reports that loss; an XMAT re-import keeps the unknown-version fact.
GUI summaries, CLI JSON and MCP receipts expose `syntheticHttpVersionSessions`, counting each affected row once.

HAR does not carry response intervention provenance. Imported HAR sessions report `Unknown`, and XMAT ignores even a
recognized `_xmat.responseIntervention` claim. Use `.xmatcap` or SAZ when that provenance must survive export.

Sanitized HAR uses the same sanitizer as sanitized SAZ. It never copies the raw sidecar, source cookies, comments,
page data, server/connection fields or extension objects. Only sanitized URL/header/body representations and generated
availability and conservative header history are written. Automatic scanning remains best effort; review the file
before sharing.

## Export a sanitized capture

1. Select the web proxy capture to share.
2. Choose **File > Export Selected Tab Sanitized...** (or export selected or visible
   sessions and choose the sanitized file type), confirm, and select a destination.
3. Review the completion dialog's redactions, omissions and warnings.
4. **Review the exported archive manually before sharing.**

Sanitization is per export, not a preference. Ordinary exports and native
**Save Captures** remain unsanitized. Only the chosen sessions are exported;
the original capture is not sanitized in place. A sanitized archive keeps XMAT's
request numbers, connection ids, times and schemes, but not the client IP address,
the raw request path, the client process or response trailers. Sanitized SAZ keeps each
session's exact header history; sanitized HAR writes `uninspectable` or conservative
`unknown` as described in [Header history](#header-history).

The same absolute-request-line conversion runs **after sanitization**, using only
the sanitized Host (including `redacted.invalid` when the session was made opaque).
It records the origin-form marker but not the original host/port columns or raw
target. XMAT import restores the sanitized origin-form line and path, with the
host and optional port from the sanitized header; it never restores removed data.

### Sessions with an unknown header history

A session whose header history is unknown is sanitized from the data that is stored,
like any other session, but earlier processing may have dropped header lines, and with
them context, such as a field's name, that would have identified a value as a secret.
Such a value can remain in the archive. Before it writes anything, the confirmation
warns how many of the sessions to export have an unknown history, from their stored
state alone. The completion dialog, and `xmat export` as the warning
`export.sanitization.header-provenance-unknown`, report how many of the exported
sessions have one: "Header history is unknown for N exported sessions. Earlier
processing may have discarded context needed to recognize secrets. Sanitization
inspected the data available; review the archive before sharing." The warning doesn't
stop the export. A session whose history is uninspectable is left out instead (see
[Omissions and processing limits](#omissions-and-processing-limits)). Native saves and ordinary SAZ exports carry the
exact state without this warning, and sanitized SAZ keeps it too. HAR export preserves `uninspectable` and writes every
other state as `unknown`.

An unmarked or unclassified selected capture is refused before export work
starts. Create a marked copy with `xmat mark-capture-text`, open that copy, and
export it instead.

### What is inspected

The exporter redacts recognized credential/cookie headers, sensitive query and form
parameters, URL credentials, sensitive JSON/XML fields (including OAuth device codes
and private JWK members), and common token/private-key patterns in text.

Credential discovery covers headers, URLs, forms, and structured fields before
either direction of a session is written. This includes decoded Basic/userinfo
components, token parameters, and individual cookies from repeated or combined headers.
Header names are case-insensitive and repeated headers are retained. Header and trailer
values are learned as stored, apart from the spaces and tabs around them; a learned
value that starts or ends with other whitespace, such as a no-break space, is also
learned without it. Stored header text can't show whether its bytes were meant as
Latin-1 or UTF-8, and an import's encoding flag can be absent or forged, so a learned
value whose characters are all Latin-1 but not all ASCII is also learned as the other
readings of its bytes, with and without such whitespace at their edges: the UTF-8 text
its Latin-1 bytes form, when they're valid UTF-8, and the Latin-1 reading of its UTF-8
bytes. These strict conversions never substitute a character, and nothing further is
derived from them. Every form counts toward the pair's limits (see
[Omissions and processing limits](#omissions-and-processing-limits)).

JSON keys and query/form parameter names are inspected. Learned values in names are
masked when long (at least eight characters) or numeric identifiers (at least four
digits); short and recognized schema labels are preserved. Renamed JSON keys use
collision-safe names. Xbox profile IDs/display names, recognized structured-body
credential echoes across a request/response pair, and client-IP metadata are masked.
Client process metadata (`x-ProcessInfo` and XMAT's process flags) is never written;
each session for which an ordinary export would write any of it counts as one
redaction. Response trailers (`x-xmat-response-trailers`) are never written either,
because their values can hold secrets. They're inspected like response headers first,
so a secret in a trailer is redacted wherever either message echoes it; each trailer
left out counts as an omitted header. Trailer fields inside a captured chunked body are
inspected the same way before the chunk framing is removed.
JWT recognition does not depend on a particular encoded-header prefix. Standalone
Xbox credentials and PGP private-key armor are recognized.

### Formats and framing

- JSON, XML, URL-encoded forms, and plain text are inspected. Gzip, deflate, Brotli,
  and declared character encodings are supported.
- Exported text is UTF-8 with updated HTTP framing, including bodyless
  HEAD/CONNECT/1xx/204/304 responses.
- Genuine chunk framing is decoded before scanning; already-dechunked captures
  remain supported. Ambiguous or malformed framing is omitted, but a trailer section
  that can't be read to its end discards the pair (see below).
- Sensitive namespace URLs are remapped consistently in XML. Password-input
  values in inspected XML are redacted.
- Percent-encoded paths and nested URI/form values are inspected through at most
  eight decoding passes, preserving untouched values' original representation.
- Invalid UTF-8 or excessively nested URL/form components are redacted without
  discarding unrelated components or aborting the archive.
- URLs are compared literally and with form decoding, preserving literal `+` and
  matching credentials spanning path segments.
- Learned values in URL authorities use a valid replacement host. Structural Host
  and generated Content-Type headers are not subject to echo replacement.

### Omissions and processing limits

Unsupported content (including binary, HTML/XHTML, and multipart bodies), malformed
structured data, JSON/XML nesting beyond 64 levels, unknown compression/character
encodings, and bodies exceeding the **4 MiB** inspection limit are omitted rather
than copied unchecked. A body over the limit that still has its chunked framing, as
in some imported archives, discards its whole pair instead (see below), because its
trailer fields can't be read. XMAT's own captures store decoded bodies, so a large
body there is only omitted, and its response's stored trailers are still inspected.

Scanning has a finite work budget and remembers at most **64 distinct sensitive
values or representations**, each up to **4,096 characters**, per request/response
pair. A response's trailers share its work budget, and the values learned from them
count toward the pair's limit. XML discovery includes individual values and sensitive
containers' combined text. Learned values are matched at token boundaries and reset
before the next pair.

If credential discovery exceeds capacity, scanning exhausts its work budget or
regex timeout in either pass, a header or trailer value has a character that HTTP
doesn't allow in it (a control character other than tab, or a character above
U+00FF), a header or trailer line isn't a valid header field (such as a line without a
colon), a start line has a character above U+00FF, as for header values, the session's
header history is uninspectable because an import skipped some of its header lines or
couldn't trust its header encoding (see [Header history](#header-history)), or a
chunked body's trailer section can't be read to its end, partial output is discarded. The pair's original URLs, headers, and bodies are
replaced with minimal HTTP framing. Large authorization values or profile batches can
therefore lose diagnostic content; these limits do not guarantee diagnostic
completeness.

The completion dialog reports redactions and omissions, and how many sessions have an
unknown header history; SAZ session metadata identifies omitted request/response bodies. Exports can retain headers exceeding the
import limits (16,384 lines or 16 MiB, see above); XMAT refuses to import such an
archive rather than truncating it.

### Cancellation and failures

Longer exports show a progress window with the current step and Cancel. Cancel,
Escape, or closing that window requests cancellation and waits for the worker and
cleanup before releasing the operation guard. An existing destination is replaced only
after a complete export, not on cancellation or failure; one that another program has
open is reported and left as it is. An `.XMATCAP` export fails with an error and
leaves nothing behind when its temporary file, in a folder next to the destination,
would have a path longer than Windows' 260-character limit; choose a shorter folder.
`.SAZ` exports are not affected.

### Review before sharing

**Sanitization is best-effort detection, not a guarantee of anonymity.** Arbitrary
unnamed secrets, custom encodings, and unrecognized identifiers may remain.
Nonsensitive service endpoints, paths/values, timing, and request IDs are retained
for diagnosis.

HTTP header names, XML element/attribute names, and protocol method/version tokens
are not identifier-scrubbed. Arbitrary percent-encoded text outside URL/form contexts,
unrecognized identifier fields, and JWTs joined directly to ordinary letters can
remain. Short learned values can also redact benign data. Review the archive and
explicitly decide which identifiers your sharing scenario requires removing.

Sanitized capture export does **not** sanitize
[analysis report exports](live-trace-analysis.md#export-an-analysis-report).
It also does not create or sanitize AutoResponder rule files. Rule saves are separate, full-fidelity files whose
existing explicit sensitive-content consent and inactive-import review remain required; a generalized lossy rule
template format is not implemented.

## SAZ interoperability checks

For maintainers changing SAZ import/export, verify the archive with the **installed
Fiddler Classic reader**, not just XMAT's importer. Record Fiddler's file version
and SHA-256 with the results. Do not update, repair, reinstall, or download Fiddler
for this check. If it is unavailable, report the interop check as blocked.
Loading its reader assembly does not require launching either GUI, enabling a
proxy, or changing certificates.

Use generated captures under an external temporary directory and delete them
after each run. Never add real captures to tests, the repository, or reports.
An explicitly authorized local check may report method, scheme, and host only;
keep request paths, queries, headers, bodies, and tokens out of output.

1. Generate a synthetic archive with `POST /probe HTTP/1.1`, `Host: example.test`,
   an `x-xmat-scheme=https` session flag, and complete `SessionTimers` metadata
   (as written by `FiddlerSazHandler`). Incomplete timer fixtures can make Classic
   display an error dialog even with the reader's verbose argument set to false.
   The installed reader should report
   HTTP: the flag alone does not make an origin-form request HTTPS.
2. Export it through the built `xmat.exe` with both `--format saz` and
   `--format sanitized-saz`. The reader should now report HTTPS. Remove XMAT's
   flags from a synthetic copy and confirm it still reports HTTPS; this isolates
   the absolute request-line URL as the fix.
3. Cover HTTP, non-default ports, IPv6, encoded paths/queries, and an opaque
   sanitized session (`redacted.invalid`). Re-import into XMAT and check exact
   original stored values for ordinary exports and sanitized values only for
   sanitized exports. Keep unmarked Fiddler archives' import behavior unchanged.
   CONNECT's display scheme is a separate behavior, not a failure of this check.

Run the reader in **Windows PowerShell 5.1** (`powershell.exe`), not `pwsh`.
Set `$archive` to a generated synthetic export outside the repository:

```powershell
$fiddler = Join-Path $env:LOCALAPPDATA 'Programs\Fiddler\Fiddler.exe'
(Get-Item -LiteralPath $fiddler).VersionInfo.FileVersion
(Get-FileHash -LiteralPath $fiddler -Algorithm SHA256).Hash
$assembly = [Reflection.Assembly]::LoadFrom($fiddler)
$reader = $assembly.GetType('Fiddler.Utilities').GetMethods() |
    Where-Object { $_.Name -eq 'ReadSessionArchive' -and $_.GetParameters().Count -eq 2 }
$sessions = $reader.Invoke($null, [object[]]@($archive, $false))
$sessions | ForEach-Object {
    '{0} {1} {2}' -f $_.RequestMethod, $_.oRequest.headers.UriScheme, $_.host
}
```

Run the focused regression checks in both configurations, with the default
in-repository build output:

```powershell
dotnet test XMAT.Tests\XMAT.Tests.csproj -c Debug -p:Platform=x64 --filter "FullyQualifiedName~SazExportWriterTests|FullyQualifiedName~SanitizedExportFormatTests|FullyQualifiedName~XmatExportTests|FullyQualifiedName~HeadlessParity"
dotnet test XMAT.Tests\XMAT.Tests.csproj -c Release -p:Platform=x64 --filter "FullyQualifiedName~SazExportWriterTests|FullyQualifiedName~SanitizedExportFormatTests|FullyQualifiedName~XmatExportTests|FullyQualifiedName~HeadlessParity"
```

Tests and observed reader results establish compatibility. Keep longer explanations
here rather than in code comments; do not extend the fix to unrelated UI or replay
behavior without a separate requirement and reproduction.

## Import network traces from another PC

1. On the remote PC, open an elevated command prompt and start a trace:

   ```powershell
   netsh trace start capture=yes
   ```

2. Reproduce the issue, then stop tracing:

   ```powershell
   netsh trace stop
   ```

3. Copy the generated `.ETL` file from the location printed by `netsh`.
4. Use **File > Import** or drag the file onto XMAT.

XMAT need not be installed on the remote PC. Only packet capture data
(`Microsoft-Windows-NDIS-PacketCapture`) is imported; other trace events are ignored.
Traces captured with `pktmon` are not currently supported.

For capturing and analyzing packets inside XMAT, see [Network capture](network-capture.md).
