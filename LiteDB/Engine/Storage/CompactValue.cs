using System;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>Bounded primitives shared by the owning and borrowed compact readers.</summary>
    internal static class CompactValue
    {
        internal static int Bound(BufferReader reader, long end, int count, int minimumBytes = 1)
        {
            if (count < 0 || count > (end - reader.Position) / minimumBytes)
                throw new InvalidDataException("Compact length/count exceeds payload.");
            return count;
        }

        internal static byte ReadByte(BufferReader reader, long end) { Bound(reader, end, 1); return reader.ReadByte(); }
        internal static ushort ReadUInt16(BufferReader reader, long end) { Bound(reader, end, 2); return reader.ReadUInt16(); }
        internal static int ReadInt32(BufferReader reader, long end) { Bound(reader, end, 4); return reader.ReadInt32(); }
        internal static uint ReadUInt32(BufferReader reader, long end) { Bound(reader, end, 4); return reader.ReadUInt32(); }
        internal static ulong ReadUInt64(BufferReader reader, long end) { Bound(reader, end, 8); return unchecked((ulong)reader.ReadInt64()); }

        internal static bool ReadBoolean(BufferReader reader, long end)
        {
            var value = ReadByte(reader, end);
            if (value > 1) throw new InvalidDataException("Invalid compact boolean.");
            return value == 1;
        }

        internal static DateTime ReadDateTime(BufferReader reader, long end, bool utcDate)
        {
            var ms = unchecked((long)ReadUInt64(reader, end));
            if (ms >= 253402300800000) return DateTime.MaxValue;
            if (ms <= -62135596800000) return DateTime.MinValue;
            var date = BsonValue.UnixEpoch.AddMilliseconds(ms);
            return utcDate ? date : date.ToLocalTime();
        }

        internal static string ReadString(BufferReader reader, long end) =>
            reader.ReadStrictString(Bound(reader, end, ReadInt32(reader, end)));

        internal static string ReadName(BufferReader reader, long end)
        {
            var name = reader.ReadStrictString(Bound(reader, end, ReadUInt16(reader, end)));
            if (name.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid compact field name.");
            return name;
        }

        internal static Span<byte> ReadBitmap(BufferReader reader, long end, StorageSchema schema, Span<byte> buffer, out int present)
        {
            var fields = schema.Fields.Length;
            var bitmap = buffer.Slice(0, Bound(reader, end, (fields + 7) / 8));
            reader.Read(bitmap);
            var unused = fields % 8;
            if (unused != 0 && (bitmap[bitmap.Length - 1] >> unused) != 0) throw new InvalidDataException("Invalid presence bitmap.");
            present = 0;
            foreach (var value in bitmap) for (var bits = value; bits != 0; bits &= (byte)(bits - 1)) present++;
            return bitmap;
        }

        internal static void Skip(BufferReader reader, long end, Func<SchemaCatalog> catalog, int depth) =>
            Skip(reader, end, catalog, depth, (BsonType)ReadByte(reader, end));

        internal static void Skip(BufferReader reader, long end, Func<SchemaCatalog> catalog, int depth, BsonType type)
        {
            if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
            switch (type)
            {
                case BsonType.Document: SkipDocument(reader, end, catalog, depth); return;
                case BsonType.Array:
                    var count = Bound(reader, end, ReadInt32(reader, end));
                    for (var i = 0; i < count; i++) Skip(reader, end, catalog, depth + 1);
                    return;
                case BsonType.String:
                case BsonType.Binary: reader.Skip(Bound(reader, end, ReadInt32(reader, end))); return;
                case BsonType.Int32: reader.Skip(Bound(reader, end, 4)); return;
                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime: reader.Skip(Bound(reader, end, 8)); return;
                case BsonType.Decimal:
                case BsonType.Guid: reader.Skip(Bound(reader, end, 16)); return;
                case BsonType.ObjectId: reader.Skip(Bound(reader, end, 12)); return;
                case BsonType.Boolean: ReadBoolean(reader, end); return;
                case BsonType.Vector: reader.Skip(4 * Bound(reader, end, ReadUInt16(reader, end), 4)); return;
                case BsonType.Null:
                case BsonType.MinValue:
                case BsonType.MaxValue: return;
                default: throw new InvalidDataException("Unknown compact value type.");
            }
        }

        private static void SkipDocument(BufferReader reader, long end, Func<SchemaCatalog> catalog, int depth)
        {
            var id = ReadUInt32(reader, end);
            int count;
            if (id == 0)
            {
                count = Bound(reader, end, ReadUInt16(reader, end), 3);
                for (var i = 0; i < count; i++)
                {
                    reader.Skip(Bound(reader, end, ReadUInt16(reader, end)));
                    Skip(reader, end, catalog, depth + 1);
                }
                return;
            }
            var schema = catalog().Get(id, ReadUInt64(reader, end));
            Span<byte> bitmap = stackalloc byte[(StorageSchema.MaxFields + 7) / 8];
            ReadBitmap(reader, end, schema, bitmap, out count);
            for (var i = 0; i < count; i++) Skip(reader, end, catalog, depth + 1);
        }
    }
}
