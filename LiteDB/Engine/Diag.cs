using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace LiteDB.Engine
{
    /// <summary>Throwaway diagnosis (perf slice 11): time per part of an insert, and switches. Never merged.</summary>
    internal static class Diag
    {
        internal enum P
        {
            Auto, GateWait, CollectionWait, PublicationWait, PinWait, UnpinWait, ReadIndexWait, NewPageWait, NewPageHeld,
            HeaderWait, HeaderHeld, WriterWait, WriterHeld, StreamLength, Allocate, Produce, FrameCopy, Checksum, Reserve, Write, Hint, Publish,
            Flush, CleanPages, ConfirmWait, ConfirmHeld, PreCrc, ReleaseSnapshots,
            Checkpoint, CheckpointGate, CheckpointLocks, CheckpointVerify, CheckpointLogSync, CheckpointCopy, CheckpointDataSync,
            CheckpointHeaderSync, CheckpointTruncate, Count
        }

        private static readonly HashSet<string> _switches = new HashSet<string>(
            (Environment.GetEnvironmentVariable("LITEDB_DIAG") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
        internal static readonly bool Timers = _switches.Contains("timers");
        internal static readonly bool NoHint = _switches.Contains("nohint");
        internal static readonly bool NoReserve = _switches.Contains("noreserve");
        internal static readonly bool PreCrc = _switches.Contains("precrc");
        internal static readonly bool BatchVerify = _switches.Contains("batchverify");
        internal static readonly bool OnePass = _switches.Contains("onepass");
        internal static readonly bool OneWrite = _switches.Contains("onewrite");

        [ThreadStatic] private static long[] _local;
        private static readonly List<long[]> _all = new List<long[]>();

        internal static long Now() => Timers ? Stopwatch.GetTimestamp() : 0;

        internal static void Add(P part, long started)
        {
            if (!Timers) return;
            var elapsed = Stopwatch.GetTimestamp() - started;
            var local = _local;
            if (local == null)
            {
                _local = local = new long[2 * (int)P.Count];
                lock (_all) _all.Add(local);
            }
            local[2 * (int)part] += elapsed;
            local[2 * (int)part + 1]++;
        }

        /// <summary>Called by reflection while no operation runs.</summary>
        public static void Reset()
        {
            lock (_all) foreach (var local in _all) Array.Clear(local, 0, local.Length);
        }

        /// <summary>part:microseconds:count, separated by semicolons.</summary>
        public static string Report()
        {
            var text = new StringBuilder();
            lock (_all)
            {
                for (var i = 0; i < (int)P.Count; i++)
                {
                    var ticks = _all.Sum(x => x[2 * i]);
                    var count = _all.Sum(x => x[2 * i + 1]);
                    text.Append((P)i).Append(':').Append(ticks * 1000000L / Stopwatch.Frequency).Append(':').Append(count).Append(';');
                }
            }
            return text.ToString();
        }
    }
}
