# Live checks in Visual Studio

Unit tests do not cover Concord itself: dispatch, work lists, msvsmon, the IL interpreter and the
windows. The scripts in `eng/` drive the Exp instance of VS 2026 through DTE. Run them with
Windows PowerShell 5.1 (`powershell -File`), not with `pwsh`.

## Procedure

1. Build the solution with the private fsc (see [summary.md](summary.md)). This also builds
   the debuggees and the VSIX.
2. Close the Exp instance if it is open.
3. Deploy: `powershell -File eng\Deploy-Experimental.ps1 -SkipBuild`.
4. Check: `powershell -File eng\Test-Debugger.ps1 -Target net11.0`. Do it again with
   `-Target net48`, which runs the RP in msvsmon (x86).

`Test-Debugger.ps1` runs `Probe-Debugger.ps1` several times with expected values and exits with 1
when a check fails. It takes several minutes. Run it in the background. It opens a VS window, so
tell the user before you start it.

`Probe-Debugger.ps1` attaches to TestDebuggee and prints the call stack, Locals and watch values at
each break. Its `-Expect…`, `-Immediate`, `-Assign…`, `-Condition` and `-Tracepoint` options
add checks. The README has the table of options. TestDebuggee has three sets of breaks: the
default set (breaks 1–7), `--frames` (F breaks: lambdas, an inner function, `async`, `seq`) and
`--shapes` (X breaks: frame shapes such as byrefs and `seq` loops). `Test-Debugger.ps1` runs each.

`-App EarlyDebuggee` attaches to `tests/EarlyDebuggee` instead. Its break 1 comes before the runtime
loads FSharp.Core. Code that runs before that break must not use FSharp.Core, not even in the same
method, because the JIT loads it for the whole method.

To add a live check, add the expectation to the matching run in `Test-Debugger.ps1`. If the check
needs a new stop, add a break to `tests/TestDebuggee/Program.fs`.

## Logs

Each component writes to `%FSHARP_EE_LOG%`, or else to
`%LOCALAPPDATA%\FSharpExpressionEvaluator\ee.log`. `Probe-Debugger.ps1` sets it to
`artifacts\logs\ee.log`. Read the log first when a live check fails.

| Variable | Effect |
|---|---|
| `FSHARP_EE_LOG_VERBOSE=1` | Adds frame names, expression texts and module resources. These lines can contain user data. |
| `FSHARP_EE_LOG_FULL_NAMES=1` | Adds the full name of each row that the RP lists. `-ExpectFullName` reads them. |
| `FSHARP_EE_TRACE=1` | Adds the start and end of each asynchronous Concord call. |
| `FSHARP_EE_CSHARP=1` | Turns the F# EE off. |
| `FSHARP_EE_COMPILER_WARMUP=0` | Turns the compiler warm-up off, to measure without it. |

By default the log has errors, component load lines and phase times (`Phases.fs`).

## Traps

- `DialogWatchdog.ps1` closes the modal func-eval "unsafe abort" dialog, which blocks DTE.
- The on/off option is mirrored to the marker file
  `%LOCALAPPDATA%\FSharpExpressionEvaluator\disabled`. The Exp instance and the main instance
  share it. If F# display is missing, look for that file.
- `eng\Install-Vsix.ps1` installs into the normal VS instance. Use it only when the user asks.
