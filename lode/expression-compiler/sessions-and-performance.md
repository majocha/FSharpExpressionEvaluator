# Sessions and performance

## Session lifetime

- `Debuggee.fs` keeps one `SessionItem` (a `DkmDataItem`) on each AppDomain. Its key is the MVIDs
  of the loaded modules, in order.
- The frame decoder calls `Debuggee.warmUp` at each F# frame. The first call after the modules
  change starts a new build. It copies the modules out of the debuggee while it is stopped. The
  debugger's buffers of referenced assemblies go away later. Then it builds the session and
  compiles warm-up queries in the frame, on a thread-pool thread.
- The session imports every module of the AppDomain from memory. The modules are served as files
  of the compiler's `FileSystem`, under a folder for each session. Disposing the session releases
  them.
- F# resources (signature and optimization data) are read from the loaded image with small reads
  (`PeImage.fs`). One read of the whole image fails on the gaps between sections.
- A build that failed stays on the AppDomain. Each query then chains to C# until the modules
  change. The same modules are not built again.
- A new item replaces the old one, and the old session is released.

## Assemblies that are not loaded

A session also imports the assemblies that the loaded modules reference but that are not loaded
(`ReferencedModules.fs`, no Concord types). The debugger gives their metadata only
(`DkmClrAppDomain.GetMetaDataBytesPtr`). It gives no F# resources and no file path. The session
leaves out a not-loaded F# assembly, because the compiler fails on its missing F# resources.

FSharp.Core is the exception, because no session can work without it. The runtime loads it only
when the JIT compiles a method that uses it. A break in an early callback can come before that.

- **Its F# resources** come from its file, in a directory of a loaded module. The module version ID
  of the file must equal the one in the debugger's metadata.
- **The assemblies of the types that it references** are added
  (`MetadataTypes.assembliesOfReferencedTypes`). Only a loaded `netstandard` names most of them.
  Without `System.Net.WebClient`, for example, the compiler does not open FSharp.Core's namespaces.
  Then `List.map` gives FS0039, and `int` shows as `Microsoft.FSharp.Core.int`.
- **When the file is not found** (a remote debuggee, a single-file app), `EvaluationSession.Create`
  throws `FSharpCoreNotAvailable`. An expression shows its message, and Locals chains to C#.

Do not remove the check for FSharp.Core in `Create`. Without a reference to FSharp.Core, the
compiler silently takes the copy beside itself, which is devenv's.

When the program loads FSharp.Core, the modules change, and the next F# frame starts a new build.

## Waiting

A query waits for the build with a timeout (`SessionBuild.state`): 3 s for an expression (a
DataTip blocks the editor), 10 s for the Locals query. After that, an expression shows "still
loading", and the Locals query chains to C#.

Calls to other Concord components run on a work list of our own (`WorkLists.fs`). Do not call
the debugger from other threads while Concord's thread waits: a synchronized component can then
deadlock.

## Warm-ups

- **Compiler warm-up** (`CompilerWarmUp.fs`): when a debuggee loads FSharp.Core, it compiles a
  query over devenv's own FSharp.Core, once per devenv process. The parser and the IL writer warm
  up on other threads at the same time (`warmUpParser`, `warmUpWriter`). Most of this time is the
  JIT of the private compiler. `FSHARP_EE_COMPILER_WARMUP=0` turns it off.
- **Session build**: at the first break, as above. It does not wait for the compiler warm-up.

## Targets and measured times

| What | Target | Measured |
|---|---|---|
| First session ready after the first break | about 2 s | 3.1–3.6 s (JIT of the private compiler) |
| Warm DataTip | under 100 ms | about 10 ms |
| Warm Locals query, 44 variables | about 50 ms | about 55 ms |

`Phases.fs` logs the time of each phase of a build and of a query. Read the log before and after
a performance change, and give the numbers in the commit message. The test
`timings of the session and of queries` gives the same numbers without VS.

## Tried and rejected

- Parallel reads of the modules: about 95% of the read is the debugger's `GetMetaDataBytesPtr` on
  Concord's thread. Calls from other threads can deadlock.
- JIT of all compiler methods ahead of time with `PrepareMethod`: the reflection took 10–12 s, and
  the warm-up became slower.
- A warm-up at VS start: each VS start would pay about 3.5 s of CPU and 170 MB, also without F#
  debugging.
