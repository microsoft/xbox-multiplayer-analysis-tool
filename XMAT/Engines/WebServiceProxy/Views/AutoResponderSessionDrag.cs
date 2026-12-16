// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using XMAT.Operations.AutoResponder;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    // One drag lends frozen row copies or a size refusal. Drag data carries only an in-process opaque ID.
    internal static class AutoResponderSessionDrag
    {
        internal const string Format = "XMAT.AutoResponderSessions.v1";

        private static readonly InProcessDragLoans<AutoResponderSessionLoan> Loans = new(Format);

        // Oversized drags copy no rows; callers dispose the loan when drag ends.
        internal static AutoResponderSessionDragToken Begin(IReadOnlyCollection<ProxyConnectionModel> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return null;
            }

            if (rows.Count > AutoResponderSessionRulesOperation.MaximumSessions)
            {
                return BeginTooMany();
            }

            if (rows.Any(row => row == null))
            {
                return null;
            }

            ProxyConnectionModel[] copies = rows.Select(row => new ProxyConnectionModel(row)).ToArray();
            return new AutoResponderSessionDragToken(Loans.Lend(new AutoResponderSessionLoan(Array.AsReadOnly(copies))));
        }

        internal static AutoResponderSessionDragToken BeginTooMany() =>
            new(Loans.Lend(new AutoResponderSessionLoan(null)));

        internal static bool IsLending(IDataObject data) => Loans.IsLending(data);

        internal static AutoResponderSessionLoan Peek(IDataObject data) => Loans.Peek(data);

        // Taking sessions is atomic and single-use; taking a refusal ends its loan.
        internal static IReadOnlyList<ProxyConnectionModel> Take(IDataObject data) => Loans.Take(data)?.Sessions;

        internal static void End(string id) => Loans.End(id);
    }

    // Frozen sessions or an oversized-drag refusal.
    internal sealed class AutoResponderSessionLoan
    {
        internal AutoResponderSessionLoan(IReadOnlyList<ProxyConnectionModel> sessions) => Sessions = sessions;

        internal IReadOnlyList<ProxyConnectionModel> Sessions { get; }

        internal bool TooMany => Sessions == null;
    }

    internal sealed class AutoResponderSessionDragToken : IDisposable
    {
        internal AutoResponderSessionDragToken(string id) => Id = id;

        internal string Id { get; }

        public void Dispose() => AutoResponderSessionDrag.End(Id);
    }
}
