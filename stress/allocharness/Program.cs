using System.Reflection;
using System.Runtime.CompilerServices;
var mode = args.Length > 0 ? args[0] : "load";
var reps = args.Length > 1 ? int.Parse(args[1]) : 1;
var stop = false;
var noise = new List<Thread>();
if (mode.Contains("load"))
{
    for (var t = 0; t < 6; t++)
    {
        var th = new Thread(() =>
        {
            var rnd = new Random();
            var keep = new List<object>();
            while (!Volatile.Read(ref stop))
            {
                // JIT pressure: fresh generic instantiations; GC pressure: allocations.
                if (!mode.Contains("nojit")) Noise.Jit(rnd.Next());
                if (!mode.Contains("noalloc")) keep.Add(new byte[rnd.Next(16, 90000)]);
                if (mode.Contains("gc")) GC.Collect(0);
                if (keep.Count > 200) keep.Clear();
            }
        }) { IsBackground = true };
        th.Start(); noise.Add(th);
    }
    Thread.Sleep(mode.Contains("delay") ? 300 : 5);
}
var type = typeof(LiteDB.Tests.Engine.SharedCoordinationPage_Tests);
var method = type.GetMethod("Steady_epoch_publication_allocates_no_managed_objects");
var failures = 0;
if (mode.Contains("sanity")) Console.WriteLine("sanity: " + typeof(LiteDB.Tests.Engine.SharedCoordinationPage_Tests).Assembly.GetType("LiteDB.Tests.Engine.ZzAllocDiag").GetMethod("Sanity").Invoke(null, null));
for (var r = 0; r < reps; r++)
{
    if (mode.Contains("diag")) { var res = (string)typeof(LiteDB.Tests.Engine.SharedCoordinationPage_Tests).Assembly.GetType("LiteDB.Tests.Engine.ZzAllocDiag").GetMethod("Run").Invoke(null, null); if (res != null) { failures++; Console.WriteLine(res.Length > 1500 ? res.Substring(0,1500) : res); } continue; }
    try { method.Invoke(Activator.CreateInstance(type), null); }
    catch (TargetInvocationException e) { failures++; Console.WriteLine("FAIL rep " + r + ": " + e.InnerException.GetType().Name + " " + e.InnerException.Message.Substring(0, Math.Min(200, e.InnerException.Message.Length))); }
}
stop = true;
Console.WriteLine("failures=" + failures);
static class Noise
{
    public static void Jit(int seed)
    {
        switch (seed % 8)
        {
            case 0: G<int>.M(seed); break; case 1: G<long>.M(seed); break; case 2: G<string>.M(seed); break; case 3: G<byte>.M(seed); break;
            case 4: G<short>.M(seed); break; case 5: G<double>.M(seed); break; case 6: G<object>.M(seed); break; default: G<float>.M(seed); break;
        }
        // force new dynamic methods to keep the JIT and the tiering queue busy
        if (seed % 64 == 0) { var dm = new System.Reflection.Emit.DynamicMethod("d" + seed, typeof(int), new[] { typeof(int) }); var il = dm.GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0); il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, seed); il.Emit(System.Reflection.Emit.OpCodes.Add); il.Emit(System.Reflection.Emit.OpCodes.Ret); ((Func<int,int>)dm.CreateDelegate(typeof(Func<int,int>)))(seed); }
    }
}
static class G<T> { [MethodImpl(MethodImplOptions.NoInlining)] public static int M(int x) { var a = new T[x % 7 + 1]; return a.Length + x; } }
