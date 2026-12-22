using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>Encode a document into one rented buffer.</summary>
    internal sealed class CompactDocumentWriter : IDisposable
    {
        internal const int Magic = unchecked((int)0xC14C4442);
        private readonly SchemaCatalog _catalog;
        private readonly Func<ulong, bool> _admit;
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(512);
        private int _length;
        internal List<StorageSchema> Pending { get; } = new List<StorageSchema>();

        internal CompactDocumentWriter(SchemaCatalog catalog, Func<ulong, bool> admit = null)
        {
            _catalog = catalog;
            _admit = admit;
        }

        /// <summary>Exact payload copy, for callers that keep it.</summary>
        internal byte[] Encode(BsonDocument document)
        {
            var length = this.TryEncode(document);
            return length == 0 ? null : _buffer.AsSpan(0, length).ToArray();
        }

        /// <summary>Encoded length, or zero when the document must stay BSON.</summary>
        internal int TryEncode(BsonDocument document)
        {
            _length = 0;
            Write(Magic);
            Write((byte)1);
            Write((byte)0);
            Write(0); // exact total length filled once, after all schema choices
            if (!WriteDocument(document, 0)) return 0;
            if (_length > Constants.MAX_DOCUMENT_SIZE) return 0;
            var length = _length;
            MemoryMarshal.Write(_buffer.AsSpan(6), ref length);
            return length;
        }

        internal byte[] DetachBuffer()
        {
            var buffer = _buffer;
            _buffer = null;
            return buffer;
        }

        private Span<byte> Reserve(int count)
        {
            if (_buffer.Length - _length < count)
            {
                var larger = ArrayPool<byte>.Shared.Rent(Math.Max(checked(_length + count), checked(_buffer.Length * 2)));
                Buffer.BlockCopy(_buffer, 0, larger, 0, _length);
                ArrayPool<byte>.Shared.Return(_buffer, true);
                _buffer = larger;
            }
            var span = _buffer.AsSpan(_length, count);
            _length += count;
            return span;
        }

        private void Write(byte value) => Reserve(1)[0] = value;
        private void Write(int value) => MemoryMarshal.Write(Reserve(4), ref value);
        private void Write(uint value) => MemoryMarshal.Write(Reserve(4), ref value);
        private void Write(ushort value) => MemoryMarshal.Write(Reserve(2), ref value);
        private void Write(long value) => MemoryMarshal.Write(Reserve(8), ref value);
        private void Write(ulong value) => MemoryMarshal.Write(Reserve(8), ref value);
        private void Write(double value) => MemoryMarshal.Write(Reserve(8), ref value);
        private void Write(float value) => MemoryMarshal.Write(Reserve(4), ref value);

        private void WriteText(string text, int bytes)
        {
            Reserve(bytes);
            StorageSchema.Utf8.GetBytes(text, 0, text.Length, _buffer, _length - bytes);
        }

        private void WriteName(string name)
        {
            var bytes = StorageSchema.Utf8.GetByteCount(name);
            if (bytes > ushort.MaxValue || name.IndexOf('\0') >= 0) throw new NotSupportedException("Compact field name limit.");
            Write((ushort)bytes);
            WriteText(name, bytes);
        }

        private bool WriteDocument(BsonDocument document, int depth)
        {
            if (depth > 64) throw new NotSupportedException("Compact nesting limit.");
            if (document.Count > ushort.MaxValue) throw new NotSupportedException("Compact field count limit.");
            var elements = ArrayPool<KeyValuePair<string, BsonValue>>.Shared.Rent(document.Count);
            var count = 0;
            try
            {
                var nested = false;
                // Same order as GetElements: _id first, then insertion order.
                var raw = (Dictionary<string, BsonValue>)document.RawValue;
                if (raw.TryGetValue("_id", out var id)) elements[count++] = new KeyValuePair<string, BsonValue>("_id", id);
                foreach (var item in raw)
                {
                    if (!item.Key.Equals("_id", StringComparison.OrdinalIgnoreCase)) elements[count++] = item;
                    nested |= item.Value.IsArray || item.Value.IsDocument;
                }
                var schema = _catalog.Select(elements, count, Pending, _admit);
                // Dynamic scalar dictionaries cannot save space without a reused shape.
                // Avoid encoding/copying every value merely to reject the result later.
                if (_admit != null && depth == 0 && schema == null && !nested) return false;
                Write(schema?.Id ?? 0u);
                if (schema == null)
                {
                    Write((ushort)count);
                    for (var i = 0; i < count; i++)
                    {
                        WriteName(elements[i].Key);
                        WriteValue(elements[i].Value, depth + 1);
                    }
                }
                else
                {
                    Write(schema.Fingerprint);
                    var bitmap = Reserve((schema.Fields.Length + 7) / 8);
                    bitmap.Clear();
                    var next = 0;
                    for (var slot = 0; slot < schema.Fields.Length; slot++)
                    {
                        if (next < count && schema.Fields[slot] == elements[next].Key)
                        {
                            bitmap[slot / 8] |= (byte)(1 << (slot % 8));
                            next++;
                        }
                    }
                    for (var i = 0; i < count; i++) WriteValue(elements[i].Value, depth + 1);
                }
                return true;
            }
            finally { ArrayPool<KeyValuePair<string, BsonValue>>.Shared.Return(elements, true); }
        }

        private void WriteValue(BsonValue value, int depth)
        {
            if (depth > 64) throw new NotSupportedException("Compact nesting limit.");
            Write((byte)value.Type);
            switch (value.Type)
            {
                case BsonType.Document: WriteDocument(value.AsDocument, depth); break;
                case BsonType.Array:
                    var array = value.AsArray;
                    Write(array.Count);
                    for (var i = 0; i < array.Count; i++) WriteValue(array[i], depth + 1);
                    break;
                case BsonType.Int32: Write(value.AsInt32); break;
                case BsonType.Int64: Write(value.AsInt64); break;
                case BsonType.Double: Write(value.AsDouble); break;
                case BsonType.Decimal:
#if NETCOREAPP
                    Span<int> parts = stackalloc int[4];
                    decimal.GetBits(value.AsDecimal, parts);
#else
                    var parts = decimal.GetBits(value.AsDecimal);
#endif
                    foreach (var part in parts) Write(part);
                    break;
                case BsonType.String:
                    var text = value.AsString;
                    var length = StorageSchema.Utf8.GetByteCount(text);
                    Write(length);
                    WriteText(text, length);
                    break;
                case BsonType.Binary:
                    Write(value.AsBinary.Length);
                    value.AsBinary.AsSpan().CopyTo(Reserve(value.AsBinary.Length));
                    break;
                case BsonType.Guid:
#if NETCOREAPP
                    value.AsGuid.TryWriteBytes(Reserve(16));
#else
                    value.AsGuid.ToByteArray().AsSpan().CopyTo(Reserve(16));
#endif
                    break;
                case BsonType.ObjectId: value.AsObjectId.WriteBytes(Reserve(12)); break;
                case BsonType.Boolean: Write(value.AsBoolean ? (byte)1 : (byte)0); break;
                case BsonType.DateTime:
                    var date = value.AsDateTime;
                    var utc = date == DateTime.MinValue || date == DateTime.MaxValue ? date : date.ToUniversalTime();
                    Write(Convert.ToInt64((utc - BsonValue.UnixEpoch).TotalMilliseconds));
                    break;
                case BsonType.Vector:
                    Constants.ENSURE(value.AsVector.Length <= ushort.MaxValue, "Vector length must fit into UInt16");
                    Write((ushort)value.AsVector.Length);
                    foreach (var item in value.AsVector) Write(item);
                    break;
                case BsonType.Null:
                case BsonType.MinValue:
                case BsonType.MaxValue: break;
                default: throw new NotSupportedException("Unsupported compact value.");
            }
        }

        public void Dispose()
        {
            if (_buffer != null) ArrayPool<byte>.Shared.Return(_buffer, true);
            _buffer = null;
        }
    }
}
