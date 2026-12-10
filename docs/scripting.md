# Scripting

[Back to README](../README.md) | [Web proxy](web-proxy.md)

Use C# scripts to modify HTTP(S) requests and responses on the fly. Scripts belong
to a capture/client tab, not all clients.

## Prerequisites

Set up a [web proxy capture](web-proxy.md), then open its **Script Editor** tab
on the right side of the main window.

![Script editor with event selection and available properties](../ReadmeImages/13.png)

## Choose an event

| Event | When it runs |
|---|---|
| **SSL Connection Request** | When a client makes an HTTPS CONNECT request to a server |
| **Web Request** | After the client sends a request, before XMAT forwards it to the server |
| **Web Response** | After the server sends a response, before XMAT forwards it to the client; also for XMAT's CONNECT reply |

Each event starts with a commented sample that does nothing until you remove the
`//` prefixes from its example lines.

**Scope warning:** an enabled script runs for every host passing through that capture
unless it checks `Params.Request.Host`. A Web Response script should skip `CONNECT`
requests unless changing tunnel behavior is intentional; delaying that reply delays
every HTTPS tunnel.

**Streamed responses:** event streams, audio and video (while **Automatically stream
audio, video and event streams** is on), every response with a body (while **Stream all
responses** is on) and bodies larger than the capture limit reach the device as they
arrive (see [Streaming and large responses](web-proxy.md#streaming-and-large-responses)).
A Web Response script sees a copy after such a response ends and can't change or cancel
it. The copy's body is what the capture kept, so it may be truncated. XMAT logs a warning
when the script changes the copy or sets **Continue** to `false`.

## Write and enable a script

1. Select an event and edit its script. The editor highlights C# syntax and shows
   line numbers. **Tab** indents with four spaces and **Shift+Tab** unindents;
   both work on several selected lines.
2. Use **Params** to inspect or modify **Request** and **Response**. Set
   **Continue** to `false` to cancel the request or response.
3. Click a property in the right-hand list for its description, or double-click to
   insert its name at the cursor. Drag the dividers between the editor, the list
   and the description to give any of them more room.
4. Click **Enable** and check **Script Compilation Status**. Double-click an error
   or warning to select its code in the editor.

The button shows **Compiling...** and cannot be clicked again while compilation is
running. A script turns on only after compiling without errors. The editor and
**Script Editor** tab show which scripts are active.

**Expected result:** future requests and responses pass through the enabled script
and receive its modifications.

### Example uses

- Redirect a particular URL in a **Web Request** script.
- Change a **Web Response** status from 200 to 500 to test client error handling.
- Parse and modify JSON using the available **System.Text.Json** namespace.

## Handle compilation results

- Errors leave the script disabled. Double-click an error or warning to navigate to
  its source.
- Warnings do not prevent activation; the status reads "Script compiled successfully
  with warnings."
- An unexpected compilation failure leaves the script disabled and displays
  "Could not compile; script remains disabled. See the app log." Details are in the log.
- Editing clears compilation status and turns off an enabled script. A script edited
  during compilation stays off until you click **Enable** again.
- **Load** and **Save** are unavailable while compiling or enabled.

## Asynchronous scripts and deadlines

Scripts can use `await`. XMAT waits for the event's script before forwarding the
request or response. Each invocation has a **60-second deadline**.

For a simple per-request delay, a Web Request or Web Response script can use
`await System.Threading.Tasks.Task.Delay(100);`. This delays a whole transaction;
it does not pace bytes or share a bandwidth budget across concurrent requests.
For transport-level bandwidth and pipelined latency, prefer the capture toolbar's
[Network Shaping](web-proxy.md#network-shaping) control. Script delays still add to
the client's elapsed time and remain subject to the deadline below.

If the deadline expires, XMAT logs an error and drops that transaction without
sending a response. Stopping capture while a script runs also cancels the wait and
drops the transaction, but is not logged as a deadline error. A CONNECT request
does not open its HTTPS tunnel in either case. A streamed response already reached the
device, so neither drops it: its capture is still recorded, and stopping capture gives
its Web Response script up to 10 seconds.

The deadline applies to one invocation, not the total time seen by the client.
Clients may retry dropped requests, and every retry runs the script again.

**Cancellation cannot terminate arbitrary script code.** Blocking code may continue
using worker threads after its request is dropped. Later changes to `Params.Request`
or `Params.Response` are neither forwarded nor captured, but other script side effects
are not undone.

## Save and reuse scripts

Use **Load** and **Save** to work with scripts on disk. **Revert to Saved** undoes
changes since the last save.

## Vim keys

To edit scripts and [SQL queries](sql-workspace.md) with a basic set of Vim keys, select
**Edit > Preferences > Application > Use Vim keys in the script and SQL editors** and click
**Save**. The setting is off by default and applies to open editors right away.

Each editor starts in Normal mode, with a block caret, where typed characters run commands
instead of inserting text. A line under the editor shows **-- NORMAL --**, **-- INSERT --**,
**-- VISUAL --** or **-- VISUAL LINE --**, and screen readers announce each change.

| Keys | What they do |
|---|---|
| `i` `a` `I` `A` `o` `O`, **Insert** | Start Insert mode |
| **Esc**, **Ctrl+[** | Return to Normal mode; the caret steps back one character |
| `v`, `V` | Start Visual mode, by character or by line |
| `h` `j` `k` `l` `w` `b` `e` `0` `^` `$` `gg` `G` | Move; a count repeats the motion (`3w`), and `{count}G` goes to that line |
| `x`, `D`, `C`, `J` | Delete the character, delete or change to the end of the line, join two lines |
| `dd`, `cc`, `yy` | Delete, change or copy the line |
| `d`, `c` or `y` and a motion | Delete, change or copy as far as the motion goes, for example `dw`, `c$` or `y2j` |
| `p`, `P` | Paste after or before the caret; copied lines go below or above the line |
| `u`, **Ctrl+R** | Undo, redo |
| `d` or `x`, `c`, `y`, `>`, `<` in Visual mode | Delete, change, copy, indent or unindent the selection |

In Normal mode, **Enter**, **Backspace** and **Space** move the caret, **Delete** deletes the
character under it, and **Tab** and **Shift+Tab** do nothing. The arrow keys, **Home**,
**End**, **Page Up** and **Page Down** move the caret as usual. In Visual mode the arrows,
**Home** and **End** move the selection like `h` `j` `k` `l` `0` `$`, while **Page Up**,
**Page Down**, **Ctrl+Left**, **Ctrl+Right**, **Ctrl+Home** and **Ctrl+End** end Visual mode.
Selecting text with the mouse, **Shift** and an arrow key, or **Ctrl+A** starts Visual mode.

Other shortcuts keep working, such as **Ctrl+C**, **Ctrl+X**, **Ctrl+V**, **Ctrl+Z**,
**Ctrl+Y**, **Ctrl+Tab**, and the SQL editor's **F5**, **Ctrl+Enter** and **Ctrl+Space**.
They use the Windows clipboard, while `y`, `d` and `p` use a single register of their own.
**Ctrl+V** in Normal mode pastes before the character under the caret, and in Visual mode it
replaces the selection. While the SQL completion list is open, **Up**, **Down**, **Enter**,
**Tab** and **Esc** work the list. Typing in Normal mode never opens it.

### Differences from Vim

- There are no `:` commands, `/` or `?` search, `.` repeat, marks, macros, named registers
  or text objects, and no `s`, `S`, `R`, `r`, `f`, `t`, Visual-mode `o`, or Normal-mode `>>`
  and `<<`. What you type after `:`, `/` or `?` is ignored up to **Enter** or **Esc**, and
  after `s`, `S` or `R` up to **Esc**. Commands such as `r`, `f` and `t` ignore the character
  after them. None of these change the text.
- A count before `i`, `a`, `I`, `A`, `o` or `O` is ignored. `J` always joins with one space.
  `j` and `k` count a tab as one column. Words in CJK text and emoji are found more simply
  than in Vim, and a combining mark counts as a character of its own.
- Each Normal-mode command and each Insert session is one undo step, but a command that
  changes nothing adds none. Vim adds an invisible step for some of them, such as `x` on an
  empty line or `p` with nothing to paste. After a `c` that changes whole lines, such as `2cc`
  or `cj`, undo puts the caret on the first changed line; Vim puts it on the second.
- Changes made without Vim's keys, such as pasting with **Ctrl+V** in Normal mode, dragging
  text, accepting a completion or inserting from the script editor's property list, are undo
  steps of their own.
- The indent that `o`, `O` and `cc` leave on an otherwise empty line is removed when you press
  **Esc** without typing anything. Unlike Vim, pressing **Enter**, **Backspace** or **Delete**
  first keeps what is left of it, and the indent that **Enter** adds in Insert mode stays on
  **Esc**.
- **Enter**, **Backspace** and **Space** are not motions after `d`, `c` or `y`, or in Visual
  mode. `dd` in an empty document copies an empty line; Vim keeps its register as it was.
- In a read-only editor, an edit in Visual mode just ends Visual mode. An editor that leaves
  the window, for example when you switch tabs, comes back in Normal mode.

## Limitations

The editor has no IntelliSense or completion.
Not all .NET namespaces and objects are available.

The editor uses AvalonEdit 6.3.1.120, which is MIT-licensed; its notice is included
with the application.

For collecting logs when compilation or execution fails, see
[Troubleshooting](troubleshooting.md#collect-debug-logs).
