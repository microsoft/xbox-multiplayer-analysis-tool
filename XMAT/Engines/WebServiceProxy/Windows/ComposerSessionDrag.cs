// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Windows;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    // A captured request that a connections list lends a composer for one drag, as Fiddler drags a session into its
    // composer: a copy of the row made when the drag began, so a live capture that updates the row afterwards changes
    // nothing, where it comes from, and the origin that a row of the Replays tab keeps (ReplayProvenance.Origin), read when
    // the drag began, which the composer restores. The copy shares the row's bodies and header dictionaries, which are never
    // changed in place (ProxyConnectionModel.RequestBody).
    internal sealed record ComposerSession(
        ProxyConnectionModel Capture, ReplayProvenance Provenance, Uri RecordedOrigin = null);

    // Drag data holds only an opaque in-process ID. Requests are single-use; text, links, and files are never parsed.
    internal static class ComposerSessionDrag
    {
        internal const string Format = "XMAT.ComposerSession.v1";

        private static readonly InProcessDragLoans<ComposerSession> Loans = new(Format);

        // Lends a copy of row for one drag from the tab named sourceName; null when the row cannot be replayed (CONNECT,
        // a protocol upgrade, a request recorded without its body). Dispose the drag once it has ended.
        internal static ComposerSessionDragToken Begin(ProxyConnectionModel row, string sourceName)
        {
            if (!RequestReplayDraft.CanReplay(row))
            {
                return null;
            }

            var session = new ComposerSession(
                new ProxyConnectionModel(row),
                ReplayProvenance.Of(ReplaySourceKind.Edited, sourceName, row),
                row.Replay?.Origin);
            string id = Loans.Lend(session);
            var data = new DataObject();
            data.SetData(Format, id, false);
            return new ComposerSessionDragToken(id, data);
        }

        // Whether data is a drag that lends a request now; it stays lent.
        internal static bool IsLending(IDataObject data) => Loans.IsLending(data);

        // The request that data lends, which no other drop can take afterwards; null for anything else.
        internal static ComposerSession Take(IDataObject data) => Loans.Take(data);

        internal static void End(string id) => Loans.End(id);
    }

    // One drag of a lent request: its data, with the id only, and the end of the loan when disposed.
    internal sealed class ComposerSessionDragToken : IDisposable
    {
        internal ComposerSessionDragToken(string id, IDataObject data)
        {
            Id = id;
            Data = data;
        }

        internal string Id { get; }

        internal IDataObject Data { get; }

        public void Dispose() => ComposerSessionDrag.End(Id);
    }
}
