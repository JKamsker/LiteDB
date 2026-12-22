using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// The IndexPage thats stores object data.
    /// </summary>
    internal class IndexPage : BasePage
    {
        /// <summary>
        /// Read existing IndexPage in buffer
        /// </summary>
        public IndexPage(PageBuffer buffer)
            : base(buffer)
        {
            if (this.PageType != PageType.Index)
            {
                ENSURE(false, "page type must be index page, but it is {0}", this.PageType);
            }

            if (this.PageType != PageType.Index) throw LiteException.InvalidPageType(PageType.Index, this);
        }

        /// <summary>
        /// Create new IndexPage
        /// </summary>
        public IndexPage(PageBuffer buffer, uint pageID)
            : base(buffer, pageID, PageType.Index)
        {
        }

        /// <summary>
        /// Read single IndexNode
        /// </summary>
        public IndexNode GetIndexNode(byte index)
        {
            var segment = base.Get(index);

            var node = new IndexNode(this, index, segment);

            return node;
        }

        /// <summary>Compare a stored key with a value, decoding only what the comparison needs.</summary>
        internal int CompareKey(int nodePosition, int nodeLength, BsonValue value, Collation collation)
        {
            this.EnsurePageOwnership();
            var offset = nodePosition + IndexNode.KeyOffset(_buffer.ReadByte(nodePosition + 1));
            ExtendedLengthHelper.ReadLength(_buffer[offset], _buffer[offset + 1], out var type, out _);
            var other = value.Type;
            if (type == other)
            {
                switch (type)
                {
                    case BsonType.Int32: return _buffer.ReadInt32(offset + 1).CompareTo(value.AsInt32);
                    case BsonType.Int64: return _buffer.ReadInt64(offset + 1).CompareTo(value.AsInt64);
                    case BsonType.Double: return _buffer.ReadDouble(offset + 1).CompareTo(value.AsDouble);
                    case BsonType.Guid: return _buffer.ReadGuid(offset + 1).CompareTo(value.AsGuid);
                }
            }
            if (type == BsonType.MinValue || type == BsonType.MaxValue) return type.Order(other);
            // Slice the node so container keys keep their segment bound.
            return this.Segment(nodePosition, nodeLength).ReadIndexKey(offset - nodePosition).CompareTo(value, collation);
        }

        /// <summary>
        /// Insert new IndexNode. After call this, "node" instance can't be changed
        /// </summary>
        public IndexNode InsertIndexNode(byte slot, byte level, BsonValue key, PageAddress dataBlock, int bytesLength)
        {
            var segment = base.Insert((ushort)bytesLength, out var index);

            var node = new IndexNode(this, index, segment, slot, level, key, dataBlock);

            return node;
        }

        /// <summary>
        /// Delete index node based on page index
        /// </summary>
        public void DeleteIndexNode(byte index)
        {
            base.Delete(index);
        }

        /// <summary>
        /// Get all index nodes inside this page
        /// </summary>
        public IEnumerable<IndexNode> GetIndexNodes()
        {
            foreach (var index in base.GetUsedIndexs())
            {
                yield return this.GetIndexNode(index);
            }
        }

        /// <summary>
        /// Get page index slot on FreeIndexPageID 
        /// 8160 - 600 : Slot #0
        /// 599  -   0 : Slot #1 (no page in list)
        /// </summary>
        public static byte FreeIndexSlot(int freeBytes)
        {
            ENSURE(freeBytes >= 0, "freeBytes must be positive");

            return freeBytes >= MAX_INDEX_LENGTH ? (byte)0 : (byte)1;
        }
    }

    internal static class BsonTypeOrder
    {
        internal static int Order(this BsonType left, BsonType right) => left < right ? -1 : left > right ? 1 : 0;
    }
}