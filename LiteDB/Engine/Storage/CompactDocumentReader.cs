using System;
using System.Collections.Generic;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>Decode a compact payload directly from its page segments.</summary>
    internal sealed class CompactDocumentReader : IDisposable
    {
        private readonly BufferReader _reader;
        private readonly long _end;
        private readonly Func<SchemaCatalog> _catalog;
        private readonly bool _utcDate;
        internal uint SchemaId { get; private set; }

        internal CompactDocumentReader(byte[] payload, Func<SchemaCatalog> catalog, bool utcDate)
            : this(new BufferReader(payload), payload.Length, catalog, utcDate)
        {
        }

        internal CompactDocumentReader(BufferReader reader, int length, Func<SchemaCatalog> catalog, bool utcDate)
        {
            _reader = reader;
            _end = (long)reader.Position + length;
            _catalog = catalog;
            _utcDate = utcDate;
        }

        internal BsonDocument Decode(HashSet<string> fields)
        {
            HashSet<string> selected = null;
            if (fields != null && fields.Count > 0)
            {
                selected = ReferenceEquals(fields.Comparer, StringComparer.OrdinalIgnoreCase)
                    ? fields : new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
            }
            var result = ReadDocument(0, selected);
            if (_reader.Position != _end) throw new InvalidDataException("Trailing compact bytes.");
            return result;
        }

        private BsonDocument ReadDocument(int depth, HashSet<string> selected = null)
        {
            if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
            BsonDocument result;
            var id = CompactValue.ReadUInt32(_reader, _end);
            if (id == 0)
            {
                var count = CompactValue.Bound(_reader, _end, CompactValue.ReadUInt16(_reader, _end), 3);
                result = BsonDocument.WithCapacity(selected == null ? count : Math.Min(count, selected.Count));
                for (var i = 0; i < count; i++) Read(result, CompactValue.ReadName(_reader, _end), depth, selected);
            }
            else
            {
                SchemaId = id;
                var schema = _catalog().Get(id, CompactValue.ReadUInt64(_reader, _end));
                Span<byte> bitmap = stackalloc byte[(StorageSchema.MaxFields + 7) / 8];
                bitmap = CompactValue.ReadBitmap(_reader, _end, schema, bitmap, out var present);
                result = BsonDocument.WithCapacity(selected == null ? present : Math.Min(present, selected.Count));
                for (var i = 0; i < schema.Fields.Length; i++)
                {
                    if ((bitmap[i / 8] & (1 << (i % 8))) != 0) Read(result, schema.Fields[i], depth, selected);
                }
            }
            return result;
        }

        private void Read(BsonDocument document, string name, int depth, HashSet<string> selected)
        {
            if (selected != null && !selected.Contains(name))
            {
                CompactValue.Skip(_reader, _end, _catalog, depth + 1);
                return;
            }
            var value = ReadValue(depth + 1);
            if (document.ContainsKey(name)) throw new InvalidDataException("Duplicate compact field.");
            document.Add(name, value);
        }

        private BsonValue ReadValue(int depth)
        {
            if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
            return ReadValue((BsonType)CompactValue.ReadByte(_reader, _end), depth);
        }

        internal BsonValue ReadValue(BsonType type, int depth)
        {
            switch (type)
            {
                case BsonType.Document: return ReadDocument(depth);
                case BsonType.Array:
                    var count = CompactValue.Bound(_reader, _end, CompactValue.ReadInt32(_reader, _end));
                    var items = new List<BsonValue>(count);
                    for (var i = 0; i < count; i++) items.Add(ReadValue(depth + 1));
                    return new BsonArray(items);
                case BsonType.Int32: return CompactValue.ReadInt32(_reader, _end);
                case BsonType.Int64: return (long)CompactValue.ReadUInt64(_reader, _end);
                case BsonType.Double: CompactValue.Bound(_reader, _end, 8); return _reader.ReadDouble();
                case BsonType.Decimal: CompactValue.Bound(_reader, _end, 16); return _reader.ReadDecimal();
                case BsonType.String: return CompactValue.ReadString(_reader, _end);
                case BsonType.Binary: return _reader.ReadBytes(CompactValue.Bound(_reader, _end, CompactValue.ReadInt32(_reader, _end)));
                case BsonType.Guid: CompactValue.Bound(_reader, _end, 16); return _reader.ReadGuid();
                case BsonType.ObjectId: CompactValue.Bound(_reader, _end, 12); return _reader.ReadObjectId();
                case BsonType.Boolean: return CompactValue.ReadBoolean(_reader, _end);
                case BsonType.DateTime: return CompactValue.ReadDateTime(_reader, _end, _utcDate);
                case BsonType.Vector:
                    var dimensions = CompactValue.Bound(_reader, _end, CompactValue.ReadUInt16(_reader, _end), 4);
                    var vector = new float[dimensions];
                    for (var i = 0; i < dimensions; i++) vector[i] = _reader.ReadSingle();
                    return new BsonVector(vector);
                case BsonType.Null: return BsonValue.Null;
                case BsonType.MinValue: return BsonValue.MinValue;
                case BsonType.MaxValue: return BsonValue.MaxValue;
                default: throw new InvalidDataException("Unknown compact value type.");
            }
        }

        public void Dispose() { }
    }
}
