namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class PerfMonitor
{
    public const int SampleSeconds = 15;
    public const int SamplesPerLine = 4;

    public const int SlowRequestMs = 3000;
    public const int SlowSqlMs = 1000;
    public const int HeavyOpMs = 2000;
    public const long HeavyOpAllocBytes = 50L * 1024 * 1024;
    public const int HeavyOpSql = 200;
    public const int MaxSingleLinesPerMinute = 12;

    private const int MaxKeys = 400;
    private const string OtherKey = "(other)";

    private static int started;
    private static Timer timer;
    private static IDisposable listenersSubscription;
    private static RuntimeListener runtimeListener;
    private static int ticking;

    private static readonly object Gate = new object();
    private static Window window = new Window();
    private static Sample last;
    private static int samplesInWindow;
    private static long inFlightRequests;
    private static long exceptions;
    private static int exceptionKeys;
    private static readonly ConcurrentDictionary<string, int> ExceptionTypes = new ConcurrentDictionary<string, int>();

    private static readonly ConcurrentQueue<(string Text, Dictionary<string, object> Payload)> Pending =
        new ConcurrentQueue<(string, Dictionary<string, object>)>();
    private static readonly ConcurrentDictionary<OpScope, byte> ActiveOps = new ConcurrentDictionary<OpScope, byte>();
    private static readonly HashSet<string> ListenersSeen = new HashSet<string>();

    private static readonly AsyncLocal<Scope> CurrentScope = new AsyncLocal<Scope>();

    public static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref started, 1) == 1)
            return;
        try
        {
            NativeHeap.EnsureSqliteLimit();
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;

            var suppress = !ExecutionContext.IsFlowSuppressed();
            var flow = suppress ? ExecutionContext.SuppressFlow() : default;
            try
            {
                listenersSubscription = DiagnosticListener.AllListeners.Subscribe(new AllListenersObserver());
                runtimeListener = new RuntimeListener();
                timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(SampleSeconds));
            }
            finally
            {
                if (suppress)
                    flow.Undo();
            }
            App.Log.Info("Perf: monitor started - " + EnvironmentText(), EnvironmentPayload());
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Perf: the monitor could not start: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static bool Running => timer != null && runtimeListener != null && listenersSubscription != null;

    public static IDisposable Op(string name, string detail = null)
    {
        EnsureStarted();
        try
        {
            return new OpScope(name ?? "?", detail);
        }
        catch (Exception)
        {
            return NoOp.Instance;
        }
    }

    private abstract class Scope
    {
        public Scope Parent;
        public long SqlCount;
        public long SqlTicks;
    }

    private sealed class OpScope : Scope, IDisposable
    {
        public readonly string Name;
        public readonly string Detail;
        public readonly long StartTs = Stopwatch.GetTimestamp();
        private readonly int threadId = Environment.CurrentManagedThreadId;
        private readonly long threadAllocStart = GC.GetAllocatedBytesForCurrentThread();
        private readonly long processAllocStart = GC.GetTotalAllocatedBytes(false);
        private readonly double threadCpuStartMs = ThreadCpuMs();
        private readonly TimeSpan processCpuStart = ProcessCpu();
        private readonly long workingSetStart = Environment.WorkingSet;
        private int disposed;

        public OpScope(string name, string detail)
        {
            Name = Shorten(name, 80);
            Detail = Shorten(detail, 80);
            Parent = CurrentScope.Value;
            CurrentScope.Value = this;
            ActiveOps.TryAdd(this, 0);
        }

        public double ElapsedSeconds => (Stopwatch.GetTimestamp() - StartTs) / (double)Stopwatch.Frequency;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
                return;
            try
            {
                ActiveOps.TryRemove(this, out _);
                if (CurrentScope.Value == this)
                    CurrentScope.Value = Parent;
                if (Parent != null)
                {
                    Interlocked.Add(ref Parent.SqlCount, SqlCount);
                    Interlocked.Add(ref Parent.SqlTicks, SqlTicks);
                }

                var ms = (Stopwatch.GetTimestamp() - StartTs) * 1000.0 / Stopwatch.Frequency;
                var sameThread = Environment.CurrentManagedThreadId == threadId;
                long? threadAlloc = sameThread ? GC.GetAllocatedBytesForCurrentThread() - threadAllocStart : (long?)null;
                var processAlloc = GC.GetTotalAllocatedBytes(false) - processAllocStart;
                var cpuNow = sameThread ? ThreadCpuMs() : -1;
                double? threadCpu = sameThread && threadCpuStartMs >= 0 && cpuNow >= 0 ? cpuNow - threadCpuStartMs : (double?)null;
                var processCpu = (ProcessCpu() - processCpuStart).TotalMilliseconds;
                var wsDelta = Environment.WorkingSet - workingSetStart;
                var sqlMs = SqlTicks * 1000.0 / Stopwatch.Frequency;

                lock (Gate)
                {
                    var s = Bounded(window.Ops, Name, () => new OpStat());
                    s.Count++;
                    s.Ms += ms;
                    s.MaxMs = Math.Max(s.MaxMs, ms);
                    s.CpuMs += threadCpu ?? 0;
                    s.AllocBytes += threadAlloc ?? 0;
                    s.Sql += SqlCount;
                    s.SqlMs += sqlMs;
                }

                var heavy = ms >= HeavyOpMs || (threadAlloc ?? 0) >= HeavyOpAllocBytes || SqlCount >= HeavyOpSql
                            || (threadCpu ?? 0) >= 1000;
                if (heavy && TakeSingleLine())
                {
                    var text = new StringBuilder("Perf op: ").Append(Name);
                    if (!string.IsNullOrEmpty(Detail))
                        text.Append(" '").Append(Detail).Append('\'');
                    text.Append(' ').Append(Sec(ms)).Append(" s");

                    text.Append(", own cpu ").Append(threadCpu.HasValue ? Sec(threadCpu.Value) + " s" : "n/a")
                        .Append(", own alloc ").Append(threadAlloc.HasValue ? MbText(threadAlloc.Value) + " MB" : "n/a");
                    text.Append(", sql ").Append(SqlCount).Append(" in ").Append(Sec(sqlMs)).Append(" s");
                    text.Append(" | whole process meanwhile: cpu ").Append(Sec(processCpu)).Append(" s, alloc ")
                        .Append(MbText(processAlloc)).Append(" MB, ws ").Append(wsDelta >= 0 ? "+" : "").Append(MbText(wsDelta)).Append(" MB");
                    Enqueue(text.ToString(), new Dictionary<string, object>
                    {
                        ["perf"] = "op",
                        ["name"] = Name,
                        ["detail"] = Detail ?? "",
                        ["ms"] = Math.Round(ms),
                        ["threadCpuMs"] = threadCpu.HasValue ? Math.Round(threadCpu.Value) : (object)null,
                        ["processCpuMs"] = Math.Round(processCpu),
                        ["threadAllocMb"] = threadAlloc.HasValue ? Mb(threadAlloc.Value) : (object)null,
                        ["processAllocMb"] = Mb(processAlloc),
                        ["sql"] = SqlCount,
                        ["sqlMs"] = Math.Round(sqlMs),
                        ["wsDeltaMb"] = Mb(wsDelta),
                    });
                }
            }
            catch (Exception)
            {

            }
        }
    }

    private sealed class RequestScope : Scope
    {
        public string Method;
        public string Path;
        public long StartTs;
    }

    private sealed class NoOp : IDisposable
    {
        public static readonly NoOp Instance = new NoOp();
        public void Dispose() { }
    }

    private sealed class Window
    {
        public readonly List<double> CpuPercent = new List<double>();
        public long MaxWorkingSet;
        public double MaxLagMs;
        public long Requests, Upgraded;
        public double RequestMs, RequestMaxMs;
        public string RequestMaxPath = "";
        public readonly Dictionary<string, PathStat> Paths = new Dictionary<string, PathStat>();
        public long Sql, SqlErrors, SqlLocked;
        public double SqlMs;
        public readonly Dictionary<string, SqlStat> Statements = new Dictionary<string, SqlStat>();
        public readonly Dictionary<string, OpStat> Ops = new Dictionary<string, OpStat>();
        public readonly Dictionary<string, long> AllocByType = new Dictionary<string, long>();
        public readonly Dictionary<string, long> LargeAllocByType = new Dictionary<string, long>();
        public readonly Dictionary<string, int> GcTriggers = new Dictionary<string, int>();
        public int SingleLines;
    }

    private sealed class PathStat { public long Count; public double Ms, MaxMs, SqlMs; public long Sql; }
    private sealed class SqlStat { public long Count, Errors; public double Ms, MaxMs; }
    private sealed class OpStat { public long Count, AllocBytes, Sql; public double Ms, MaxMs, CpuMs, SqlMs; }

    private static T Bounded<T>(Dictionary<string, T> map, string key, Func<T> create)
    {
        if (map.TryGetValue(key, out var value))
            return value;
        if (map.Count >= MaxKeys)
            key = OtherKey;
        if (!map.TryGetValue(key, out value))
            map[key] = value = create();
        return value;
    }

    private static void AddTo(Dictionary<string, long> map, string key, long amount)
    {
        if (!map.ContainsKey(key) && map.Count >= MaxKeys)
            key = OtherKey;
        map[key] = (map.TryGetValue(key, out var v) ? v : 0) + amount;
    }

    private static bool TakeSingleLine()
    {
        lock (Gate)
        {
            if (window.SingleLines >= MaxSingleLinesPerMinute)
                return false;
            window.SingleLines++;
            return true;
        }
    }

    private sealed class Sample
    {
        public long Ts;
        public TimeSpan Cpu;
        public long WorkingSet, Private;
        public long GcCommitted, GcHeap, GcFragmented, GcLoh, GcPoh, Gen2;
        public double GcPausePercent;
        public long Allocated;
        public TimeSpan Pause;
        public int Gc0, Gc1, Gc2;
        public long LockContention;
        public int PoolThreads;
        public long PoolPending, PoolCompleted;
        public long Exceptions;
        public Dictionary<string, long> Status;
        public long? MajorFaults;
        public long? ReadBytes, WriteBytes;
        public Cgroup Group;
        public long? SqliteUsed, SqliteHigh;
    }

    private sealed class Cgroup
    {
        public long? Usage, Limit;
        public Dictionary<string, long> Stat;
        public Dictionary<string, long> Events;
        public long? ThrottledUs, CpuUsageUs;
        public double? CpuLimitCores;
        public double? MemoryPressure, IoPressure, CpuPressure;
    }

    private static void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1)
            return;
        try
        {
            FlushPending();
            var s = TakeSample();
            Sample previous;
            lock (Gate)
            {
                previous = last;
                last = s;
                lineStart ??= s;
                if (previous != null)
                {
                    var wallMs = (s.Ts - previous.Ts) * 1000.0 / Stopwatch.Frequency;
                    if (wallMs > 0)
                        window.CpuPercent.Add(100.0 * (s.Cpu - previous.Cpu).TotalMilliseconds / (wallMs * Environment.ProcessorCount));
                    window.MaxLagMs = Math.Max(window.MaxLagMs, wallMs - SampleSeconds * 1000.0);
                }
                window.MaxWorkingSet = Math.Max(window.MaxWorkingSet, s.WorkingSet);
                samplesInWindow++;
            }

            if (samplesInWindow >= SamplesPerLine)
                Emit(s);
        }
        catch (Exception ex)
        {
            try { App.Log.Warning($"Perf: sample failed: {ex.GetType().Name}: {ex.Message}"); } catch (Exception) { }
        }
        finally
        {
            Interlocked.Exchange(ref ticking, 0);
        }
    }

    private static Sample lineStart;

    private static Sample TakeSample()
    {
        var s = new Sample { Ts = Stopwatch.GetTimestamp() };
        using (var p = Process.GetCurrentProcess())
        {
            s.Cpu = p.TotalProcessorTime;
            s.WorkingSet = p.WorkingSet64;
            s.Private = p.PrivateMemorySize64;
        }
        var gc = GC.GetGCMemoryInfo();
        s.GcCommitted = gc.TotalCommittedBytes;
        s.GcHeap = gc.HeapSizeBytes;
        s.GcFragmented = gc.FragmentedBytes;
        s.GcPausePercent = gc.PauseTimePercentage;
        var generations = gc.GenerationInfo;
        if (generations.Length > 2) s.Gen2 = generations[2].SizeAfterBytes;
        if (generations.Length > 3) s.GcLoh = generations[3].SizeAfterBytes;
        if (generations.Length > 4) s.GcPoh = generations[4].SizeAfterBytes;
        s.Allocated = GC.GetTotalAllocatedBytes(false);
        s.Pause = GC.GetTotalPauseDuration();
        s.Gc0 = GC.CollectionCount(0);
        s.Gc1 = GC.CollectionCount(1);
        s.Gc2 = GC.CollectionCount(2);
        s.LockContention = Monitor.LockContentionCount;
        s.PoolThreads = ThreadPool.ThreadCount;
        s.PoolPending = ThreadPool.PendingWorkItemCount;
        s.PoolCompleted = ThreadPool.CompletedWorkItemCount;
        s.Exceptions = Interlocked.Read(ref exceptions);
        s.Status = ParseKeyValues(ReadText("/proc/self/status"));
        s.MajorFaults = ProcStatField(ReadText("/proc/self/stat"), 9);
        var io = ParseKeyValues(ReadText("/proc/self/io"));
        if (io != null)
        {
            s.ReadBytes = io.TryGetValue("read_bytes", out var r) ? r : (long?)null;
            s.WriteBytes = io.TryGetValue("write_bytes", out var w) ? w : (long?)null;
        }
        s.Group = ReadCgroup();
        ReadSqliteMemory(s);
        return s;
    }

    private static void Emit(Sample s)
    {
        Window w;
        Sample from;
        lock (Gate)
        {
            w = window;
            window = new Window();
            samplesInWindow = 0;
            from = lineStart;
            lineStart = s;
        }
        if (from == null || from == s)
            return;

        var minutes = Math.Max((s.Ts - from.Ts) / (double)Stopwatch.Frequency / 60.0, 0.01);
        var cpuAvg = w.CpuPercent.Count > 0 ? w.CpuPercent.Average() : 0;
        var cpuMax = w.CpuPercent.Count > 0 ? w.CpuPercent.Max() : 0;
        var anon = Kb(s.Status, "RssAnon");
        var file = Kb(s.Status, "RssFile");
        var rss = Kb(s.Status, "VmRSS");

        var nativeEstimate = (anon ?? s.Private) - s.GcCommitted;

        var malloc = NativeHeap.Read();
        var retained = NativeHeap.Retained(anon, s.GcCommitted, malloc);
        var allocMbPerMin = Mb(s.Allocated - from.Allocated) / minutes;
        var pausePct = 100.0 * (s.Pause - from.Pause).TotalMilliseconds / Math.Max((s.Ts - from.Ts) * 1000.0 / Stopwatch.Frequency, 1);
        var g = s.Group;
        var gFrom = from.Group;

        var text = new StringBuilder("Perf: ");
        text.Append("cpu ").Append(Pct(cpuAvg)).Append("% avg / ").Append(Pct(cpuMax)).Append("% max of ")
            .Append(Environment.ProcessorCount).Append(" cores");
        text.Append(", ws ").Append(MbText(s.WorkingSet)).Append(" MB");
        if (anon.HasValue) text.Append(" (anon ").Append(MbText(anon.Value)).Append(", file ").Append(MbText(file ?? 0)).Append(')');
        text.Append(", gc committed ").Append(MbText(s.GcCommitted)).Append(" MB (heap ").Append(MbText(s.GcHeap))
            .Append(", frag ").Append(MbText(s.GcFragmented)).Append(", loh ").Append(MbText(s.GcLoh)).Append(')');
        text.Append(", native ~").Append(MbText(nativeEstimate)).Append(" MB");
        if (s.SqliteUsed.HasValue) text.Append(", sqlite ").Append(MbText(s.SqliteUsed.Value)).Append(" MB");
        if (malloc != null)
            text.Append(", malloc in use ").Append(MbText(malloc.InUse + malloc.Mmapped)).Append(" free ").Append(MbText(malloc.Free))
                .Append(" retained ~").Append(MbText(retained ?? 0)).Append(" MB");
        if (g?.Usage != null)
        {
            text.Append(", cgroup ").Append(MbText(g.Usage.Value)).Append('/').Append(g.Limit.HasValue ? MbText(g.Limit.Value) : "max").Append(" MB");
            var cache = Stat(g, "file") ?? Stat(g, "cache");
            if (cache.HasValue) text.Append(" (page cache ").Append(MbText(cache.Value)).Append(')');
        }
        text.Append(", alloc ").Append(Num(allocMbPerMin)).Append(" MB/min");
        text.Append(", gc ").Append(s.Gc0 - from.Gc0).Append('/').Append(s.Gc1 - from.Gc1).Append('/').Append(s.Gc2 - from.Gc2)
            .Append(" pause ").Append(Num(pausePct)).Append('%');
        if (s.MajorFaults.HasValue && from.MajorFaults.HasValue) text.Append(", majflt ").Append(s.MajorFaults - from.MajorFaults);
        if (s.ReadBytes.HasValue && from.ReadBytes.HasValue)
            text.Append(", disk read ").Append(MbText(s.ReadBytes.Value - from.ReadBytes.Value)).Append(" MB write ").Append(MbText((s.WriteBytes ?? 0) - (from.WriteBytes ?? 0))).Append(" MB");
        if (g?.ThrottledUs != null && gFrom?.ThrottledUs != null)
            text.Append(", throttled ").Append(Sec((g.ThrottledUs.Value - gFrom.ThrottledUs.Value) / 1000.0)).Append(" s");
        if (g?.MemoryPressure != null || g?.IoPressure != null)
            text.Append(", pressure mem ").Append(Num(g.MemoryPressure ?? 0)).Append("% io ").Append(Num(g.IoPressure ?? 0))
                .Append("% cpu ").Append(Num(g.CpuPressure ?? 0)).Append('%');
        var limitHits = EventDelta(g, gFrom, "max");
        var oomKills = EventDelta(g, gFrom, "oom_kill");
        if (limitHits > 0 || oomKills > 0) text.Append(", limit hit ").Append(limitHits).Append("x, oom kill ").Append(oomKills);
        text.Append(", pool ").Append(s.PoolThreads).Append(" threads ").Append(s.PoolPending).Append(" queued");
        if (w.MaxLagMs > 500) text.Append(", timer late ").Append(Sec(w.MaxLagMs)).Append(" s");
        if (s.Exceptions > from.Exceptions) text.Append(", exceptions ").Append(s.Exceptions - from.Exceptions);
        text.Append(", http ").Append(w.Requests);
        if (w.Requests > 0) text.Append(" (max ").Append(Sec(w.RequestMaxMs)).Append(" s ").Append(w.RequestMaxPath).Append(')');
        text.Append(", sql ").Append(w.Sql).Append(" in ").Append(Sec(w.SqlMs)).Append(" s");
        if (w.SqlErrors > 0) text.Append(" (").Append(w.SqlErrors).Append(" errors, ").Append(w.SqlLocked).Append(" locked)");
        var database = ReadDatabaseState();
        if (database != null)
            text.Append(", db ").Append(database.DatabaseBytes.HasValue ? MbText(database.DatabaseBytes.Value) + " MB" : "?")
                .Append(" journal ").Append(database.Journal ?? "?")
                .Append(" wal ").Append(database.WalBytes.HasValue ? MbText(database.WalBytes.Value) + " MB" : "?");
        var active = ActiveOps.Keys.OrderBy(o => o.StartTs).Take(5)
            .Select(o => $"{o.Name}{(string.IsNullOrEmpty(o.Detail) ? "" : " '" + o.Detail + "'")} ({o.ElapsedSeconds:0} s)").ToList();
        if (active.Count > 0) text.Append(", running: ").Append(string.Join("; ", active));

        var payload = new Dictionary<string, object>
        {
            ["perf"] = "minute",
            ["cores"] = Environment.ProcessorCount,
            ["cpuAvg"] = Math.Round(cpuAvg, 1),
            ["cpuMax"] = Math.Round(cpuMax, 1),
            ["wsMb"] = Mb(s.WorkingSet),
            ["wsMaxMb"] = Mb(w.MaxWorkingSet),
            ["privateMb"] = Mb(s.Private),
            ["rssMb"] = rss.HasValue ? Mb(rss.Value) : (object)null,
            ["anonMb"] = anon.HasValue ? Mb(anon.Value) : (object)null,
            ["fileMb"] = file.HasValue ? Mb(file.Value) : (object)null,
            ["swapMb"] = Kb(s.Status, "VmSwap") is long swap ? Mb(swap) : (object)null,
            ["osThreads"] = Kb(s.Status, "Threads", isKb: false),
            ["gcCommittedMb"] = Mb(s.GcCommitted),
            ["gcHeapMb"] = Mb(s.GcHeap),
            ["gcFragMb"] = Mb(s.GcFragmented),
            ["gen2Mb"] = Mb(s.Gen2),
            ["lohMb"] = Mb(s.GcLoh),
            ["pohMb"] = Mb(s.GcPoh),
            ["nativeMb"] = Mb(nativeEstimate),
            ["sqliteMb"] = s.SqliteUsed.HasValue ? Mb(s.SqliteUsed.Value) : (object)null,
            ["sqliteHighMb"] = s.SqliteHigh.HasValue ? Mb(s.SqliteHigh.Value) : (object)null,
            ["mallocArenaMb"] = malloc != null ? Mb(malloc.Arena) : (object)null,
            ["mallocInUseMb"] = malloc != null ? Mb(malloc.InUse) : (object)null,
            ["mallocFreeMb"] = malloc != null ? Mb(malloc.Free) : (object)null,
            ["mallocMmapMb"] = malloc != null ? Mb(malloc.Mmapped) : (object)null,
            ["mallocFreeChunks"] = malloc != null ? malloc.FreeChunks : (object)null,
            ["mallocTopMb"] = malloc != null ? Mb(malloc.TopReleasable) : (object)null,
            ["retainedMb"] = retained.HasValue ? Mb(retained.Value) : (object)null,
            ["allocMbMin"] = Math.Round(allocMbPerMin, 1),
            ["gc0"] = s.Gc0 - from.Gc0,
            ["gc1"] = s.Gc1 - from.Gc1,
            ["gc2"] = s.Gc2 - from.Gc2,
            ["pausePct"] = Math.Round(pausePct, 2),
            ["majflt"] = s.MajorFaults.HasValue && from.MajorFaults.HasValue ? s.MajorFaults - from.MajorFaults : null,
            ["diskReadMb"] = s.ReadBytes.HasValue && from.ReadBytes.HasValue ? Mb(s.ReadBytes.Value - from.ReadBytes.Value) : (object)null,
            ["diskWriteMb"] = s.WriteBytes.HasValue && from.WriteBytes.HasValue ? Mb(s.WriteBytes.Value - from.WriteBytes.Value) : (object)null,
            ["cgUsageMb"] = g?.Usage != null ? Mb(g.Usage.Value) : (object)null,
            ["cgLimitMb"] = g?.Limit != null ? Mb(g.Limit.Value) : (object)null,
            ["cgAnonMb"] = Stat(g, "anon") is long cgAnon ? Mb(cgAnon) : (Stat(g, "total_rss") is long rss1 ? Mb(rss1) : (object)null),
            ["cgFileMb"] = Stat(g, "file") is long cgFile ? Mb(cgFile) : (Stat(g, "total_cache") is long cache1 ? Mb(cache1) : (object)null),
            ["cgRefaults"] = StatDelta(g, gFrom, "workingset_refault_file") ?? StatDelta(g, gFrom, "workingset_refault"),
            ["cgMajflt"] = StatDelta(g, gFrom, "pgmajfault") ?? StatDelta(g, gFrom, "total_pgmajfault"),
            ["cgLimitHits"] = limitHits,
            ["cgOomKills"] = oomKills,
            ["cgCpuCores"] = g?.CpuLimitCores,
            ["throttledMs"] = g?.ThrottledUs != null && gFrom?.ThrottledUs != null ? (g.ThrottledUs - gFrom.ThrottledUs) / 1000 : null,
            ["psiMem"] = g?.MemoryPressure,
            ["psiIo"] = g?.IoPressure,
            ["psiCpu"] = g?.CpuPressure,
            ["poolThreads"] = s.PoolThreads,
            ["poolQueued"] = s.PoolPending,
            ["poolDone"] = s.PoolCompleted - from.PoolCompleted,
            ["lockContention"] = s.LockContention - from.LockContention,
            ["timerLateMs"] = Math.Round(Math.Max(0, w.MaxLagMs)),
            ["exceptions"] = s.Exceptions - from.Exceptions,
            ["http"] = w.Requests,
            ["httpMs"] = Math.Round(w.RequestMs),
            ["httpMaxMs"] = Math.Round(w.RequestMaxMs),
            ["httpInFlight"] = Interlocked.Read(ref inFlightRequests),
            ["httpUpgraded"] = w.Upgraded,
            ["sql"] = w.Sql,
            ["sqlMs"] = Math.Round(w.SqlMs),
            ["sqlErrors"] = w.SqlErrors,
            ["sqlLocked"] = w.SqlLocked,
            ["dbMb"] = database?.DatabaseBytes is long dbBytes ? Mb(dbBytes) : (object)null,
            ["walMb"] = database?.WalBytes is long walBytes ? Mb(walBytes) : (object)null,
            ["journal"] = database?.Journal,
            ["topPaths"] = w.Paths.OrderByDescending(x => x.Value.Ms).Take(6).Select(x => new Dictionary<string, object>
            {
                ["path"] = x.Key,
                ["n"] = x.Value.Count,
                ["ms"] = Math.Round(x.Value.Ms),
                ["maxMs"] = Math.Round(x.Value.MaxMs),
                ["sql"] = x.Value.Sql,
                ["sqlMs"] = Math.Round(x.Value.SqlMs)
            }).ToList(),
            ["topSql"] = w.Statements.OrderByDescending(x => x.Value.Ms).Take(6).Select(x => new Dictionary<string, object>
            {
                ["sql"] = SqlShape(x.Key),
                ["n"] = x.Value.Count,
                ["ms"] = Math.Round(x.Value.Ms),
                ["maxMs"] = Math.Round(x.Value.MaxMs),
                ["errors"] = x.Value.Errors
            }).ToList(),
            ["ops"] = w.Ops.OrderByDescending(x => x.Value.Ms).Take(8).Select(x => new Dictionary<string, object>
            {
                ["name"] = x.Key,
                ["n"] = x.Value.Count,
                ["ms"] = Math.Round(x.Value.Ms),
                ["maxMs"] = Math.Round(x.Value.MaxMs),
                ["cpuMs"] = Math.Round(x.Value.CpuMs),
                ["allocMb"] = Mb(x.Value.AllocBytes),
                ["sql"] = x.Value.Sql,
                ["sqlMs"] = Math.Round(x.Value.SqlMs)
            }).ToList(),
            ["running"] = active,
            ["allocByType"] = w.AllocByType.OrderByDescending(x => x.Value).Take(8)
                .Select(x => new Dictionary<string, object> { ["type"] = x.Key, ["mb"] = Mb(x.Value) }).ToList(),
            ["largeAllocByType"] = w.LargeAllocByType.OrderByDescending(x => x.Value).Take(5)
                .Select(x => new Dictionary<string, object> { ["type"] = x.Key, ["mb"] = Mb(x.Value) }).ToList(),
            ["gcTriggers"] = w.GcTriggers.OrderByDescending(x => x.Value).Take(6)
                .Select(x => new Dictionary<string, object> { ["trigger"] = x.Key, ["n"] = x.Value }).ToList(),
            ["exceptionTypes"] = DrainExceptionTypes(),
        };
        App.Log.Info(text.ToString(), payload);
        NativeHeap.EnsureSqliteLimit();
        NativeHeap.TrimWhenRetaining(retained);
    }

    private static List<Dictionary<string, object>> DrainExceptionTypes()
    {
        var list = new List<Dictionary<string, object>>();
        foreach (var key in ExceptionTypes.Keys.ToList())
            if (ExceptionTypes.TryRemove(key, out var n))
                list.Add(new Dictionary<string, object> { ["type"] = key, ["n"] = n });
        Interlocked.Exchange(ref exceptionKeys, 0);
        return list.OrderByDescending(x => (int)x["n"]).Take(6).ToList();
    }

    private static void OnFirstChanceException(object sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {

        Interlocked.Increment(ref exceptions);
        var name = e?.Exception?.GetType().FullName ?? "?";
        if (ExceptionTypes.ContainsKey(name) || Interlocked.Increment(ref exceptionKeys) <= MaxKeys)
            ExceptionTypes.AddOrUpdate(name, 1, (_, v) => v + 1);
    }

    private static void Enqueue(string text, Dictionary<string, object> payload)
    {
        payload["at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Pending.Enqueue((text, payload));
    }

    private static void FlushPending()
    {
        while (Pending.TryDequeue(out var line))
            App.Log.Info(line.Text, line.Payload);
    }

    private sealed class AllListenersObserver : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener listener)
        {
            try
            {
                lock (Gate)
                    ListenersSeen.Add(listener.Name);
                if (listener.Name == "Microsoft.AspNetCore")
                    listener.Subscribe(new HttpObserver(), name => name.StartsWith(HttpIn, StringComparison.Ordinal));
                else if (listener.Name == "Microsoft.EntityFrameworkCore")
                    listener.Subscribe(new SqlObserver(), name => name == SqlExecuted || name == SqlError);
            }
            catch (Exception)
            {

            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private const string HttpIn = "Microsoft.AspNetCore.Hosting.HttpRequestIn";
    private const string SqlExecuted = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private const string SqlError = "Microsoft.EntityFrameworkCore.Database.Command.CommandError";

    private static readonly ConditionalWeakTable<object, RequestScope> Requests = new ConditionalWeakTable<object, RequestScope>();

    private sealed class HttpObserver : IObserver<KeyValuePair<string, object>>
    {
        public void OnNext(KeyValuePair<string, object> e)
        {
            try
            {
                if (e.Value == null)
                    return;
                if (e.Key == HttpIn + ".Start")
                {
                    var request = Prop(e.Value, "Request");
                    var scope = new RequestScope
                    {
                        Method = Prop(request, "Method") as string ?? "",
                        Path = Prop(request, "Path")?.ToString() ?? "",
                        StartTs = Stopwatch.GetTimestamp(),
                        Parent = CurrentScope.Value,
                    };
                    Requests.AddOrUpdate(e.Value, scope);
                    CurrentScope.Value = scope;
                    Interlocked.Increment(ref inFlightRequests);
                }
                else if (e.Key == HttpIn + ".Stop")
                {
                    if (!Requests.TryGetValue(e.Value, out var scope))
                        return;
                    Requests.Remove(e.Value);
                    Interlocked.Decrement(ref inFlightRequests);
                    if (CurrentScope.Value == scope)
                        CurrentScope.Value = scope.Parent;
                    var status = Prop(Prop(e.Value, "Response"), "StatusCode") is int code ? code : 0;
                    RecordRequest(scope, status);
                }
            }
            catch (Exception)
            {
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private static void RecordRequest(RequestScope scope, int status)
    {
        var ms = (Stopwatch.GetTimestamp() - scope.StartTs) * 1000.0 / Stopwatch.Frequency;
        var sqlMs = scope.SqlTicks * 1000.0 / Stopwatch.Frequency;
        var path = NormalizePath(scope.Path);
        lock (Gate)
        {
            if (status == 101)
            {

                window.Upgraded++;
                return;
            }
            window.Requests++;
            window.RequestMs += ms;
            if (ms > window.RequestMaxMs)
            {
                window.RequestMaxMs = ms;
                window.RequestMaxPath = path;
            }
            var p = Bounded(window.Paths, scope.Method + " " + path, () => new PathStat());
            p.Count++;
            p.Ms += ms;
            p.MaxMs = Math.Max(p.MaxMs, ms);
            p.Sql += scope.SqlCount;
            p.SqlMs += sqlMs;
        }
        if (ms >= SlowRequestMs && TakeSingleLine())
            Enqueue($"Perf slow request: {scope.Method} {path} {Sec(ms)} s, status {status}, sql {scope.SqlCount} in {Sec(sqlMs)} s",
                new Dictionary<string, object>
                {
                    ["perf"] = "request",
                    ["method"] = scope.Method,
                    ["path"] = path,
                    ["ms"] = Math.Round(ms),
                    ["status"] = status,
                    ["sql"] = scope.SqlCount,
                    ["sqlMs"] = Math.Round(sqlMs),
                });
    }

    private sealed class SqlObserver : IObserver<KeyValuePair<string, object>>
    {
        public void OnNext(KeyValuePair<string, object> e)
        {
            try
            {
                if (e.Value == null)
                    return;
                var duration = Prop(e.Value, "Duration") is TimeSpan d ? d : TimeSpan.Zero;
                var command = Prop(e.Value, "Command") as System.Data.Common.DbCommand;
                var sql = command?.CommandText ?? "";
                var error = e.Key == SqlError ? Prop(e.Value, "Exception") as Exception : null;
                if (databasePath == null && command?.Connection != null)
                    databasePath = command.Connection.DataSource;
                RecordSql(sql, duration, error);
            }
            catch (Exception)
            {
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private static void RecordSql(string sql, TimeSpan duration, Exception error)
    {
        var ms = duration.TotalMilliseconds;
        var scope = CurrentScope.Value;
        if (scope != null)
        {
            Interlocked.Increment(ref scope.SqlCount);
            Interlocked.Add(ref scope.SqlTicks, (long)(duration.TotalSeconds * Stopwatch.Frequency));
        }
        var locked = error != null && (error.Message ?? "").IndexOf("database is locked", StringComparison.OrdinalIgnoreCase) >= 0;
        lock (Gate)
        {
            window.Sql++;
            window.SqlMs += ms;
            if (error != null) window.SqlErrors++;
            if (locked) window.SqlLocked++;

            var st = Bounded(window.Statements, sql.Length > 600 ? sql.Substring(0, 600) : sql, () => new SqlStat());
            st.Count++;
            st.Ms += ms;
            st.MaxMs = Math.Max(st.MaxMs, ms);
            if (error != null) st.Errors++;
        }
        if ((ms >= SlowSqlMs || error != null) && TakeSingleLine())
        {
            var where = scope is OpScope op ? op.Name : scope is RequestScope rq ? rq.Method + " " + NormalizePath(rq.Path) : "(background)";
            Enqueue($"Perf slow sql: {Sec(ms)} s in {where}{(error == null ? "" : " - " + error.GetType().Name + ": " + Shorten(error.Message, 120))}: {SqlShape(sql)}",
                new Dictionary<string, object>
                {
                    ["perf"] = "sql",
                    ["ms"] = Math.Round(ms),
                    ["where"] = where,
                    ["sql"] = SqlShape(sql),
                    ["error"] = error == null ? null : Shorten(error.Message, 200),
                    ["locked"] = locked,
                });
        }
    }

    private sealed class RuntimeListener : EventListener
    {
        private const int GcStartEventId = 1;
        private const int AllocationTickEventId = 10;

        protected override void OnEventSourceCreated(EventSource source)
        {
            try
            {
                if (source.Name == "Microsoft-Windows-DotNETRuntime")
                    EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1  );
            }
            catch (Exception)
            {
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            try
            {
                if (e.EventId == AllocationTickEventId)
                {
                    var type = Payload(e, "TypeName") as string ?? "?";
                    var amount = Payload(e, "AllocationAmount64") is ulong big ? (long)big
                        : Payload(e, "AllocationAmount") is uint small ? small : 0L;
                    var kind = Payload(e, "AllocationKind") is uint k ? k : 0u;
                    lock (Gate)
                    {
                        AddTo(window.AllocByType, type, amount);
                        if (kind == 1)
                            AddTo(window.LargeAllocByType, type, amount);
                    }
                }
                else if (e.EventId == GcStartEventId)
                {
                    var depth = Payload(e, "Depth") is uint dd ? dd : 0u;
                    var reason = Payload(e, "Reason") is uint rr ? rr : 99u;
                    var key = $"gen{depth} {GcReason(reason)}";
                    lock (Gate)
                        window.GcTriggers[key] = (window.GcTriggers.TryGetValue(key, out var n) ? n : 0) + 1;
                }
            }
            catch (Exception)
            {
            }
        }

        private static object Payload(EventWrittenEventArgs e, string name)
        {
            if (e.PayloadNames == null || e.Payload == null)
                return null;
            var i = e.PayloadNames.IndexOf(name);
            return i >= 0 && i < e.Payload.Count ? e.Payload[i] : null;
        }
    }

    internal static string GcReason(uint reason) => reason switch
    {
        0 => "alloc",
        1 => "induced",
        2 => "low memory",
        3 => "empty",
        4 => "large alloc",
        5 => "out of space (SOH)",
        6 => "out of space (LOH)",
        7 => "induced (not forced)",
        8 => "internal",
        9 => "induced (low memory)",
        10 => "induced (compacting)",
        11 => "low memory (host)",
        12 => "PM full",
        13 => "low memory (host, blocking)",
        _ => "reason " + reason,
    };

    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo> Props = new ConcurrentDictionary<(Type, string), PropertyInfo>();

    private static object Prop(object target, string name)
    {
        if (target == null)
            return null;
        var info = Props.GetOrAdd((target.GetType(), name), key => key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance));
        return info?.GetValue(target);
    }

    private static string ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static Dictionary<string, long> ParseKeyValues(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(new[] { ' ', '\t', ':' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;
            if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                map[parts[0]] = value;
        }
        return map;
    }

    internal static long? ProcStatField(string stat, int index)
    {
        if (string.IsNullOrEmpty(stat))
            return null;
        var close = stat.LastIndexOf(')');
        if (close < 0)
            return null;
        var fields = stat.Substring(close + 1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return index < fields.Length && long.TryParse(fields[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
    }

    private static double ThreadCpuMs()
    {
        var stat = ReadText("/proc/thread-self/stat");
        var user = ProcStatField(stat, 11);
        var system = ProcStatField(stat, 12);
        return user.HasValue && system.HasValue ? (user.Value + system.Value) * 10.0 : -1;
    }

    private static TimeSpan ProcessCpu()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            return p.TotalProcessorTime;
        }
        catch (Exception)
        {
            return TimeSpan.Zero;
        }
    }

    internal static double? ParsePressure(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("some", StringComparison.Ordinal))
                continue;
            foreach (var token in line.Split(' '))
                if (token.StartsWith("avg60=", StringComparison.Ordinal)
                    && double.TryParse(token.Substring(6), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    return v;
        }
        return null;
    }

    private static Cgroup ReadCgroup()
    {
        const string root = "/sys/fs/cgroup/";
        if (File.Exists(root + "cgroup.controllers"))
        {

            var g = new Cgroup
            {
                Usage = FirstLong(ReadText(root + "memory.current")),
                Limit = FirstLong(ReadText(root + "memory.max")),
                Stat = ParseKeyValues(ReadText(root + "memory.stat")),
                Events = ParseKeyValues(ReadText(root + "memory.events")),
                MemoryPressure = ParsePressure(ReadText(root + "memory.pressure")),
                IoPressure = ParsePressure(ReadText(root + "io.pressure")),
                CpuPressure = ParsePressure(ReadText(root + "cpu.pressure")),
            };
            var cpu = ParseKeyValues(ReadText(root + "cpu.stat"));
            if (cpu != null)
            {
                g.ThrottledUs = cpu.TryGetValue("throttled_usec", out var t) ? t : (long?)null;
                g.CpuUsageUs = cpu.TryGetValue("usage_usec", out var u) ? u : (long?)null;
            }
            var max = ReadText(root + "cpu.max")?.Trim().Split(' ');
            if (max != null && max.Length == 2 && double.TryParse(max[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var quota)
                && double.TryParse(max[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var period) && period > 0)
                g.CpuLimitCores = Math.Round(quota / period, 2);
            return g;
        }
        if (Directory.Exists(root + "memory"))
        {

            var g = new Cgroup
            {
                Usage = FirstLong(ReadText(root + "memory/memory.usage_in_bytes")),
                Limit = FirstLong(ReadText(root + "memory/memory.limit_in_bytes")),
                Stat = ParseKeyValues(ReadText(root + "memory/memory.stat")),
            };
            if (g.Limit.HasValue && g.Limit.Value > (1L << 50))
                g.Limit = null;
            var failcnt = FirstLong(ReadText(root + "memory/memory.failcnt"));
            if (failcnt.HasValue)
                g.Events = new Dictionary<string, long> { ["max"] = failcnt.Value };
            var cpu = ParseKeyValues(ReadText(root + "cpu/cpu.stat") ?? ReadText(root + "cpu,cpuacct/cpu.stat"));
            if (cpu != null && cpu.TryGetValue("throttled_time", out var ns))
                g.ThrottledUs = ns / 1000;
            var quota = FirstLong(ReadText(root + "cpu/cpu.cfs_quota_us"));
            var period = FirstLong(ReadText(root + "cpu/cpu.cfs_period_us"));
            if (quota.HasValue && quota.Value > 0 && period.HasValue && period.Value > 0)
                g.CpuLimitCores = Math.Round(quota.Value / (double)period.Value, 2);
            return g;
        }
        return null;
    }

    private static long? FirstLong(string text)
    {
        var token = text?.Trim().Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return token != null && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
    }

    private static long? Stat(Cgroup g, string key) => g?.Stat != null && g.Stat.TryGetValue(key, out var v) ? v : (long?)null;

    private static long? StatDelta(Cgroup g, Cgroup from, string key)
    {
        var now = Stat(g, key);
        var before = Stat(from, key);
        return now.HasValue && before.HasValue ? now - before : null;
    }

    private static long EventDelta(Cgroup g, Cgroup from, string key)
    {
        long now = 0, before = 0;
        var has = g?.Events != null && g.Events.TryGetValue(key, out now);
        if (from?.Events != null)
            from.Events.TryGetValue(key, out before);
        return has ? Math.Max(0, now - before) : 0;
    }

    private static string databasePath;

    internal sealed class DatabaseState
    {
        public string Journal;
        public long? DatabaseBytes, WalBytes;
    }

    private static DatabaseState ReadDatabaseState()
    {
        if (string.IsNullOrEmpty(databasePath))
            return null;
        var state = new DatabaseState();
        try
        {
            var main = new FileInfo(databasePath);
            var wal = new FileInfo(databasePath + "-wal");
            state.DatabaseBytes = main.Exists ? main.Length : (long?)null;
            state.WalBytes = wal.Exists ? wal.Length : 0;
            state.Journal = wal.Exists ? "wal" : "rollback";
        }
        catch (Exception)
        {

        }
        return state;
    }

    private static MethodInfo sqliteUsed, sqliteHigh;
    private static bool sqliteLookedUp;

    private static void ReadSqliteMemory(Sample s)
    {
        try
        {
            if (!sqliteLookedUp)
            {
                var raw = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "SQLitePCLRaw.core")?.GetType("SQLitePCL.raw");
                if (raw == null)
                    return;
                sqliteUsed = raw.GetMethod("sqlite3_memory_used", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                sqliteHigh = raw.GetMethod("sqlite3_memory_highwater", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
                sqliteLookedUp = true;
            }
            if (sqliteUsed?.Invoke(null, null) is long used)
                s.SqliteUsed = used;
            if (sqliteHigh?.Invoke(null, new object[] { 0 }) is long high)
                s.SqliteHigh = high;
        }
        catch (Exception)
        {
        }
    }

    private static string EnvironmentText()
    {
        var gc = GC.GetGCMemoryInfo();
        var g = ReadCgroup();
        var text = new StringBuilder();
        text.Append(Environment.ProcessorCount).Append(" cores, ")
            .Append(GCSettings.IsServerGC ? "Server GC" : "Workstation GC").Append(" (").Append(GCSettings.LatencyMode).Append(")")
            .Append(", GC limit ").Append(MbText(gc.TotalAvailableMemoryBytes)).Append(" MB");
        if (g?.Limit != null) text.Append(", container ").Append(MbText(g.Limit.Value)).Append(" MB");
        if (g?.CpuLimitCores != null) text.Append(" / ").Append(Num(g.CpuLimitCores.Value)).Append(" cores");
        text.Append(", ").Append(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)
            .Append(", ").Append(System.Runtime.InteropServices.RuntimeInformation.OSDescription);
        return text.ToString();
    }

    private static readonly string[] EnvironmentVariables =
    {
        "DOTNET_gcServer", "DOTNET_GCHeapHardLimit", "DOTNET_GCHeapHardLimitPercent", "DOTNET_GCConserveMemory",
        "DOTNET_GCHeapCount", "DOTNET_GCgen0size", "DOTNET_TieredCompilation", "MALLOC_ARENA_MAX",
        "COMPlus_gcServer", "COMPlus_GCHeapHardLimit",
    };

    private static Dictionary<string, object> EnvironmentPayload()
    {
        var payload = new Dictionary<string, object> { ["perf"] = "start" };
        try
        {
            foreach (var pair in GC.GetConfigurationVariables())
                payload["gc." + pair.Key] = pair.Value;
        }
        catch (Exception)
        {
        }
        foreach (var name in EnvironmentVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value != null)
                payload["env." + name] = value;
        }
        return payload;
    }

    internal static class NativeHeap
    {

        public static readonly bool EnableSqliteSoftHeapLimit = true;
        public static readonly bool EnableTrim = true;

        public const long SqliteSoftHeapLimitBytes = 96L * 1024 * 1024;

        public const long TrimAfterGrowthBytes = 64L * 1024 * 1024;
        public static readonly TimeSpan MinTrimInterval = TimeSpan.FromMinutes(2);

        internal sealed class Info
        {

            public long Arena, InUse, Free, FreeChunks, TopReleasable, Mmapped;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MallInfo2
        {
            public nuint Arena, Ordblks, Smblks, Hblks, Hblkhd, Usmblks, Fsmblks, Uordblks, Fordblks, Keepcost;
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mallinfo2")]
        private static extern MallInfo2 MallInfo2Native();

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "malloc_trim")]
        private static extern int MallocTrimNative(nuint pad);

        private static bool disabled = !OperatingSystem.IsLinux();
        private static int failureLogged;
        private static bool limitDone;
        private static int limitAttempts;
        private static long? retainedAfterLastTrim;
        private static long lastTrimTicks;
        private static long trims, trimmedBytes;

        private static void Disable(string what, Exception ex)
        {
            disabled = true;
            if (Interlocked.Exchange(ref failureLogged, 1) == 1)
                return;
            try { App.Log.Warning($"Perf: glibc heap measurement off ({what}): {ex.GetType().Name}: {ex.Message}"); } catch (Exception) { }
        }

        public static void EnsureSqliteLimit()
        {
            if (limitDone || !EnableSqliteSoftHeapLimit || !OperatingSystem.IsLinux())
                return;
            try
            {
                var raw = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "SQLitePCLRaw.core")?.GetType("SQLitePCL.raw");
                var setLimit = raw?.GetMethod("sqlite3_soft_heap_limit64", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(long) }, null);
                if (setLimit == null)
                {
                    GiveUpAfterTries("SQLitePCL.raw not found");
                    return;
                }
                var before = setLimit.Invoke(null, new object[] { SqliteSoftHeapLimitBytes });
                limitDone = true;
                App.Log.Info($"Perf: SQLite soft heap limit {SqliteSoftHeapLimitBytes / 1048576} MB (was {before})");
            }
            catch (Exception ex)
            {

                var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                GiveUpAfterTries($"{inner.GetType().Name}: {inner.Message}");
            }
        }

        private static void GiveUpAfterTries(string why)
        {
            if (++limitAttempts < 30)
                return;
            limitDone = true;
            try { App.Log.Warning($"Perf: SQLite soft heap limit not set after 30 tries ({why})"); } catch (Exception) { }
        }

        public static Info Read()
        {
            if (disabled)
                return null;
            try
            {
                var m = MallInfo2Native();
                return new Info
                {
                    Arena = (long)m.Arena,
                    InUse = (long)m.Uordblks,
                    Free = (long)m.Fordblks,
                    FreeChunks = (long)m.Ordblks,
                    TopReleasable = (long)m.Keepcost,
                    Mmapped = (long)m.Hblkhd,
                };
            }
            catch (Exception ex)
            {
                Disable("mallinfo2", ex);
                return null;
            }
        }

        public static long? Retained(long? anon, long gcCommitted, Info info)
            => info != null && anon.HasValue ? anon.Value - gcCommitted - info.InUse - info.Mmapped : (long?)null;

        public static void TrimWhenRetaining(long? retained)
        {
            if (!EnableTrim || disabled || !retained.HasValue)
                return;
            if (!retainedAfterLastTrim.HasValue)
            {
                retainedAfterLastTrim = retained;
                return;
            }
            var now = Stopwatch.GetTimestamp();
            if (retained.Value - retainedAfterLastTrim.Value < TrimAfterGrowthBytes
                || (lastTrimTicks != 0 && now - lastTrimTicks < MinTrimInterval.TotalSeconds * Stopwatch.Frequency))
                return;
            try
            {
                var anonBefore = AnonBytes();
                var watch = Stopwatch.StartNew();
                MallocTrimNative(0);
                watch.Stop();
                lastTrimTicks = Stopwatch.GetTimestamp();
                var anonAfter = AnonBytes();
                var after = Read();
                var retainedAfter = Retained(anonAfter, GC.GetGCMemoryInfo().TotalCommittedBytes, after) ?? retained.Value;
                retainedAfterLastTrim = retainedAfter;
                var released = anonBefore.HasValue && anonAfter.HasValue ? anonBefore.Value - anonAfter.Value : 0;
                trims++;
                trimmedBytes += Math.Max(released, 0);
                App.Log.Info($"Perf: malloc_trim returned {MbText(released)} MB in {watch.ElapsedMilliseconds} ms (retained {MbText(retained.Value)} -> {MbText(retainedAfter)} MB)",
                    new Dictionary<string, object>
                    {
                        ["perf"] = "trim",
                        ["releasedMb"] = Mb(released),
                        ["ms"] = watch.ElapsedMilliseconds,
                        ["retainedBeforeMb"] = Mb(retained.Value),
                        ["retainedAfterMb"] = Mb(retainedAfter),
                        ["freeAfterMb"] = after != null ? Mb(after.Free) : (object)null,
                        ["trims"] = trims,
                        ["trimmedMbTotal"] = Mb(trimmedBytes),
                    });
            }
            catch (Exception ex)
            {
                Disable("malloc_trim", ex);
            }
        }

        private static long? AnonBytes() => Kb(ParseKeyValues(ReadText("/proc/self/status")), "RssAnon");
    }

    private static readonly Regex GuidPattern = new Regex(@"[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}", RegexOptions.Compiled);
    private static readonly Regex NumberSegment = new Regex(@"/\d+(?=/|$)", RegexOptions.Compiled);
    private static readonly Regex TablePrefix = new Regex(@"App_[0-9a-f]{32}_(USR|SYS)_", RegexOptions.Compiled);
    private static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);

    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "/";
        var p = GuidPattern.Replace(path, "{id}");
        p = NumberSegment.Replace(p, "/{n}");
        return Shorten(p, 120);
    }

    internal static string SqlShape(string sql)
    {
        if (string.IsNullOrEmpty(sql))
            return "";
        var head = sql.Length > 2000 ? sql.Substring(0, 2000) : sql;
        head = Spaces.Replace(TablePrefix.Replace(head, ""), " ").Trim();
        return Shorten(head, 220);
    }

    private static string Shorten(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text.Substring(0, max) + "...";

    private static long? Kb(Dictionary<string, long> status, string key, bool isKb = true)
        => status != null && status.TryGetValue(key, out var v) ? (isKb ? v * 1024 : v) : (long?)null;

    private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);
    private static string MbText(long bytes) => Math.Round(bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture);
    private static string Sec(double ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
    private static string Pct(double value) => value.ToString("0", CultureInfo.InvariantCulture);
    private static string Num(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
