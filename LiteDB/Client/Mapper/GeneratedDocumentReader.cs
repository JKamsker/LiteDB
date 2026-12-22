using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>
    /// Forward-only view of one stored document for generated code. Valid only
    /// during the generated call; it never exposes a page buffer.
    /// </summary>
    public sealed class GeneratedDocumentReader
    {
        private BufferReader _reader;
        private Func<SchemaCatalog> _catalog;
        private CompactDocumentReader _compact;
        private readonly List<string> _strings = new List<string>();
        private bool _utcDate;
        private long _end;
        private StorageSchema _schema;
        private readonly byte[] _bitmap = new byte[(StorageSchema.MaxFields + 7) / 8];
        private int _slot;
        private int _slots;
        private int _hint;
        private bool _isCompact;
        private byte _bsonType;
        private BsonType _type;

        internal GeneratedDocumentReader() { }

        internal void Begin(BufferReader reader, Func<SchemaCatalog> catalog, bool utcDate)
        {
            _reader = reader;
            _catalog = catalog;
            _utcDate = utcDate;
            _schema = null;
            _slot = _hint = 0;
            var discriminator = reader.ReadInt32();
            _isCompact = discriminator < 5;
            if (!_isCompact)
            {
                _end = (long)reader.Position + discriminator - 5;
                return;
            }
            if (discriminator != CompactDocumentWriter.Magic || reader.ReadByte() != 1 || reader.ReadByte() != 0)
                throw new InvalidDataException("Invalid compact magic/version/flags.");
            var length = reader.ReadInt32();
            if (length < 16 || length > Constants.MAX_DOCUMENT_SIZE) throw new InvalidDataException("Invalid compact document length.");
            _end = (long)reader.Position + length - 10;
            _compact = new CompactDocumentReader(reader, length - 10, catalog, utcDate);
            var id = CompactValue.ReadUInt32(reader, _end);
            if (id == 0)
            {
                _slots = CompactValue.Bound(reader, _end, CompactValue.ReadUInt16(reader, _end), 3);
                return;
            }
            _schema = catalog().Get(id, CompactValue.ReadUInt64(reader, _end));
            _slots = _schema.Fields.Length;
            CompactValue.ReadBitmap(reader, _end, _schema, _bitmap, out _);
        }

        internal void Finish()
        {
            if (_reader.Position != _end) throw new InvalidDataException("Document element exceeds its container.");
            if (!_isCompact && _reader.ReadByte() != 0) throw new InvalidDataException("Missing document terminator.");
            _reader = null;
        }

        /// <summary>Move to the next stored field named in <paramref name="names"/>, skipping all others.</summary>
        public bool ReadField(string[] names, out int index)
        {
            while (this.NextField(out var name))
            {
                for (var i = 0; i < names.Length; i++)
                {
                    var candidate = _hint + i;
                    if (candidate >= names.Length) candidate -= names.Length;
                    if (!string.Equals(names[candidate], name, StringComparison.OrdinalIgnoreCase)) continue;
                    index = candidate;
                    _hint = candidate + 1;
                    return true;
                }
                this.Skip();
            }
            index = -1;
            return false;
        }

        private bool NextField(out string name)
        {
            name = null;
            if (_isCompact)
            {
                if (_schema != null) while (_slot < _slots && (_bitmap[_slot / 8] & (1 << (_slot % 8))) == 0) _slot++;
                if (_slot >= _slots) return false;
                name = _schema == null ? CompactValue.ReadName(_reader, _end) : _schema.Fields[_slot];
                _slot++;
                _type = (BsonType)CompactValue.ReadByte(_reader, _end);
                return true;
            }
            if (_reader.Position >= _end) return false;
            _bsonType = _reader.ReadByte();
            name = _reader.ReadCString();
            _type = _bsonType switch
            {
                0x01 => BsonType.Double, 0x02 => BsonType.String, 0x03 => BsonType.Document, 0x04 => BsonType.Array,
                0x05 => BsonType.Binary, 0x07 => BsonType.ObjectId, 0x08 => BsonType.Boolean, 0x09 => BsonType.DateTime,
                0x0A => BsonType.Null, 0x10 => BsonType.Int32, 0x12 => BsonType.Int64, 0x13 => BsonType.Decimal,
                0x64 => BsonType.Vector, 0x7F => BsonType.MaxValue, 0xFF => BsonType.MinValue,
                _ => throw new NotSupportedException("BSON type not supported")
            };
            return true;
        }

        /// <summary>Whether the current value is BSON null.</summary>
        public bool IsNull => _type == BsonType.Null;

        /// <summary>Whether the current value is a string.</summary>
        public bool IsString => _type == BsonType.String;

        /// <summary>Skip the current value.</summary>
        public void Skip()
        {
            if (_isCompact) CompactValue.Skip(_reader, _end, _catalog, 1, _type);
            else BsonElementReader.SkipValue(_reader, _bsonType, 1, _end);
        }

        /// <summary>Materialize the current value; the conversion of any unexpected type.</summary>
        public BsonValue ReadValue() => _isCompact
            ? _compact.ReadValue(_type, 1)
            : BsonElementReader.ReadValue(_reader, _bsonType, _utcDate, 1, _end);

        /// <summary>Read an Int32, converting other types as BsonValue does.</summary>
        public int ReadInt32() => _type == BsonType.Int32 ? _reader.ReadInt32() : this.ReadValue().AsInt32;
        /// <summary>Read an Int64, converting other types as BsonValue does.</summary>
        public long ReadInt64() => _type == BsonType.Int64 ? _reader.ReadInt64() : this.ReadValue().AsInt64;
        /// <summary>Read a Double, converting other types as BsonValue does.</summary>
        public double ReadDouble() => _type == BsonType.Double ? _reader.ReadDouble() : this.ReadValue().AsDouble;
        /// <summary>Read a Decimal, converting other types as BsonValue does.</summary>
        public decimal ReadDecimal() => _type == BsonType.Decimal ? _reader.ReadDecimal() : this.ReadValue().AsDecimal;
        /// <summary>Read a Boolean, converting other types as BsonValue does.</summary>
        public bool ReadBoolean() => _type == BsonType.Boolean
            ? (_isCompact ? CompactValue.ReadBoolean(_reader, _end) : _reader.ReadBoolean()) : this.ReadValue().AsBoolean;
        /// <summary>Read a Guid, converting other types as BsonValue does.</summary>
        public Guid ReadGuid() => _isCompact && _type == BsonType.Guid ? _reader.ReadGuid() : this.ReadValue().AsGuid;
        /// <summary>Read a DateTime, converting other types as BsonValue does.</summary>
        public DateTime ReadDateTime() => _type == BsonType.DateTime
            ? CompactValue.ReadDateTime(_reader, _end, _utcDate) : this.ReadValue().AsDateTime;

        /// <summary>Read a String, converting other types as BsonValue does.</summary>
        public string ReadString()
        {
            if (_type != BsonType.String) return this.ReadValue().AsString;
            return this.ReadText();
        }

        private string ReadText()
        {
            if (_isCompact) return CompactValue.ReadString(_reader, _end);
            var length = CompactValue.Bound(_reader, _end, _reader.ReadInt32());
            var value = _reader.ReadString(length - 1);
            if (_reader.ReadByte() != 0) throw new InvalidDataException("Missing string terminator.");
            return value;
        }

        private void ReadStrings()
        {
            _strings.Clear();
            if (_type != BsonType.Array)
            {
                foreach (var item in this.ReadValue().AsArray) _strings.Add(item.IsNull ? null : item.AsString);
                return;
            }
            if (_isCompact)
            {
                var count = CompactValue.Bound(_reader, _end, CompactValue.ReadInt32(_reader, _end));
                for (var i = 0; i < count; i++) this.ReadItem((BsonType)CompactValue.ReadByte(_reader, _end), 0);
                return;
            }
            var end = (long)_reader.Position + _reader.ReadInt32() - 1;
            while (_reader.Position < end)
            {
                var type = _reader.ReadByte();
                while (_reader.ReadByte() != 0) { }
                this.ReadItem(type == 0x02 ? BsonType.String : type == 0x0A ? BsonType.Null : BsonType.Document, type);
            }
            if (_reader.Position != end || _reader.ReadByte() != 0) throw new InvalidDataException("Array exceeds its container.");
        }

        private void ReadItem(BsonType type, byte bsonType)
        {
            if (type == BsonType.Null) _strings.Add(null);
            else if (type == BsonType.String) _strings.Add(this.ReadText());
            else _strings.Add((_isCompact ? _compact.ReadValue(type, 2) : BsonElementReader.ReadValue(_reader, bsonType, _utcDate, 2, _end)).AsString);
        }

        /// <summary>Read an array of strings into a new list.</summary>
        public List<string> ReadStringList() { this.ReadStrings(); return new List<string>(_strings); }
        /// <summary>Read an array of strings into a new array.</summary>
        public string[] ReadStringArray() { this.ReadStrings(); return _strings.ToArray(); }
    }

    /// <summary>Lets the engine finish a query with entities instead of documents.</summary>
    internal abstract class EntityMaterializer
    {
        internal abstract BsonDocument Read(BufferReader reader, Func<SchemaCatalog> catalog, bool utcDate);
    }

    /// <summary>One reused carrier per query: consumers take the entity before the next row is read.</summary>
    internal sealed class EntityCarrier<T> : BsonDocument
    {
        private static readonly Dictionary<string, BsonValue> _none = new Dictionary<string, BsonValue>(0, StringComparer.OrdinalIgnoreCase);
        internal EntityCarrier() : base(_none, true) { }
        internal T Entity { get; set; }
    }

    internal sealed class EntityMaterializer<T> : EntityMaterializer
    {
        private readonly GeneratedDocumentReader _document = new GeneratedDocumentReader();
        private readonly EntityCarrier<T> _carrier = new EntityCarrier<T>();
        private readonly GeneratedExecutionOptions _options;
        private readonly GeneratedEntityMap<T> _map;

        internal EntityMaterializer(GeneratedEntityMap<T> map, GeneratedExecutionOptions options)
        {
            _map = map;
            _options = options;
        }

        internal override BsonDocument Read(BufferReader reader, Func<SchemaCatalog> catalog, bool utcDate)
        {
            _document.Begin(reader, catalog, utcDate);
            _carrier.Entity = _map.Reader(_document, _options);
            _document.Finish();
            return _carrier;
        }
    }
}
