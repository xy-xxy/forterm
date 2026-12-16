#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Renci.SshNet.Sftp
{
    public sealed partial class SftpFileStream
    {
        private readonly Lock _closeGate = new();
        private Task? _closeTask;

        // Forterm: preserve metadata through the already-open staging handle,
        // never by resolving a potentially replaced path for chmod.
        public Task<SftpFileAttributes> ReadHandleAttributesAsync(CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _session.RequestFStatAsync(Handle, ct);
        }

        public Task SetHandlePermissionsAsync(short octalDigits, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var attrs = new SftpFileAttributes(default, default, 0, 0, 0, 0, null);
            attrs.SetPermissions(octalDigits);
            return Task.Run(() => _session.RequestFSetStat(Handle, attrs), CancellationToken.None).WaitAsync(ct);
        }

        /// <summary>Idempotent, bounded asynchronous handle close respecting <paramref name="ct"/>. Marks the stream
        /// disposed immediately on first entry so an outer <c>await using</c> / <see cref="DisposeAsync"/> never falls
        /// back to an unbounded <see cref="CancellationToken.None"/> close, while keeping a single shared close task so
        /// a follow-up grace wait after caller cancellation awaits the in-flight <c>SSH_FXP_CLOSE</c>.</summary>
        public async Task CloseAsync(CancellationToken ct)
        {
            Task? closeTask;
            lock (_closeGate)
            {
                if (_closeTask is null && !_disposed)
                {
                    bool shouldSendClose = _session.IsOpen;
                    byte[]? pendingWriteBytes = null;
                    long pendingEndPosition = _position;
                    int pendingWriteLength = _writeBuffer.ActiveLength;
                    if (shouldSendClose && pendingWriteLength > 0)
                    {
                        pendingWriteBytes = _writeBuffer.ActiveReadOnlySpan.ToArray();
                        _writeBuffer.Discard(pendingWriteLength);
                    }

                    _disposed = true;
                    InvalidateReads();
                    base.Dispose(disposing: false);

                    if (shouldSendClose)
                    {
                        _closeTask = StartCloseCore(pendingWriteBytes, pendingEndPosition);
                    }
                }

                closeTask = _closeTask;
            }

            if (closeTask is not null)
            {
                await closeTask.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private Task StartCloseCore(byte[]? pendingWriteBytes, long pendingEndPosition)
        {
            var task = Task.Run(async () =>
            {
                try
                {
                    if (pendingWriteBytes is { Length: > 0 } && _session.IsOpen)
                    {
                        ulong serverOffset = checked((ulong)(pendingEndPosition - pendingWriteBytes.Length));
                        await _session.RequestWriteAsync(
                            Handle,
                            serverOffset,
                            pendingWriteBytes,
                            0,
                            pendingWriteBytes.Length,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (_session.IsOpen)
                    {
                        await _session.RequestCloseAsync(Handle, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }, CancellationToken.None);

            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }

        /// <summary>Marks the stream disposed locally without sending any network packets when the underlying SFTP
        /// channel has already been terminated or timed out.</summary>
        public void AbandonLocal()
        {
            lock (_closeGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                InvalidateReads();
                base.Dispose(disposing: false);
            }
        }

        /// <summary>Optimal single <c>SSH_FXP_WRITE</c> payload size bounded by the channel's negotiated
        /// <c>RemotePacketSize</c> (typically ~32,739 bytes for 32 KiB servers or ~65,507 bytes for 64 KiB servers),
        /// guarded against <see cref="uint"/> underflow on abnormally tiny packet limits.</summary>
        public int GetOptimalWriteLength(uint preferredBufferSize = 65536u)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            uint overhead = 25u + (uint)Handle.Length;
            int fallback = Math.Max(256, 32768 - 25 - Handle.Length);
            uint requested = Math.Clamp(preferredBufferSize, 256u + overhead, 1024u * 1024u);
            uint optimal = _session.CalculateOptimalWriteLength(requested, Handle);
            if (optimal < 256u || optimal > requested)
            {
                return fallback;
            }

            return (int)optimal;
        }

        /// <summary>Sends a single <c>SSH_FXP_WRITE</c> at <paramref name="serverOffset"/> and returns once it is on its
        /// way; the task returned completes with the server's <c>SSH_FXP_STATUS</c>. One caller at a time: its pieces then
        /// reach the server in order. <paramref name="data"/> is copied and may be used again after the first await. An
        /// exhausted channel window is waited for without a thread, until <paramref name="ct"/> is cancelled.</summary>
        public async Task<Task> QueueWriteChunkAtAsync(ulong serverOffset, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ThrowIfNotWriteable();
            ct.ThrowIfCancellationRequested();
            InvalidateReads();
            if (_writeBuffer.ActiveLength > 0)
            {
                await FlushAsync(ct).ConfigureAwait(false);
            }

            if (data.IsEmpty)
            {
                return Task.CompletedTask;
            }

            var answer = await _session.QueueWriteAsync(Handle, serverOffset, data, ct).ConfigureAwait(false);
            _position = Math.Max(_position, checked((long)serverOffset + data.Length));
            return answer;
        }

        /// <summary>Seeds the read-ahead pipeline with an explicit known file length and bounded concurrency at the
        /// start of a stream even when the server/bastion refused <c>SSH_FXP_FSTAT</c> on open, preventing 100
        /// out-of-bounds reads past EOF.</summary>
        public void PrimeKnownReadLength(long knownLength, int maxPendingReads = 32)
        {
            if (_disposed || !CanRead || _position != 0 || knownLength < 0 || !_readBuffer.IsEmpty)
            {
                return;
            }

            int boundedPending = Math.Clamp(maxPendingReads, 1, MaxPendingReads);
            _sftpFileReader?.Dispose();
            _sftpFileReader = new SftpFileReader(Handle, _session, _readBufferSize, _position, boundedPending, (ulong)knownLength);
        }
    }
}
