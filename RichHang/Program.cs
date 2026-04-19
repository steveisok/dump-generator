using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml;
using System.Xml.Linq;

namespace RichHang;

/// <summary>
/// Comprehensive "kitchen sink" hang app that exercises the maximum cDAC surface area.
/// Run it, then capture a dump while it's hanging:
///   dotnet-dump collect -p {PID}
/// </summary>
class Program
{
    static readonly ManualResetEventSlim s_hangEvent = new(false);
    static readonly List<object> s_roots = [];
    static readonly List<Thread> s_threads = [];
    static readonly object s_lockA = new();
    static readonly object s_lockB = new();

    static void Main()
    {
        Console.WriteLine($"RichHang PID: {Environment.ProcessId}");
        Console.WriteLine("Setting up dump scenarios...\n");

        Run("Loading modules", ForceLoadModules);
        Run("Creating collectible assemblies", SetupCollectibleAssemblies);
        Run("Populating GC heap", PopulateHeap);
        Run("Setting up sync blocks", SetupSyncBlocks);
        Run("Starting deep sync stack threads (10x ~150 frames)", () => StartDeepSyncStackThreads(10, 150));
        Run("Starting deep async stack threads (8x ~80 frames)", () => StartDeepAsyncStackThreads(8, 80));
        Run("Starting deadlock threads", StartDeadlockThreads);

        if (OperatingSystem.IsWindows())
        {
            Run("Starting P/Invoke threads", StartPInvokeThreads);
            Run("Setting up COM interop", SetupComInterop);
        }

        Run("Starting thread pool starvation", StartThreadPoolStarvation);

        // Give threads time to reach their wait points
        Thread.Sleep(2000);

        Console.WriteLine($"\nSetup complete.");
        Console.WriteLine($"  Threads:  {s_threads.Count} explicit + ThreadPool workers");
        Console.WriteLine($"  Rooted:   {s_roots.Count} objects");
        Console.WriteLine($"\nCapture a dump now:");
        Console.WriteLine($"  dotnet-dump collect -p {Environment.ProcessId}");
        Console.WriteLine($"  procdump -ma {Environment.ProcessId}");
        Console.WriteLine("\nPress Ctrl+C to exit.");

        s_hangEvent.Wait();
    }

    static void Run(string label, Action action)
    {
        Console.Write($"  {label}... ");
        try { action(); Console.WriteLine("done"); }
        catch (Exception ex) { Console.WriteLine($"WARNING: {ex.Message}"); }
    }

    // ──────────────────────────────────────────────
    //  Module Loading  (exercises ILoader, IEcmaMetadata)
    // ──────────────────────────────────────────────

    static void ForceLoadModules()
    {
        // Each line forces a different framework assembly to load
        s_roots.Add(JsonSerializer.Serialize(1));                               // System.Text.Json
        s_roots.Add(XDocument.Parse("<r/>"));                                   // System.Xml.Linq
        s_roots.Add(new HttpClient());                                          // System.Net.Http
        s_roots.Add(new Socket(AddressFamily.InterNetwork,
                               SocketType.Stream, ProtocolType.Tcp));           // System.Net.Sockets
        s_roots.Add(new Regex(@"\d+"));                                         // System.Text.RegularExpressions
        s_roots.Add(SHA256.Create());                                           // System.Security.Cryptography
        s_roots.Add(Channel.CreateUnbounded<int>());                            // System.Threading.Channels
        s_roots.Add(new XmlDocument());                                         // System.Xml.ReaderWriter
        s_roots.Add(ImmutableArray.Create(1, 2, 3));                            // System.Collections.Immutable
        s_roots.Add(new BigInteger(long.MaxValue));                             // System.Runtime.Numerics
        s_roots.Add(new ConcurrentBag<int>());                                  // System.Collections.Concurrent
        s_roots.Add(new CultureInfo("en-US"));                                  // System.Globalization
        s_roots.Add(Process.GetCurrentProcess());                               // System.Diagnostics.Process
        s_roots.Add(new Uri("http://localhost"));                               // System.Private.Uri
        s_roots.Add(IPAddress.Loopback);                                        // System.Net.Primitives
        s_roots.Add(Dns.GetHostName());                                         // System.Net.NameResolution
        s_roots.Add(Encoding.UTF8.GetBytes("hello"));                           // System.Text.Encoding.Extensions
        s_roots.Add(new Stopwatch());                                           // System.Runtime.Extensions
        s_roots.Add(AssemblyBuilder.DefineDynamicAssembly(                      // System.Reflection.Emit
                        new AssemblyName("Temp"), AssemblyBuilderAccess.Run));
        s_roots.Add(new SortedDictionary<int, string>());                       // System.Collections
        s_roots.Add(new TaskCompletionSource<int>());                           // System.Threading.Tasks
        s_roots.Add(new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite));
        s_roots.Add(GCHandle.Alloc(new object()));                              // System.Runtime.InteropServices
    }

    // ──────────────────────────────────────────────
    //  Collectible Assemblies  (exercises ILoader collectible path, IRuntimeTypeSystem generics)
    // ──────────────────────────────────────────────

    static void SetupCollectibleAssemblies()
    {
        // Dynamic collectible assemblies with generic types
        for (int i = 0; i < 5; i++)
        {
            var ab = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName($"Collectible_{i}"),
                AssemblyBuilderAccess.RunAndCollect);
            var mb = ab.DefineDynamicModule($"Collectible_{i}");

            // Generic type: GenType_N<T, U>
            var tb = mb.DefineType($"GenType_{i}", TypeAttributes.Public);
            var gp = tb.DefineGenericParameters("T", "U");
            tb.DefineField("Value", gp[0], FieldAttributes.Public);
            tb.DefineField("Key", gp[1], FieldAttributes.Public);
            var type = tb.CreateType()!;

            // Various closed generic instantiations
            s_roots.Add(Activator.CreateInstance(type.MakeGenericType(typeof(int), typeof(string)))!);
            s_roots.Add(Activator.CreateInstance(type.MakeGenericType(typeof(double), typeof(List<int>)))!);
            s_roots.Add(Activator.CreateInstance(type.MakeGenericType(typeof(object), typeof(Dictionary<string, int>)))!);

            // Plain type in same collectible assembly
            var tb2 = mb.DefineType($"PlainType_{i}", TypeAttributes.Public);
            tb2.DefineField("Name", typeof(string), FieldAttributes.Public);
            tb2.DefineField("Id", typeof(int), FieldAttributes.Public);
            s_roots.Add(Activator.CreateInstance(tb2.CreateType()!)!);

            // Root even-indexed assemblies; odd ones can be collected
            if (i % 2 == 0) s_roots.Add(ab);
        }

        // Custom collectible AssemblyLoadContexts (exercises ILoader ALC enumeration)
        for (int i = 0; i < 3; i++)
        {
            var alc = new AssemblyLoadContext($"CustomALC_{i}", isCollectible: true);
            if (i < 2) s_roots.Add(alc);
        }
    }

    // ──────────────────────────────────────────────
    //  GC Heap Population  (exercises IGC, IObject, IRuntimeTypeSystem)
    // ──────────────────────────────────────────────

    static void PopulateHeap()
    {
        // Strings of various sizes
        for (int i = 1; i <= 50; i++)
            s_roots.Add(new string((char)('A' + i % 26), i * 20));

        // Arrays: single-dim, multi-dim, jagged, LOH
        s_roots.Add(new int[1000]);
        s_roots.Add(new string[500]);
        s_roots.Add(new object[200]);
        s_roots.Add(new int[10, 20]);
        s_roots.Add(new int[3, 4, 5]);
        s_roots.Add(new byte[100_000]);   // LOH (>85000 bytes)
        s_roots.Add(new int[][] { [1, 2], [3, 4, 5] });

        // Generic collections with data
        var dict = new Dictionary<string, List<int>>();
        for (int i = 0; i < 100; i++)
            dict[$"key-{i}"] = Enumerable.Range(0, 10).ToList();
        s_roots.Add(dict);

        var set = new HashSet<(int Id, string Name, double Score)>();
        for (int i = 0; i < 100; i++)
            set.Add((i, $"item-{i}", i * 1.5));
        s_roots.Add(set);

        // Immutable collections
        s_roots.Add(ImmutableArray.Create(Enumerable.Range(0, 100).ToArray()));
        s_roots.Add(ImmutableDictionary<string, int>.Empty.AddRange(
            Enumerable.Range(0, 50).Select(i => KeyValuePair.Create($"k{i}", i))));

        // Concurrent collections
        var cd = new ConcurrentDictionary<int, string>();
        for (int i = 0; i < 50; i++) cd[i] = $"val-{i}";
        s_roots.Add(cd);

        // Channel with buffered items
        var ch = Channel.CreateUnbounded<string>();
        for (int i = 0; i < 20; i++) ch.Writer.TryWrite($"msg-{i}");
        s_roots.Add(ch);

        // Type hierarchy instances (exercises IRuntimeTypeSystem: inheritance, generics, structs)
        s_roots.Add(new DerivedClassA { BaseField = "base-a", IntField = 42 });
        s_roots.Add(new DerivedClassB<string> { BaseField = "base-b", TypedField = "hello" });
        s_roots.Add(new DerivedClassB<int> { BaseField = "base-b-int", TypedField = 99 });
        s_roots.Add(new DerivedClassB<List<string>> { BaseField = "base-b-list", TypedField = ["x", "y"] });
        s_roots.Add(new StructWrapper<Guid> { Value = Guid.NewGuid() });

        // WeakReference (exercises IGC handle types)
        var weakTarget = new object();
        s_roots.Add(new WeakReference(weakTarget));
        s_roots.Add(new WeakReference<string>("weak-string"));
        s_roots.Add(weakTarget);

        // ConditionalWeakTable (exercises IConditionalWeakTable)
        var cwt = new ConditionalWeakTable<object, string>();
        var cwtKey = new object();
        cwt.Add(cwtKey, "cwt-value");
        s_roots.Add(cwt);
        s_roots.Add(cwtKey);

        // Pinned object (exercises IGC pinned handle)
        var pinned = new byte[1024];
        s_roots.Add(GCHandle.Alloc(pinned, GCHandleType.Pinned));
        s_roots.Add(pinned);

        // Exception objects on heap (exercises IException)
        try { throw new InvalidOperationException("heap-exception", new ArgumentException("inner-arg")); }
        catch (Exception ex) { s_roots.Add(ex); }

        // Delegates
        Func<int, string> func = x => $"result-{x}";
        Action<string> action = _ => { };
        s_roots.Add(func);
        s_roots.Add(action);

        // Nullable wrapper
        s_roots.Add(new NullableHolder { NullableInt = 42, NullableDouble = null });
    }

    // ──────────────────────────────────────────────
    //  SyncBlock Setup  (exercises ISyncBlock)
    // ──────────────────────────────────────────────

    static void SetupSyncBlocks()
    {
        // Locked objects (sync block with thin lock or inflated)
        for (int i = 0; i < 10; i++)
        {
            var obj = new object();
            Monitor.Enter(obj); // Intentionally never released
            s_roots.Add(obj);
        }

        // Recursive lock (inflated sync block with recursion count)
        var recursive = new object();
        Monitor.Enter(recursive);
        Monitor.Enter(recursive);
        s_roots.Add(recursive);

        // Objects with hash codes (forces sync block allocation for hash storage)
        for (int i = 0; i < 10; i++)
        {
            var obj = new object();
            _ = RuntimeHelpers.GetHashCode(obj);
            s_roots.Add(obj);
        }
    }

    // ──────────────────────────────────────────────
    //  Deep Sync Stacks  (exercises IThread, IStackWalk, IExecutionManager, IRuntimeTypeSystem)
    //
    //  10 distinct methods cycle to create variety in frame names, parameter types,
    //  and local variable types. Each method is NoInlining to preserve frames.
    // ──────────────────────────────────────────────

    static void StartDeepSyncStackThreads(int count, int depth)
    {
        for (int i = 0; i < count; i++)
        {
            int d = depth + i * 5;
            var t = new Thread(() => Sync_HandleRequest(d, new object()))
            {
                Name = $"DeepSync-{i}",
                IsBackground = true
            };
            t.Start();
            s_threads.Add(t);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_HandleRequest(int depth, object state)
    {
        var headers = new Dictionary<string, string> { ["X-Depth"] = depth.ToString() };
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_Authenticate(depth - 1, headers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_Authenticate<T>(int depth, T credential)
    {
        var token = new byte[32];
        Random.Shared.NextBytes(token);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_ValidateInput(depth - 1, Convert.ToBase64String(token));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_ValidateInput(int depth, string data)
    {
        var pattern = new Regex(@"^[A-Za-z0-9+/=]+$");
        _ = pattern.IsMatch(data);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_QueryData(depth - 1, new Dictionary<string, object> { ["input"] = data });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_QueryData(int depth, Dictionary<string, object> parameters)
    {
        var results = new List<(int id, string name)> { (1, "row1"), (2, "row2") };
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_Transform<(int, string)>(depth - 1, results);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_Transform<TIn>(int depth, List<TIn> input)
    {
        var output = new TIn[input.Count];
        input.CopyTo(output);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_Serialize(depth - 1, new byte[64]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_Serialize(int depth, byte[] buffer)
    {
        using var ms = new MemoryStream(buffer);
        var writer = new BinaryWriter(ms);
        writer.Write(depth);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_Route(depth - 1, ($"/api/depth/{depth}", 200));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_Route(int depth, (string path, int code) route)
    {
        var segments = route.path.Split('/');
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_ExecuteLogic(depth - 1, x => x > 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_ExecuteLogic(int depth, Func<int, bool> predicate)
    {
        _ = predicate(depth);
        var sb = new StringBuilder();
        sb.Append(depth);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_CheckPermission(depth - 1, ["admin", "user"]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_CheckPermission(int depth, HashSet<string> roles)
    {
        _ = roles.Contains("admin");
        var sorted = new SortedSet<string>(roles);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_BuildResponse(depth - 1, new StringBuilder("OK"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sync_BuildResponse(int depth, StringBuilder builder)
    {
        builder.AppendLine($"depth={depth}");
        _ = JsonSerializer.Serialize(new { depth, status = "ok" });
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        Sync_HandleRequest(depth - 1, builder); // cycle back
    }

    // ──────────────────────────────────────────────
    //  Deep Async Stacks  (exercises IStackWalk mixed frames, IRuntimeTypeSystem state machines)
    //
    //  Sync-over-async: the thread is blocked, so you get both real thread stack
    //  frames AND async state machine objects on the GC heap.
    // ──────────────────────────────────────────────

    static void StartDeepAsyncStackThreads(int count, int depth)
    {
        for (int i = 0; i < count; i++)
        {
            int d = depth + i * 3;
            int id = i;
            var t = new Thread(() =>
            {
                // Sync-over-async blocks the thread while creating async state machines
                Async_FetchResource(d, $"https://example.com/api/{id}")
                    .GetAwaiter().GetResult();
            })
            {
                Name = $"DeepAsync-{i}",
                IsBackground = true
            };
            t.Start();
            s_threads.Add(t);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_FetchResource(int depth, string uri)
    {
        var buffer = new byte[32];
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_ParseResponse(depth - 1, buffer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_ParseResponse(int depth, byte[] data)
    {
        using var ms = new MemoryStream(data);
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_ValidateSchema(depth - 1, ms.Length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_ValidateSchema<T>(int depth, T schema)
    {
        var errors = new List<string>();
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_TransformPayload(depth - 1, new MemoryStream());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_TransformPayload(int depth, MemoryStream stream)
    {
        var transformed = new byte[stream.Length + 1];
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_CacheResult(depth - 1, new Dictionary<int, string>());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_CacheResult(int depth, Dictionary<int, string> cache)
    {
        cache[depth] = $"cached-{depth}";
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_NotifySubscribers(depth - 1, []);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_NotifySubscribers(int depth, List<Action> subscribers)
    {
        _ = subscribers.Count;
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_ProcessEvent(depth - 1, ("tick", depth));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_ProcessEvent(int depth, (string name, int id) evt)
    {
        _ = $"{evt.name}:{evt.id}";
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_AggregateResults(depth - 1, new int[] { depth });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Async_AggregateResults<T>(int depth, T[] results)
    {
        _ = results.Length;
        if (depth <= 0) { await Task.Delay(Timeout.Infinite); return; }
        await Async_FetchResource(depth - 1, $"aggregate/{results.Length}"); // cycle back
    }

    // ──────────────────────────────────────────────
    //  Deadlock  (exercises ISyncBlock lock info, IThread wait chain)
    // ──────────────────────────────────────────────

    static void StartDeadlockThreads()
    {
        var ready1 = new ManualResetEventSlim(false);
        var ready2 = new ManualResetEventSlim(false);

        var t1 = new Thread(() =>
        {
            lock (s_lockA)
            {
                ready1.Set();
                ready2.Wait();
                Thread.Sleep(50);
                lock (s_lockB) { }
            }
        }) { Name = "Deadlock-AB", IsBackground = true };

        var t2 = new Thread(() =>
        {
            lock (s_lockB)
            {
                ready2.Set();
                ready1.Wait();
                Thread.Sleep(50);
                lock (s_lockA) { }
            }
        }) { Name = "Deadlock-BA", IsBackground = true };

        t1.Start();
        t2.Start();
        s_threads.Add(t1);
        s_threads.Add(t2);
    }

    // ──────────────────────────────────────────────
    //  P/Invoke Threads  (exercises IStackWalk mixed native/managed frames)
    // ──────────────────────────────────────────────

    [DllImport("kernel32.dll")]
    static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset,
                                      bool bInitialState, IntPtr lpName);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    static void StartPInvokeThreads()
    {
        var neverSignaled = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);

        for (int i = 0; i < 4; i++)
        {
            var t = new Thread(() =>
            {
                WaitForSingleObject(neverSignaled, 0xFFFFFFFF); // INFINITE
            })
            {
                Name = $"PInvoke-{i}",
                IsBackground = true
            };
            t.Start();
            s_threads.Add(t);
        }
    }

    // ──────────────────────────────────────────────
    //  COM Interop  (exercises IBuiltInCOM: RCW, CCW, COM interface pointers)
    // ──────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    static void SetupComInterop()
    {
        try
        {
            var fsoType = Type.GetTypeFromProgID("Scripting.FileSystemObject");
            if (fsoType != null)
                s_roots.Add(Activator.CreateInstance(fsoType)!);

            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType != null)
                s_roots.Add(Activator.CreateInstance(shellType)!);
        }
        catch (Exception ex)
        {
            Console.Write($"(COM note: {ex.Message}) ");
        }
    }

    // ──────────────────────────────────────────────
    //  Thread Pool Starvation  (exercises IThread TP enumeration)
    // ──────────────────────────────────────────────

    static void StartThreadPoolStarvation()
    {
        int count = Math.Max(4, Environment.ProcessorCount);
        for (int i = 0; i < count; i++)
            ThreadPool.QueueUserWorkItem(_ => s_hangEvent.Wait());
    }

    // ──────────────────────────────────────────────
    //  Helper Types  (exercises IRuntimeTypeSystem: inheritance, generics, structs)
    // ──────────────────────────────────────────────

    class BaseClass { public string? BaseField; }
    class DerivedClassA : BaseClass { public int IntField; }
    class DerivedClassB<T> : BaseClass { public T? TypedField; }
    struct StructWrapper<T> { public T Value; }
    class NullableHolder { public int? NullableInt; public double? NullableDouble; }
}
