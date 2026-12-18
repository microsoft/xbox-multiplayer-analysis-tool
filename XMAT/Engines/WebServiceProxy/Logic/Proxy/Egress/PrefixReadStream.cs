// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed class PrefixReadStream : Stream
    {
        private ReadOnlyMemory<byte> _prefix;
        private Stream _inner;

        internal PrefixReadStream(ReadOnlyMemory<byte> prefix, Stream inner)
        {
            _prefix = prefix;
            _inner = inner;
        }

        public override bool CanRead => Volatile.Read(ref _inner)?.CanRead == true;
        public override bool CanSeek => false;
        public override bool CanWrite => Volatile.Read(ref _inner)?.CanWrite == true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            Stream inner = Inner();
            if (!_prefix.IsEmpty)
            {
                int count = Math.Min(buffer.Length, _prefix.Length);
                _prefix.Span[..count].CopyTo(buffer);
                _prefix = _prefix[count..];
                return count;
            }
            return inner.Read(buffer);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Stream inner = Inner();
            if (!_prefix.IsEmpty)
            {
                int count = Math.Min(buffer.Length, _prefix.Length);
                _prefix[..count].CopyTo(buffer);
                _prefix = _prefix[count..];
                return count;
            }
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override void Write(byte[] buffer, int offset, int count) => Inner().Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => Inner().Write(buffer);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) => Inner().WriteAsync(buffer, cancellationToken);

        public override void Flush() => Inner().Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => Inner().FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _prefix = ReadOnlyMemory<byte>.Empty;
                Interlocked.Exchange(ref _inner, null)?.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _prefix = ReadOnlyMemory<byte>.Empty;
            Stream inner = Interlocked.Exchange(ref _inner, null);
            try
            {
                if (inner != null)
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await base.DisposeAsync().ConfigureAwait(false);
                GC.SuppressFinalize(this);
            }
        }

        private Stream Inner()
        {
            return Volatile.Read(ref _inner) ?? throw new ObjectDisposedException(nameof(PrefixReadStream));
        }
    }
}
