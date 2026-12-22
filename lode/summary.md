# Summary

An F# expression evaluator (EE) for the Visual Studio 2026 managed debugger, written only in F#
and shipped as one VSIX. In F# frames it shows values, types and call stack names as F# writes
them. It also compiles F# expressions in Watch, Immediate, DataTips, breakpoint conditions and
tracepoints, and it makes the Locals window. It registers only for frames whose PDB says F#. Each
call that it cannot do goes to the next implementer, which is the C# evaluator.

There are three components (see [lode-map.md](lode-map.md)):

| Component | Assembly | Runs in | Uses the F# compiler |
|---|---|---|---|
| Result provider: values, type names, children, full names | `ResultProvider` (`netstandard2.0`) | devenv, and msvsmon for x86 and remote targets | no |
| Frame and instruction decoder: call stack names | `ExpressionCompiler` (`net48`) | devenv | only for F# signature types, when a session exists |
| Expression compiler: expressions, assignments, Locals query | `ExpressionCompiler` (`net48`) | devenv | yes |

The VSIX assembly also colors F# input in the Immediate window
([immediate-window/summary.md](immediate-window/summary.md)). It is an editor (MEF) component and
does not use Concord.

The expression compiler uses a private build of an unmodified `dotnet/fsharp` compiler
(`FSharp.ExpressionEvaluator.Compiler.dll`) through its internals. It builds the typed tree of a
query method over the frame, and the debugger runs that method in its IL interpreter.

Status: milestones M0–M3 and M5 are complete. M4 (Concord integration) is complete except for
the performance targets. M6 (PDB improvements in `dotnet/fsharp`) has not started. See
[plans/open-work.md](plans/open-work.md).
