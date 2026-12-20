# Live trace analysis

[Back to README](../README.md)

XMAT incorporates Xbox Live Trace Analyzer capabilities to detect problematic Xbox
services REST API calling patterns. The analyzer has also traditionally been
available as a standalone command-line tool in the Microsoft GDK and as public source.

## Prerequisites

Use web proxy data from a live capture, a loaded `.XMATCAP` file, or an imported
Fiddler `.SAZ` archive. See [Capture files](capture-files.md) for loading and importing.

**Stop all captures before starting analysis.** The disabled Analyze tooltip explains
this requirement. Only one analysis or capture-data operation can run at a time.

## Run analysis

1. Select the capture tab containing the requests to analyze.
2. Click **Analyze Captures** and select Xbox Live Trace analysis.
3. Click **Start Analyzer**.

![Imported Fiddler capture ready for analysis](../ReadmeImages/14.png)

![Analyzer selector offering Xbox Live Trace analysis](../ReadmeImages/15.png)

**Expected result:** a tab opens under **Capture Analysis Results**, shows progress,
and then displays report tabs.

![Xbox Live Trace analysis progress](../ReadmeImages/16.png)

### How the analyzed sessions were answered

Beside the report tabs, a note says how many sessions were analyzed and what XMAT did in
the server's place for them, kind by kind: no recorded intervention, an AutoResponder
**Mock**, an **Unmatched** request's local 404, a **Proxy** response, an AutoResponder
**Dropped** or **Reset**, a breakpoint's **Aborted**, **Expired**, **Pause limit**,
**Revoked** or **Edited**, a **Refused** managed replay, or **Unknown**, as in a capture
saved before XMAT recorded it. It also says how many became service calls, how many managed replay
hops and sends the sessions hold when there are any, and that sessions XMAT answered or
ended are analyzed like all others: nothing is left out because of what XMAT did. The
analysis counts these once, and [xmat analyze](cli.md) and [Agent Access](agent-access.md)
report the same counts. Tab to the note and use Page Down or Page Up to read it
without scrolling the report.

Times in the reports are captured elapsed time, from each request to its response as XMAT
recorded them, and the note says how many sessions have one and how many don't. They can
include local responses, configured delays and pauses, and aren't server latency.
**No recorded intervention** means only that XMAT recorded no response of its own: scripts,
delays and pauses can still have affected those requests. A session without a valid time
is counted as such, never as 0 ms. An analysis whose counts aren't available says so
rather than showing zeros.

### Analyze only the sessions shown by the process filter

Analysis covers the full capture by default, including sessions that the capture
tab's process filter hides. To analyze one program's traffic, set the tab's process
filter (see [Filter by process](web-proxy.md#filter-by-process)), then check **Analyze
only the sessions shown by the process filter** in the analyzer selector, which lists
the filter's selectors. The option is available only while the tab has a process
filter. The status, host and method filters never limit analysis.

A process-filtered analysis:

- uses the process filter as it was when the analysis started;
- adds **(process-filtered)** to its result tab's name;
- shows a banner at the top of the Statistics report with how many of the captured
  sessions were analyzed, how many were hidden, how many had no process information,
  and the selectors;
- writes `scope.json` to its working folder, with the selectors and the same counts
  for the capture and for each device (`d1`, `d2`, ...), in the format of
  [xmat's](cli.md#output) `processFilter`. Exported reports include it.

Sessions without process information are never analyzed while **Show only** has
selectors. If the process filter hides every session, there is nothing to analyze and
XMAT reports that the capture has no suitable data.

Analysis creates a timestamped `xlca_*` working folder in XMAT's roaming application
data directory, under `Microsoft\Xbox Multiplayer Analysis Tool`.

![Timestamped analysis output folders](../ReadmeImages/17.png)

Recoverable failures show an error and remove the failed result tab instead of
closing XMAT. The capture remains available for retry; exception details are written
to `application.log`. See [Troubleshooting](troubleshooting.md#collect-debug-logs).

## Read the Per Endpoint report

The main report contains a summary matrix of service hosts against analysis-rule
issue counts, followed by details. Each count is colored by its level: errors,
warnings, or no issues. With **New look** on, a count also names its level, such as
**3 errors**, and in both looks screen readers announce the rule and the level.

![Per Endpoint report with issue-count summary](../ReadmeImages/18.png)

1. Click a summary cell to scroll to the host/rule combination.
2. Expand it to see the rule description, related data, and individual warnings.
3. Click a warning's request-number button to open the capture tab that was analyzed
   and select that request. It is always that tab, never another tab with the same
   name: if the analyzed tab has been closed, or no longer shows the requests that were
   analyzed (for example after **Clear Capture**, or after loading a capture into it),
   XMAT says so and selects nothing.

![Rule description and individual warnings](../ReadmeImages/19.png)

![Request selected from an analysis warning](../ReadmeImages/20.png)

Each related call has its own row, request number, and URL. In the example, an API
that supports multiple users was called with only one user, visible in the request
body JSON. Reducing unnecessary service calls helps avoid throttling and reduces
bandwidth, service load, and latency. When XMAT answered or ended a call's request in
the server's place, its row says how between the request number and the URL, such as
**Mock**; hover the label, or use a screen reader, for what XMAT did in full.

Request-number buttons open the capture tab that the analysis read, never another tab
with the same name. A button is disabled while that tab has no request, or more than one,
with its number. Once that tab is closed, or its sessions are deleted, cleared or reloaded,
the analysis says that its results are historical and the buttons are disabled; analyze
the capture again to link to its current sessions.

### Call rate against rule limits

With **New look** on, a **Call frequency** section follows the summary. It has a row for
each endpoint with a Call Frequency rule, busiest first (an endpoint whose calls fall under
more than one set of limits, such as presence reads and writes, gets a row for each), with:

- **Calls**: the calls the limits count.
- **Over limit**: how many times the analyzer found the calls over the limit, with its
  level, such as **1 warning**, **3 warnings** or **1 error**, in the report's issue
  colors: burst findings are warnings, and sustained ones are errors at ten times the limit
  or more. **None** when it found none.
- **Call rate**: a chart of the calls in the rule's window, measured every second of the
  capture as the analyzer counts them (each point is the most the window held during that
  second), against a dashed line at the limit, labeled such as `10 / 15 s`. Stretches over
  the limit are shaded and drawn in a thicker line. The charts share one time axis (m:ss)
  under the last row.

The table fills the width of the report: the **Call rate** column takes what the others
leave, at least 200 pixels, and the charts and their axis stretch with it. In a narrow
report the **Endpoint** column narrows from 190 to 160 pixels and trims long names with
an ellipsis.

**Burst** and **Sustained** switch every chart between the rules' burst window (15 s)
and sustained window (5 min). Hover a chart to read the time, the calls in the window and
the limit. Screen readers read each row as one sentence, such as "profile.xboxlive.com
went over its burst limit once; the most was 12 calls in 15 seconds, against a limit of
10." Captures longer than a day are measured every few seconds. The charts aren't part of
the report files.

## Read the Statistics report

Above the graphs, **How the analyzed sessions were answered** gives the note's counts,
with a table of the sessions of each kind and how many of them have a captured elapsed
time. A report from before XMAT recorded them says that they aren't available.

The **Calls Per Endpoint** bar graph shows call counts for individual endpoints.

![Statistics report with endpoint call-count graph](../ReadmeImages/21.png)

The timeline below it shows calls across all analyzed requests/responses. Use the
mouse wheel over a location to zoom into its timing. The upper-right color key
identifies hosts; the report also includes average call times.

![Call timeline and average call-times table](../ReadmeImages/22.png)

Each bar, timeline series, and table row represents one endpoint. A captured host
and synthesized telemetry endpoint sharing a name (such as `inGameEvents`) remain
separate, labeled with their source: for example, `inGameEvents (captured host)` and
`inGameEvents (synthesized telemetry)`.

The Stats and Call report files record each endpoint's numeric `Kind` (0 unknown,
1 captured, 2 synthesized telemetry) and `EndpointId` alongside its `Uri`. The Call report
also records each captured call's `Intervention`, its kind's name, and its
`Captured Elapsed Time (ms)`; both are null for synthesized telemetry.

## Export an analysis report

1. After Xbox Live Trace analysis finishes, select its result tab.
2. Choose **Analysis > Export Analysis Report...** and select a directory.
3. Read the sensitive-content confirmation before proceeding.
4. Review the exported content before sharing or placing it in a cloud-synchronized folder.

**Warning:** analysis exports are **not sanitized**. They can contain request bodies,
sign-in tokens, URLs, Xbox user IDs, console IP addresses, and telemetry.
**File > Export Selected Tab Sanitized...** sanitizes `.SAZ` captures, not analysis reports.

XMAT creates a child folder named `XMAT Analysis - <capture> - <yyyy-MM-dd HHmmss>`.
If it exists, XMAT adds ` (2)`, ` (3)`, and so on without merging or overwriting exports.
For Explorer/browser compatibility, exports are refused if any generated path would
reach 260 characters.

The folder contains the browser-based Statistics report, JSON report data, the counts of
how the analyzed sessions were answered (`analysis-interpretation.js`), rule findings in
`_results.txt`, and service-call diagnostic text files. Statistics HTML and JSON describe
the first eligible console in the capture; diagnostic text, and the counts of how the
sessions were answered, can cover all consoles.

An export failure leaves the AppData working report unchanged for retry. If a
temporary staging folder cannot be removed, the error identifies it for manual cleanup.

## Clean up working reports

Export does not move or delete the working `xlca_*` folder. You can manually remove
working report folders once their analysis tabs are closed and the files are no longer needed.

For packet-level statistics instead, see [Network capture](network-capture.md#analyze-a-capture).
