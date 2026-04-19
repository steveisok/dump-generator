# Dump Scenario Apps for SOS / cDAC Testing

Apps designed to create rich dumps that exercise the maximum surface area of
the [cDAC](https://github.com/dotnet/runtime/tree/main/src/native/managed/cdac)
(Contract Data Access Component) contracts.

These apps work with **any .NET 11 runtime** — the cDAC ships as part of the
runtime, so the latest preview SDK is a great starting point.  You can
optionally point at a locally-built runtime for private cDAC changes.

## Quick Start

```powershell
# Build everything
dotnet build .\DumpApps.slnx

# Capture all dumps (uses whatever 'dotnet' is on PATH)
.\CaptureAll.ps1

# Or point at a specific dotnet / corerun
.\CaptureAll.ps1 -DotnetHost "C:\path\to\dotnet.exe"
```

## Apps

### RichHang (Hang Dump)

A comprehensive "kitchen sink" app that sets up rich runtime state then hangs.
Capture a dump while it's running.

| Scenario | cDAC Contracts Exercised |
|----------|--------------------------|
| 20+ framework assemblies loaded | ILoader, IEcmaMetadata |
| 10 threads with ~150-frame deep sync stacks | IThread, IStackWalk, IExecutionManager |
| 8 threads with ~80-frame deep async stacks | IStackWalk, IRuntimeTypeSystem (state machines) |
| Deadlock (ABBA with Monitor) | ISyncBlock, IThread |
| 5 collectible dynamic assemblies with generics | ILoader, IRuntimeTypeSystem |
| COM objects (FileSystemObject, Shell.Application) | IBuiltInCOM, IObject |
| P/Invoke threads blocked in native code | IStackWalk (mixed frames) |
| Rich GC heap (arrays, generics, LOH, pinned) | IGC, IObject |
| Locked objects and hash-code sync blocks | ISyncBlock |
| Thread pool starvation | IThread |
| WeakReference / ConditionalWeakTable | IGC handles, IConditionalWeakTable |

```powershell
# Run manually
dotnet run --project RichHang

# In another terminal
dotnet-dump collect -p <PID>
```

### CrashModes (Crash Dumps)

A single app with selectable crash modes.  Each mode sets up background threads
and heap objects before triggering the crash.

| Mode | Exception Type | Notes |
|------|---------------|-------|
| `nullref` | NullReferenceException | Hardware exception |
| `divzero` | DivideByZeroException | Hardware exception |
| `av` | AccessViolationException | Unsafe pointer deref |
| `managed` | Nested exceptions | 4-level inner exception chain |
| `aggregate` | AggregateException | 5 failed async tasks |
| `stackoverflow` | StackOverflowException | Deep recursion with stackalloc |
| `oom` | OutOfMemoryException | **Use DOTNET_GCHeapHardLimit!** |
| `native` | Native SEH exception | Windows: `RaiseException(0xDEADBEEF)` |
| `pinvoke` | AV from Marshal call | Windows: bad pointer write |
| `stowed` | Stowed exception | Windows: `RoOriginateErrorW` + COM |

```powershell
# Set up auto dump capture
$env:DOTNET_DbgEnableMiniDump = "1"
$env:DOTNET_DbgMiniDumpType   = "4"
$env:DOTNET_DbgMiniDumpName   = ".\crash.dmp"

# For OOM — constrain heap to avoid eating all system memory
$env:DOTNET_GCHeapHardLimit = "0xC800000"   # 200 MB

dotnet run --project CrashModes -- nullref
```

## Choosing a Runtime

The simplest setup is the .NET 11 preview SDK already on your PATH:

```powershell
.\CaptureAll.ps1                       # uses 'dotnet' from PATH
```

To test a locally-built runtime (e.g. with private cDAC changes):

```powershell
# testhost dotnet
.\CaptureAll.ps1 `
    -DotnetHost "D:\runtime\artifacts\bin\testhost\net11.0-windows-Debug-x64\dotnet.exe" `
    -EnableCdac

# corerun with CORE_ROOT
$env:CORE_ROOT = "D:\runtime\artifacts\tests\coreclr\windows.x64.Debug\Tests\Core_Root"
.\CaptureAll.ps1 -DotnetHost "$env:CORE_ROOT\corerun.exe"
```

The `-EnableCdac` switch sets `DOTNET_ENABLE_CDAC=1`, which forces the runtime
to route SOS queries through the managed cDAC instead of the legacy native DAC.

## OOM Safety

The `oom` mode has a **2 GB safety cap** built in.  For a realistic OOM dump
without risk to the machine, constrain the GC heap:

```powershell
$env:DOTNET_GCHeapHardLimit = "0xC800000"   # 200 MB — OOM happens quickly & safely
dotnet run --project CrashModes -- oom
```

The `CaptureAll.ps1` script sets this automatically for the `oom` mode.

## Analyzing Dumps with SOS

```
# Load dump
dotnet-dump analyze .\captured-dumps\RichHang.dmp
# -or-
windbgx -z .\captured-dumps\RichHang.dmp

# Key SOS commands for cDAC validation
!clrthreads          # Thread enumeration          (IThread)
!dumpstack           # Stack walking               (IStackWalk, IExecutionManager)
!dso                 # Stack objects                (IObject, IRuntimeTypeSystem)
!dumpheap -stat      # Heap statistics              (IGC, IObject)
!dumpmodule          # Module info                  (ILoader, IEcmaMetadata)
!syncblk             # Sync blocks                  (ISyncBlock)
!pe                  # Print exception              (IException)
!dumpasync           # Async state machines         (IRuntimeTypeSystem)
!gcroot <addr>       # GC roots                     (IGC)
!dumpmt <addr>       # Method table                 (IRuntimeTypeSystem)
!dumpmd <addr>       # Method descriptor            (IRuntimeTypeSystem, ICodeVersions)
!clrstack -all       # All managed stacks           (IStackWalk)
```
