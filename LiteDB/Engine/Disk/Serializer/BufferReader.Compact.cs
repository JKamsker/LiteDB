using System;
using System.Buffers;

namespace LiteDB.Engine
{
    internal partial class BufferReader
    {
        /// <summary>Decode UTF-8 that must be valid, without copying a contiguous payload.</summary>
        internal string ReadStrictString(int count)
        {
            if (count == 0) return string.Empty;
            if (_current != null && _currentPosition + count <= _current.Count)
            {
                _current.EnsureReadable();
                var value = StorageSchema.Utf8.GetString(_current.Array, _current.Offset + _currentPosition, count);
                this.MoveForward(count);
                return value;
            }
            var rented = _bufferPool.Rent(count);
            try
            {
                this.Read(rented, 0, count);
                return StorageSchema.Utf8.GetString(rented, 0, count);
            }
            finally { _bufferPool.Return(rented, true); }
        }
    }
}
