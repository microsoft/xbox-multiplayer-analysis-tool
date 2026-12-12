// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // Data-pipe stream with framed responses and out-of-band refusal.
    // Failed/cancelled reads abort partial framing; writes do not.
    internal sealed class ManagedReplayPipeStream : ManagedReplayStream
    {
        private readonly Stream _pipe;
        private readonly Action _routeClosed;
        private readonly byte[] _header = new byte[ManagedReplayPipeProtocol.FrameHeaderBytes];
        private int _refusal;
        private int _remaining;
        private bool _outcomeRead;
        private bool _ended;
        private int _reading;
        private int _writing;
        private int _aborted;
        private int _disposed;

        // A Closed frame ends the route before failing the read.
        internal ManagedReplayPipeStream(Stream pipe, Action routeClosed = null)
        {
            _pipe = pipe ?? throw new ArgumentNullException(nameof(pipe));
            _routeClosed = routeClosed;
        }

        internal override ManagedReplayRefusal? Refusal =>
            Volatile.Read(ref _refusal) is int value and > 0 ? (ManagedReplayRefusal)value : null;

        internal override bool IsClosed => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _aborted) != 0;

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _aborted) != 0)
            {
                throw Aborted();
            }

            if (Interlocked.Exchange(ref _reading, 1) != 0)
            {
                throw new InvalidOperationException("The managed replay stream does not allow concurrent reads.");
            }

            try
            {
                while (_remaining == 0)
                {
                    if (_ended)
                    {
                        return 0;
                    }

                    await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                }

                // A zero-byte read waits for data without consuming it.
                if (buffer.IsEmpty)
                {
                    return 0;
                }

                int read = await _pipe.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw Cut();
                }

                _remaining -= read;
                return read;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Abort();
                throw;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                Abort();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (exception is IOException)
                {
                    throw;
                }

                throw new IOException("The managed replay connection failed.", exception);
            }
            finally
            {
                Volatile.Write(ref _reading, 0);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _aborted) != 0)
            {
                throw Aborted();
            }

            if (Interlocked.Exchange(ref _writing, 1) != 0)
            {
                throw new InvalidOperationException("The managed replay stream does not allow concurrent writes.");
            }

            try
            {
                // A pipe's reader can take a zero-byte write for the writer's end.
                if (!buffer.IsEmpty)
                {
                    await _pipe.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (exception is IOException)
                {
                    throw;
                }

                throw new IOException("The managed replay connection failed.", exception);
            }
            finally
            {
                Volatile.Write(ref _writing, 0);
            }
        }

        // Route end fails pending/later I/O and closes the broker connection.
        internal override void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) == 0)
            {
                try
                {
                    _pipe.Dispose();
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    // An abort runs as its route ends and must not throw; the pipe is closed whatever its disposal says.
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _pipe.Dispose();
            }

            base.Dispose(disposing);
        }

        // Data leaves payload unread for the caller; terminal frames set outcome or fail.
        private async ValueTask ReadFrameAsync(CancellationToken cancellationToken)
        {
            await ReadFullyAsync(_header, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(1));
            switch (_header[0])
            {
                case ManagedReplayPipeProtocol.DataFrame when length is >= 1 and <= ManagedReplayPipeProtocol.MaximumDataBytes:
                    _remaining = length;
                    return;

                case ManagedReplayPipeProtocol.OutcomeFrame when
                    !_outcomeRead && length is >= 1 and <= ManagedReplayPipeProtocol.MaximumOutcomeBytes:
                {
                    byte[] payload = new byte[length];
                    await ReadFullyAsync(payload, cancellationToken).ConfigureAwait(false);
                    ManagedReplayPipeOutcome outcome;
                    try
                    {
                        outcome = JsonSerializer.Deserialize<ManagedReplayPipeOutcome>(
                            payload, ManagedReplayPipeProtocol.Options);
                    }
                    catch (JsonException)
                    {
                        outcome = null;
                    }

                    if (outcome?.Reason == null || !ManagedReplayRefusals.TryParse(outcome.Reason, out ManagedReplayRefusal refusal))
                    {
                        throw new ManagedReplayProtocolException("The route broker sent an outcome that the protocol does not allow.");
                    }

                    _outcomeRead = true;
                    Volatile.Write(ref _refusal, (int)refusal);
                    return;
                }

                case ManagedReplayPipeProtocol.EndFrame when length == 0:
                    _ended = true;
                    return;

                case ManagedReplayPipeProtocol.ClosedFrame when length == 0:
                    try
                    {
                        _routeClosed?.Invoke();
                    }
                    catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                    {
                        // Whatever ending the route throws, this read still says that the route closed.
                    }

                    throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode);

                case ManagedReplayPipeProtocol.AbortedFrame when length == 0:
                    throw new IOException("The capture aborted the managed replay connection.");

                default:
                    throw new ManagedReplayProtocolException("The route broker sent a frame that the protocol does not allow.");
            }
        }

        private async ValueTask ReadFullyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            try
            {
                await _pipe.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                throw Cut();
            }
        }

        private static IOException Cut() => new("The route broker cut the managed replay connection.");

        private static IOException Aborted() => new("The managed replay connection was aborted.");
    }
}
