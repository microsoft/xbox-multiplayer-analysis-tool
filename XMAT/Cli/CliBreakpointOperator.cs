// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Cli
{
    internal static class CliBreakpointOperator
    {
        internal static async Task RunAsync(BreakpointOperator target, CliConsole console, CancellationTokenSource lifetime)
        {
            CancellationToken token = lifetime.Token;
            Task notices = ShowPausesAsync();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string command = await console.ReadOperatorCommand(token).ConfigureAwait(false);
                    if (command == null) break;
                    int space = command.IndexOf(' ');
                    bool resume = command.StartsWith("resume ", StringComparison.Ordinal);
                    if ((resume || command.StartsWith("abort ", StringComparison.Ordinal)) &&
                        Guid.TryParseExact(command.AsSpan(space + 1), "N", out var id))
                    {
                        OperationResult<BreakpointDecisionStatus> decision = await new BreakpointDecisionOperation().ExecuteAsync(
                            new(target, target.Generation, id, resume), OperationContext.None, token).ConfigureAwait(false);
                        console.Error.WriteLine(decision.Succeeded ? "xmat: decision accepted." : "xmat: no such pending pause.");
                    }
                    else console.Error.WriteLine("xmat: type resume ID or abort ID.");
                    console.Error.Flush();
                }
            }
            catch (Exception ex) when (TerminalClosed(ex, token))
            {
                // The terminal closed or the run was cancelled; the finally ends the capture.
            }
            finally
            {
                // EOF or loss of the operator cancels capture, not just its reader.
                await lifetime.CancelAsync().ConfigureAwait(false);
                await notices.ConfigureAwait(false);
            }

            async Task ShowPausesAsync()
            {
                try
                {
                    while (await target.ReadNextAsync(token).ConfigureAwait(false) is { } pause)
                    {
                        string stage = target.Stage switch
                        {
                            BreakpointStage.MockResponse => "mock response to request",
                            BreakpointStage.OriginResponse => "origin response to already forwarded request",
                            _ => "request",
                        };
                        console.Error.WriteLine($"xmat: paused {pause.Id:N} ({stage} {pause.RequestNumber}, {pause.BodyBytes} body bytes); type resume ID or abort ID.");
                        console.Error.Flush();
                    }
                }
                catch (Exception ex) when (TerminalClosed(ex, token))
                {
                    await lifetime.CancelAsync().ConfigureAwait(false);
                }
            }
        }

        private static bool TerminalClosed(Exception ex, CancellationToken token) =>
            ex is IOException or ObjectDisposedException or InvalidOperationException ||
            ex is OperationCanceledException && token.IsCancellationRequested;

        // Console.In.ReadLineAsync can block synchronously on Windows and outlive capture shutdown. Read only
        // available keys, never echo capture data, and discard an oversized command in its entirety.
        internal static async ValueTask<string> ReadConsoleCommandAsync(CancellationToken cancellation)
        {
            var line = new StringBuilder(48);
            bool overflow = false;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(50, cancellation).ConfigureAwait(false);
                    continue;
                }
                var key = Console.ReadKey(intercept: true);
                if (key.KeyChar is '\x1a' or '\x04') return null;
                if (key.Key == ConsoleKey.Enter) return overflow ? string.Empty : line.ToString();
                if (overflow) continue;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (line.Length > 0) line.Length--;
                }
                else if (line.Length == 48) overflow = true;
                else if (key.KeyChar != '\0') line.Append(key.KeyChar);
            }
        }
    }
}
