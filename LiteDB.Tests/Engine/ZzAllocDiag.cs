#if NET8_0_OR_GREATER
// STRESS-ONLY (fork branch stress/f-flakes, never merged): the pre-fix measurement of
// Steady_epoch_publication_allocates_no_managed_objects, for before/after counts.
using System;
using System.IO;
using LiteDB.Client.Shared;

namespace LiteDB.Tests.Engine
{
    public static class ZzAllocDiag
    {
        public static string Sanity()
        {
            object keep = null;
            var a = ThreadAllocation.Measure(() => { keep = new object(); });
            var b = ThreadAllocation.Measure(() => { keep = new byte[100]; });
            var c = ThreadAllocation.Measure(() => { });
            return a + " " + b + " " + c + (keep != null ? "" : "");
        }

        public static string Run()
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-diag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                using var page = SharedCoordinationPage.Open(Path.Combine(directory, "test.db"));
                page.Opened(0);
                for (var i = 0; i < 100; i++) Publish(page);
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 1000; i++) Publish(page);
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                return allocated == 0 ? null : "allocated=" + allocated;
            }
            finally { Directory.Delete(directory, true); }
        }

        static void Publish(SharedCoordinationPage page)
        {
            page.StructuralBegin();
            page.SlotReused();
            page.StructuralEnd(0);
            page.Committed(0);
        }
    }
}
#endif
