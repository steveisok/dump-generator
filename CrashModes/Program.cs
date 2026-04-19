using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CrashModes;

/// <summary>
/// Various crash scenarios for dump capture.
/// Each mode sets up background threads and heap state, then triggers a specific crash.
///
/// Usage: CrashModes &lt;mode&gt;
/// Set DOTNET_DbgEnableMiniDump=1 and DOTNET_DbgMiniDumpType=4 for automatic dump capture.
/// </summary>
class Program
{
    static readonly ManualResetEventSlim s_hangEvent = new(false);
    static readonly List<object> s_roots = [];
    static readonly List<Thread> s_threads = [];

    static void Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "list";

        if (mode is "list" or "help" or "-h" or "--help")
        {
            PrintUsage();
            return;
        }

        Console.WriteLine($"CrashModes PID: {Environment.ProcessId}");
        Console.WriteLine($"Mode: {mode}\n");
        Console.WriteLine("Setting up background state...");
        SetupBackground();
        Console.WriteLine("Background ready. Triggering crash...\n");

        switch (mode)
        {
            case "nullref":       CrashNullRef(); break;
            case "divzero":       CrashDivideByZero(); break;
            case "av":            CrashAccessViolation(); break;
            case "managed":       CrashManagedException(); break;
            case "aggregate":     CrashAggregate(); break;
            case "stackoverflow": CrashStackOverflow(); break;
            case "oom":           CrashOOM(); break;
            case "native":        CrashNativeException(); break;
            case "pinvoke":       CrashPInvokeBadPointer(); break;
            case "stowed":        CrashStowedException(); break;
            default:
                Console.Error.WriteLine($"Unknown mode: {mode}");
                PrintUsage();
                Environment.Exit(1);
                break;
        }
    }

    static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: CrashModes <mode>

            Crash Modes (set DOTNET_DbgEnableMiniDump=1 to auto-capture dumps):

              Hardware Exceptions:
                nullref        NullReferenceException from null dereference
                divzero        DivideByZeroException from integer division
                av             AccessViolationException from bad pointer (unsafe)

              Software Exceptions:
                managed        Unhandled exception with nested inner exceptions
                aggregate      AggregateException from failed async tasks
                stackoverflow  StackOverflowException from infinite recursion

              Memory:
                oom            OutOfMemoryException (use DOTNET_GCHeapHardLimit!)

              Native / Interop (Windows only):
                native         Native SEH exception via RaiseException
                pinvoke        Access violation from Marshal bad-pointer write
                stowed         Stowed exception via RoOriginateErrorW + COM

            Environment variables for automatic dump capture:
              DOTNET_DbgEnableMiniDump=1
              DOTNET_DbgMiniDumpType=4            (4=Full, 3=Heap, 2=Mini, 1=Triage)
              DOTNET_DbgMiniDumpName=<path>        (dump file output path)

            For OOM mode, constrain the heap to avoid consuming all system memory:
              DOTNET_GCHeapHardLimit=0xC800000     (200 MB)
            """);
    }

    // ──────────────────────────────────────────────
    //  Background Setup  (gives every dump interesting content beyond the crash itself)
    // ──────────────────────────────────────────────

    static void SetupBackground()
    {
        // Background threads with stacks
        for (int i = 0; i < 5; i++)
        {
            var t = new Thread(() => BackgroundRecurse(40))
            {
                Name = $"Background-{i}",
                IsBackground = true
            };
            t.Start();
            s_threads.Add(t);
        }

        // Heap objects
        for (int i = 0; i < 200; i++)
            s_roots.Add(new string('a', i * 5 + 1));

        s_roots.Add(new Dictionary<int, string>(
            Enumerable.Range(0, 100).Select(i => KeyValuePair.Create(i, $"v{i}"))));
        s_roots.Add(new List<byte[]>(
            Enumerable.Range(0, 50).Select(i => new byte[i * 100])));

        // Give threads time to settle
        Thread.Sleep(500);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void BackgroundRecurse(int depth)
    {
        var local = new byte[64];
        local[0] = (byte)(depth & 0xFF);
        if (depth <= 0) { s_hangEvent.Wait(); return; }
        BackgroundRecurse(depth - 1);
    }

    // ──────────────────────────────────────────────
    //  Hardware Exception Crashes
    // ──────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashNullRef()
    {
        Console.WriteLine("Triggering NullReferenceException...");
        object? obj = GetNull();
        obj!.ToString();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? GetNull() => null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashDivideByZero()
    {
        Console.WriteLine("Triggering DivideByZeroException...");
        int divisor = GetZero();
        int result = 42 / divisor;
        Console.WriteLine(result); // unreachable, prevents dead-code elimination
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int GetZero() => 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static unsafe void CrashAccessViolation()
    {
        Console.WriteLine("Triggering AccessViolationException...");
        int* ptr = (int*)0x42;
        *ptr = 0xDEAD;
    }

    // ──────────────────────────────────────────────
    //  Software Exception Crashes
    // ──────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashManagedException()
    {
        Console.WriteLine("Throwing nested managed exception chain...");
        try
        {
            try
            {
                try
                {
                    throw new FileNotFoundException("Config file not found", "app.config");
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Configuration failed", ex);
                }
            }
            catch (Exception ex)
            {
                throw new ApplicationException("Application startup error", ex);
            }
        }
        catch (Exception ex)
        {
            throw new Exception("Fatal error during initialization", ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashAggregate()
    {
        Console.WriteLine("Triggering AggregateException from parallel tasks...");
        var tasks = new Task[5];
        for (int i = 0; i < tasks.Length; i++)
        {
            int id = i;
            tasks[i] = Task.Run(() =>
            {
                Thread.Sleep(100);
                throw new InvalidOperationException($"Task {id} failed: {Guid.NewGuid()}");
            });
        }
        Task.WaitAll(tasks); // throws AggregateException
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashStackOverflow()
    {
        Console.WriteLine("Triggering StackOverflowException...");
        StackOverflowRecurse(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StackOverflowRecurse(int depth)
    {
        Span<byte> buf = stackalloc byte[256];
        buf[0] = (byte)(depth & 0xFF);
        StackOverflowRecurse(depth + 1);
    }

    // ──────────────────────────────────────────────
    //  OOM Crash
    //
    //  SAFETY: A 2 GB hard cap prevents consuming all system memory.
    //  For a fast, safe OOM, set DOTNET_GCHeapHardLimit=0xC800000 (200 MB)
    //  before running. The process will OOM within that 200 MB budget.
    // ──────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashOOM()
    {
        Console.WriteLine("Triggering OutOfMemoryException...");
        Console.WriteLine("TIP: Set DOTNET_GCHeapHardLimit=0xC800000 (200 MB) to avoid");
        Console.WriteLine("     consuming excessive system memory.\n");

        var allocations = new List<byte[]>();
        const long safetyCapBytes = 2L * 1024 * 1024 * 1024; // 2 GB hard cap
        long totalAllocated = 0;

        while (totalAllocated < safetyCapBytes)
        {
            var chunk = new byte[1024 * 1024]; // 1 MB
            chunk[0] = 0xFF;
            chunk[^1] = 0xFF;
            allocations.Add(chunk);
            totalAllocated += chunk.Length;

            if (totalAllocated % (50 * 1024 * 1024) == 0)
                Console.WriteLine($"  Allocated {totalAllocated / (1024 * 1024)} MB...");
        }

        // Safety cap reached without natural OOM
        throw new OutOfMemoryException(
            $"Safety cap of {safetyCapBytes / (1024 * 1024)} MB reached. " +
            "Set DOTNET_GCHeapHardLimit for a smaller heap.");
    }

    // ──────────────────────────────────────────────
    //  Native / Interop Crashes  (Windows only)
    // ──────────────────────────────────────────────

    [DllImport("kernel32.dll")]
    static extern void RaiseException(uint dwExceptionCode, uint dwExceptionFlags,
                                      uint nNumberOfArguments, IntPtr lpArguments);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashNativeException()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Native exception mode requires Windows. Falling back to managed throw.");
            throw new ExternalException("Simulated native exception", unchecked((int)0x80004005));
        }

        Console.WriteLine("Raising native SEH exception via kernel32!RaiseException...");
        RaiseException(0xDEADBEEF, 0, 0, IntPtr.Zero);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashPInvokeBadPointer()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("P/Invoke crash mode requires Windows.");
            throw new PlatformNotSupportedException();
        }

        Console.WriteLine("Triggering access violation via Marshal.WriteInt32 to bad address...");
        Marshal.WriteInt32(new IntPtr(0x42), 0xDEAD);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern bool RoOriginateErrorW(int error, uint cchMax,
                                         [MarshalAs(UnmanagedType.LPWStr)] string message);

    [DllImport("ole32.dll")]
    static extern int CoInitializeEx(IntPtr reserved, uint dwCoInit);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CrashStowedException()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Stowed exception mode requires Windows.");
            throw new PlatformNotSupportedException();
        }

        Console.WriteLine("Creating stowed exception via combase!RoOriginateErrorW...");
        Console.WriteLine("NOTE: For the richest stowed exception, use a failing WinRT API call");
        Console.WriteLine("      (e.g. Windows.Storage.StorageFile.GetFileFromPathAsync).\n");

        CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED

        // Originate a WinRT error — this sets IRestrictedErrorInfo on the thread
        string message = "Stowed exception test: simulated WinRT API failure";
        RoOriginateErrorW(unchecked((int)0x80004005), (uint)message.Length, message);

        // Throw a COM exception; the runtime should attach the stowed error info
        Marshal.ThrowExceptionForHR(unchecked((int)0x80004005));
    }
}
