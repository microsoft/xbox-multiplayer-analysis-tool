// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;

namespace XMAT.WebServiceCapture
{
    // Drag data carries an opaque ID, never the in-process value. Loans are single-use and expire with the drag.
    internal sealed class InProcessDragLoans<T> where T : class
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, T> _lent = new(StringComparer.Ordinal);

        internal InProcessDragLoans(string format) => Format = format;

        internal string Format { get; }

        internal string Lend(T value)
        {
            ArgumentNullException.ThrowIfNull(value);
            string id = Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                _lent.Add(id, value);
            }

            return id;
        }

        internal bool IsLending(IDataObject data) => Peek(data) != null;

        internal T Peek(IDataObject data)
        {
            string id = IdOf(data);
            lock (_gate)
            {
                return id != null && _lent.TryGetValue(id, out T value) ? value : null;
            }
        }

        // Taking a loan is atomic and single-use.
        internal T Take(IDataObject data)
        {
            string id = IdOf(data);
            lock (_gate)
            {
                return id != null && _lent.Remove(id, out T value) ? value : null;
            }
        }

        internal void End(string id)
        {
            lock (_gate)
            {
                _lent.Remove(id);
            }
        }

        private string IdOf(IDataObject data)
        {
            try
            {
                return data != null && data.GetDataPresent(Format, false) ? data.GetData(Format, false) as string : null;
            }
            catch (ExternalException)
            {
                // Data from another program that cannot be read is not a drag that XMAT began.
                return null;
            }
        }
    }
}
