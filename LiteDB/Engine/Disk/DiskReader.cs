using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Memory file reader - must call Dipose after use to return reader into pool
    /// This class is not ThreadSafe - must have 1 instance per thread (get instance from DiskService)
    /// </summary>
    internal class DiskReader : IDisposable
    {
        private readonly EngineState _state;
        private readonly MemoryCache _cache;

        private readonly StreamPool _dataPool;
        private readonly StreamPool _logPool;

        private Stream _dataStream;
        private Stream _logStream;
        private Action<long, BufferSlice> _readData;
        private Action<long, BufferSlice> _readLog;
        private int _disposed;
        private readonly DataChecksumPolicy _checksums;

        public DiskReader(EngineState state, MemoryCache cache, StreamPool dataPool, StreamPool logPool, DataChecksumPolicy checksums = null)
        {
            _state = state;
            _cache = cache;
            _dataPool = dataPool;
            _logPool = logPool;
            _checksums = checksums;
        }

        public PageBuffer ReadPage(long position, bool writable, FileOrigin origin)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(DiskReader));
            ENSURE(position % PAGE_SIZE == 0, "invalid page position");

            Action<long, BufferSlice> factory;
            if (origin == FileOrigin.Data)
            {
                _dataStream ??= _dataPool.Rent();
                factory = _readData ??= (pos, buf) => this.ReadStream(_dataStream, pos, buf);
            }
            else
            {
                _logStream ??= _logPool.Rent();
                factory = _readLog ??= (pos, buf) => this.ReadStream(_logStream, pos, buf);
            }

#if DEBUG || TESTING
            _state.BeforePageRead?.Invoke(position, origin);
#endif

            var page = writable ?
                _cache.GetWritablePage(position, origin, factory) :
                _cache.GetReadablePage(position, origin, factory);

#if DEBUG || TESTING
            try
            {
                Reachability.FaultPoint("SimulateDiskReadFail");
                _state.SimulateDiskReadFail?.Invoke(page);
            }
            catch
            {
                if (writable) _cache.DiscardPage(page);
                else page.Release();
                throw;
            }
#endif

            return page;
        }

        /// <summary>
        /// Read bytes from stream into buffer slice
        /// </summary>
        private void ReadStream(Stream stream, long position, BufferSlice buffer)
        {
            // can't test "Length" from out-to-date stream
            // ENSURE(stream.Length <= position - PAGE_SIZE, "can't be read from beyond file length");

            stream.Position = position;

            stream.ReadRequired(buffer.Array, buffer.Offset, buffer.Count);
            if (_checksums != null && !(stream is ChecksummedWalStream)) _checksums.Validate(buffer, position);

            DEBUG(buffer.All(0) == false, "check if are not reading out of file length");
        }

        /// <summary>
        /// Request for a empty, writable non-linked page (same as DiskService.NewPage)
        /// </summary>
        public PageBuffer NewPage()
        {
            return _cache.NewPage();
        }

        /// <summary>
        /// When dispose, return stream to pool
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (_dataStream != null) _dataPool.Return(_dataStream);
            }
            finally
            {
                if (_logStream != null) _logPool.Return(_logStream);
            }
        }
    }
}
