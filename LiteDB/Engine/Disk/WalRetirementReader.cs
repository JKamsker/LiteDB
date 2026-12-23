using System;
using System.Collections.Generic;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal static class WalRetirementReader
    {
        /// <summary>
        /// Replay original witnesses at their original physical positions, followed
        /// by any new incarnation. A torn unconfirmed reuse cannot invalidate older
        /// acknowledged transactions; its later confirmation still needs a matching
        /// count and digest. Root records themselves are never reusable.
        /// </summary>
        internal static IEnumerable<PageBuffer> Read(Stream raw, WalChecksum checksum, long length,
            Action<byte[], int, int> observe = null, long from = 0)
        {
            var frames = Diag.BatchVerify && observe != null ? 8 : 1;
            var bytes = new byte[frames * WalChecksum.FrameSize];
            var filled = 0; // bytes of the current chunk
            var next = 0; // offset of the next frame in it
            for (long position = from; position < length; position += PAGE_SIZE)
            {
                checksum.Retirement.Slots.TryGetValue(position, out var witnesses);
                if (witnesses != null)
                    foreach (var witness in witnesses) yield return witness.Replay();
                if (next + WalChecksum.FrameSize > filled)
                {
                    raw.Position = position / PAGE_SIZE * WalChecksum.FrameSize;
                    filled = raw.ReadFully(bytes, 0, (int)Math.Min(bytes.Length, (length - position) / PAGE_SIZE * WalChecksum.FrameSize));
                    next = 0;
                    if (filled < WalChecksum.FrameSize) throw new PageChecksumException(FileOrigin.Log, position);
                }
                var offset = next;
                next += WalChecksum.FrameSize;
                observe?.Invoke(bytes, offset, WalChecksum.FrameSize);
                var page = new PageBuffer(bytes, offset, 0) { Position = position, Origin = FileOrigin.Log };
                var valid = true;
                try { page.WalFrame = checksum.Validate(page, new BufferSlice(bytes, offset + PAGE_SIZE, WalChecksum.MetadataSize), position); }
                catch (PageChecksumException) when (witnesses != null) { valid = false; }
                if (!valid) continue;
                if (page.WalFrame.RetirementRecord) continue;
                var retired = false;
                if (witnesses != null)
                    foreach (var witness in witnesses) retired |= witness.Matches(page);
                if (!retired) yield return page;
            }
        }
    }
}
