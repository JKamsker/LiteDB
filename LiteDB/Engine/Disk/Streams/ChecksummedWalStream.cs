using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>Maps logical 8 KiB pages to plaintext pages plus a 64-byte trailer.</summary>
    internal sealed class ChecksummedWalStream : Stream
    {
        private readonly Stream _stream;
        private readonly WalChecksum _checksum;
        private byte[] _frame = new byte[WalChecksum.FrameSize];
        private BufferSlice _page, _metadata;
        private readonly WalFileAllocation _allocation = new WalFileAllocation();
        private readonly WritebackHint _writeback = new WritebackHint();
        private long _position;
#if NET8_0_OR_GREATER
        private readonly bool _useNativeFileWrite;
        private WalFileWrite _fileWrite;
#endif

        /// <summary>
        /// A reader over the raw WAL through the writer's overlapped handle when frames already go
        /// through <see cref="WalFileWrite"/>, else the raw stream. Caller holds the writer monitor.
        /// </summary>
        internal Stream RawReader()
        {
#if NET8_0_OR_GREATER
            if (_fileWrite != null) return new WalPositionalReader(_fileWrite, _stream.Length);
#endif
            return _stream;
        }
        internal WalChecksum.Frame LastFrame { get; private set; }
        internal Stream RawStream => _stream;
        private long ContentLength => Math.Max(0, _stream.Length - _checksum.JournalBytes);
        internal long TrailingBytes => _checksum.Enabled ? WalPadding.TrailingBytes(ContentLength) : ContentLength % PAGE_SIZE;

        internal ChecksummedWalStream(Stream stream, WalChecksum checksum, bool useNativeFileWrite = false)
        {
            _stream = stream;
            _checksum = checksum;
#if NET8_0_OR_GREATER
            _useNativeFileWrite = useNativeFileWrite;
#endif
            SetFrameSlices();
        }

        public override bool CanRead => _stream.CanRead;
        public override bool CanSeek => _stream.CanSeek;
        public override bool CanWrite => _stream.CanWrite;
        public override long Length => _checksum.Enabled ? ContentLength / WalChecksum.FrameSize * PAGE_SIZE : ContentLength;
        public override long Position { get => _checksum.Enabled ? _position : _stream.Position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_checksum.Enabled)
            {
                var start = _stream.Position;
                var length = _stream.Read(buffer, offset, count);
                var confirmation = _checksum.LegacyConfirmationPosition + BasePage.P_IS_CONFIRMED;
                if (_checksum.LegacyConfirmationPosition >= 0 && start <= confirmation && confirmation < start + length)
                    buffer[offset + (int)(confirmation - start)] = 1;
                return length;
            }
            CheckPage(count);
            _stream.Position = _position / PAGE_SIZE * WalChecksum.FrameSize;
            var read = _stream.ReadFully(_frame, 0, WalChecksum.FrameSize);
            if (read == 0) return 0;
            if (read != WalChecksum.FrameSize) throw new PageChecksumException(FileOrigin.Log, _position);
            LastFrame = _checksum.Validate(_page, _metadata, _position);
            Buffer.BlockCopy(_frame, 0, buffer, offset, PAGE_SIZE);
            _position += PAGE_SIZE;
            return PAGE_SIZE;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_checksum.JournalBytes != 0)
            {
                Reachability.Sometimes("refusal:wal-append-during-header-publication");
                throw new IOException("Cannot append WAL pages during header publication.");
            }
            if (!_checksum.Enabled)
            {
                _stream.Write(buffer, offset, count);
                return;
            }
            CheckPage(count);
            var t = Diag.Now();
            Buffer.BlockCopy(buffer, offset, _frame, 0, PAGE_SIZE);
            Diag.Add(Diag.P.FrameCopy, t);
            t = Diag.Now();
            var frame = _checksum.Prepare(_page, _metadata, _position, Precomputed);
            Diag.Add(Diag.P.Checksum, t);
            var physical = _position / PAGE_SIZE * WalChecksum.FrameSize;
            if (Batching)
            {
                Append(physical, WalChecksum.FrameSize);
            }
            else
            {
                _stream.Position = physical;
                t = Diag.Now();
                _allocation.Reserve(_stream, physical + WalChecksum.FrameSize);
                Diag.Add(Diag.P.Reserve, t);
                WriteFrame(WalChecksum.FrameSize);
            }
            _checksum.Accept(_page, _position, frame);
            _position += PAGE_SIZE;
        }

        /// <summary>
        /// Writes a final appended checksummed frame and its compatibility
        /// zeros in one bounded physical write. This is deliberately limited
        /// to the engine's plain FileStream WAL; wrappers and caller streams
        /// retain the ordinary frame-then-pad path.
        /// </summary>
        internal void WriteFinalPadded(byte[] buffer, int offset)
        {
            if (!_checksum.Enabled || _checksum.JournalBytes != 0 || _stream.GetType() != typeof(FileStream))
            {
                Write(buffer, offset, PAGE_SIZE);
                return;
            }

            CheckPage(PAGE_SIZE);
            var physical = checked(_position / PAGE_SIZE * WalChecksum.FrameSize);
            var end = checked(physical + WalChecksum.FrameSize);
            var aligned = WalPadding.AlignedLength(end);
            var count = checked((int)(aligned - physical));
            // Only writers taking the combined path need the extra capacity.
            // Reuse it for later frames; readers keep their single-frame buffer.
            if (_frame.Length < count)
            {
                Array.Resize(ref _frame, 2 * PAGE_SIZE);
                SetFrameSlices();
            }
            var t = Diag.Now();
            Buffer.BlockCopy(buffer, offset, _frame, 0, PAGE_SIZE);
            Diag.Add(Diag.P.FrameCopy, t);
            t = Diag.Now();
            var frame = _checksum.Prepare(_page, _metadata, _position, Precomputed);
            Diag.Add(Diag.P.Checksum, t);
            Array.Clear(_frame, WalChecksum.FrameSize, count - WalChecksum.FrameSize);
            if (Batching)
            {
                Append(physical, count);
                WriteBatch();
            }
            else
            {
                _stream.Position = physical;
                t = Diag.Now();
                _allocation.Reserve(_stream, aligned);
                Diag.Add(Diag.P.Reserve, t);
                WriteFrame(count);
            }
            _checksum.Accept(_page, _position, frame);
            _position += PAGE_SIZE;
        }

        // Diagnosis: the frames of one batch in one write.
        internal bool Batching;
        internal uint? Precomputed;
        private byte[] _batch;
        private int _batched;
        private long _batchStart;

        private void Append(long physical, int count)
        {
            _batch ??= new byte[32 * WalChecksum.FrameSize];
            if (_batched > 0 && (_batchStart + _batched != physical || _batched + count > _batch.Length)) WriteBatch();
            if (_batched == 0) _batchStart = physical;
            Buffer.BlockCopy(_frame, 0, _batch, _batched, count);
            _batched += count;
        }

        internal void WriteBatch()
        {
            if (_batched == 0) return;
            var frame = _frame;
            var count = _batched;
            _batched = 0;
            _stream.Position = _batchStart;
            var t = Diag.Now();
            _allocation.Reserve(_stream, _batchStart + count);
            Diag.Add(Diag.P.Reserve, t);
            _frame = _batch;
            try { WriteFrame(count); }
            finally { _frame = frame; }
        }

        private void WriteFrame(int count)
        {
            var t = Diag.Now();
#if NET8_0_OR_GREATER
            if (_useNativeFileWrite && _stream.GetType() == typeof(FileStream) && ((FileStream)_stream).IsAsync &&
                System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                    System.Runtime.InteropServices.OSPlatform.Windows))
            {
                (_fileWrite ??= new WalFileWrite((FileStream)_stream)).Write(_frame, 0, count);
                Diag.Add(Diag.P.Write, t);
                return;
            }
#endif
            _stream.Write(_frame, 0, count);
            Diag.Add(Diag.P.Write, t);
            t = Diag.Now();
            _writeback.Written(_stream, count);
            Diag.Add(Diag.P.Hint, t);
        }

        private void SetFrameSlices()
        {
            _page = new BufferSlice(_frame, 0, PAGE_SIZE);
            _metadata = new BufferSlice(_frame, PAGE_SIZE, WalChecksum.MetadataSize);
        }

        private void CheckPage(int count)
        {
            if (count != PAGE_SIZE || _position % PAGE_SIZE != 0)
                throw new ArgumentException("Checksummed WAL I/O requires one aligned page.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!_checksum.Enabled) return _stream.Seek(offset, origin);
            var position = origin == SeekOrigin.Begin ? offset :
                checked((origin == SeekOrigin.Current ? _position : Length) + offset);
            if (position < 0) throw new IOException("Cannot seek before the WAL.");
            return _position = position;
        }

        public override void SetLength(long value)
        {
            if (_checksum.Enabled && value % PAGE_SIZE != 0) throw new ArgumentException("WAL length must be page aligned.");
            var length = _checksum.Enabled ? checked(value / PAGE_SIZE * WalChecksum.FrameSize) : value;
            _batched = 0; Batching = false;
            _stream.SetLength(_checksum.Enabled ? WalPadding.AlignedLength(length) : length);
            _allocation.Reset();
            // CryptoStream can forward an empty final write on dispose. Do not
            // let a borrowed stream position re-extend a truncated memory WAL.
            if (_stream.Position > length) _stream.Position = length;
            if (_position > value) _position = value;
            _checksum.JournalBytes = 0;
            _checksum.LegacyConfirmationPosition = -1;
        }

        private void Pad()
        {
            if (_checksum.Enabled && _checksum.JournalBytes == 0)
                WalPadding.Pad(_stream, Length / PAGE_SIZE * WalChecksum.FrameSize);
        }

        public override void Flush() { WriteBatch(); Batching = false; Pad(); _stream.Flush(); }
        internal void FlushToDisk() { WriteBatch(); Batching = false; Pad(); _stream.FlushToDisk(); }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _stream.Dispose(); }
                finally
                {
#if NET8_0_OR_GREATER
                    _fileWrite?.Dispose();
#endif
                }
            }
            base.Dispose(disposing);
        }
    }
}
