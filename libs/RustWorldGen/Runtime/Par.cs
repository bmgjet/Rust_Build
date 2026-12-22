using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace RustWorldGen
{
    /// <summary>
    /// Worker threads for the generator. Only pure per-cell / per-candidate work runs in parallel; every random draw and
    /// every decision that changes state stays in the original order, so a seed gives the same map with any thread count.
    /// Sequential while a placement trace (WG_TRACE) is written.
    /// </summary>
    public static class Par
    {
        /// <summary>0 = automatic (logical cores − 1, at least 1), 1 = single-threaded, n = n threads.</summary>
        public static int Threads = Environment.GetEnvironmentVariable("WG_THREADS") is string s && int.TryParse(s, out int n) ? n : 0;

        public static int Count => Threads > 0 ? Threads : Math.Max(1, Environment.ProcessorCount - 1);
        public static bool On => Count > 1 && WgTrace.W == null;

        static ParallelOptions Opts => new ParallelOptions { MaxDegreeOfParallelism = Count };

        /// <summary>body(i) for i in [from, to), in parallel when <see cref="On"/>.</summary>
        public static void For(int from, int to, Action<int> body)
        {
            if (!On || to - from < 2) { for (int i = from; i < to; i++) body(i); return; }
            try { Parallel.For(from, to, Opts, body); }
            catch (AggregateException e) when (e.InnerExceptions.Count == 1) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
        }

        /// <summary>body(start, end) over [0, count) split into chunks (rows of a map: less scheduling than one item per row).</summary>
        public static void Ranges(int count, Action<int, int> body)
        {
            if (!On || count < 64) { body(0, count); return; }
            int chunk = Math.Max(4, count / (Count * 4));
            try { Parallel.ForEach(Partitioner.Create(0, count, chunk), Opts, r => body(r.Item1, r.Item2)); }
            catch (AggregateException e) when (e.InnerExceptions.Count == 1) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
        }
    }
}
