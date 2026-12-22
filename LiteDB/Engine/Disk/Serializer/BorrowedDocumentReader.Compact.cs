using System;
using System.IO;

namespace LiteDB.Engine
{
    internal sealed partial class BorrowedDocumentReader
    {
        private readonly DataService _data;

        private void ReadCompact(int discriminator, PageAddress address, ulong active, BorrowedValueBuffer values, ref ulong found)
        {
            try
            {
                if (discriminator != CompactDocumentWriter.Magic || _reader.ReadByte() != 1 || _reader.ReadByte() != 0)
                    throw new InvalidDataException("Invalid compact magic/version/flags.");
                var length = _reader.ReadInt32();
                if (length < 16 || length > Constants.MAX_DOCUMENT_SIZE) throw new InvalidDataException("Invalid compact document length.");
                var end = (long)_reader.Position + length - 10;
                this.ReadCompactDocument(end, active, 0, values, ref found);
                if (_reader.Position != end) throw new InvalidDataException("Trailing compact bytes.");
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is LiteException || ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is NullReferenceException || ex is IndexOutOfRangeException)
            {
                throw new LiteException(LiteException.CORRUPT_DOCUMENT, ex, "Corrupt compact document in collection '{0}', address {1}: {2}", _data.CollectionName, address, ex.Message);
            }
        }

        private void ReadCompactDocument(long end, ulong active, int depth, BorrowedValueBuffer values, ref ulong found)
        {
            if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
            var id = CompactValue.ReadUInt32(_reader, end);
            if (id == 0)
            {
                var count = CompactValue.Bound(_reader, end, CompactValue.ReadUInt16(_reader, end), 3);
                for (var i = 0; i < count; i++)
                    this.ReadCompactField(end, CompactValue.ReadName(_reader, end), active, depth, values, ref found);
                return;
            }
            var schema = _data.ReadSchemas().Get(id, CompactValue.ReadUInt64(_reader, end));
            Span<byte> bitmap = stackalloc byte[(StorageSchema.MaxFields + 7) / 8];
            bitmap = CompactValue.ReadBitmap(_reader, end, schema, bitmap, out _);
            for (var i = 0; i < schema.Fields.Length; i++)
            {
                if ((bitmap[i / 8] & (1 << (i % 8))) != 0)
                    this.ReadCompactField(end, schema.Fields[i], active, depth, values, ref found);
            }
        }

        private void ReadCompactField(long end, string name, ulong active, int depth, BorrowedValueBuffer values, ref ulong found)
        {
            var terminal = 0UL;
            var children = 0UL;
            for (var bits = active; bits != 0; bits &= bits - 1)
            {
                var index = TrailingZeroCount(bits);
                var segments = _paths[index].Segments;
                if (!string.Equals(segments[depth], name, StringComparison.OrdinalIgnoreCase)) continue;
                var bit = 1UL << index;
                if (segments.Length != depth + 1) children |= bit;
                else if ((found & bit) == 0) terminal |= bit;
            }

            var type = (BsonType)CompactValue.ReadByte(_reader, end);
            if (type == BsonType.Document && children != 0)
            {
                this.SetTerminalTypes(terminal, BsonType.Document, values, ref found);
                this.ReadCompactDocument(end, children, depth + 1, values, ref found);
                return;
            }
            if (terminal == 0)
            {
                CompactValue.Skip(_reader, end, _data.ReadSchemas, depth + 1, type);
                return;
            }

            BorrowedBsonValue value;
            switch (type)
            {
                case BsonType.Double: CompactValue.Bound(_reader, end, 8); value = BorrowedBsonValue.FromDouble(_reader.ReadDouble()); break;
                case BsonType.String: value = BorrowedBsonValue.FromString(CompactValue.ReadString(_reader, end)); break;
                case BsonType.Guid: CompactValue.Bound(_reader, end, 16); value = BorrowedBsonValue.FromGuid(_reader.ReadGuid()); break;
                case BsonType.Boolean: value = BorrowedBsonValue.FromBoolean(CompactValue.ReadBoolean(_reader, end)); break;
                case BsonType.DateTime: value = BorrowedBsonValue.FromDateTime(CompactValue.ReadDateTime(_reader, end, _utcDate)); break;
                case BsonType.Null: value = BorrowedBsonValue.Null; break;
                case BsonType.Int32: value = BorrowedBsonValue.FromInt32(CompactValue.ReadInt32(_reader, end)); break;
                case BsonType.Int64: value = BorrowedBsonValue.FromInt64(unchecked((long)CompactValue.ReadUInt64(_reader, end))); break;
                case BsonType.Decimal: CompactValue.Bound(_reader, end, 16); value = BorrowedBsonValue.FromDecimal(_reader.ReadDecimal()); break;
                default:
                    value = BorrowedBsonValue.FromType(type);
                    CompactValue.Skip(_reader, end, _data.ReadSchemas, depth + 1, type);
                    break;
            }
            this.SetTerminalValues(terminal, value, values, ref found);
        }
    }
}
