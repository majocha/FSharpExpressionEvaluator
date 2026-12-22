# Build and test

## The private compiler

The expression compiler needs the F# compiler's internals. `eng/Build-Compiler.ps1` builds an
unmodified `dotnet/fsharp` into `artifacts/` (git ignores it):

- `artifacts/compiler/FSharp.ExpressionEvaluator.Compiler.dll`: FCS under its own name, with this
  repository's assemblies as friends (`eng/PrivateCompiler.targets`). The ExpressionCompiler
  project, its tests and the VSIX reference it.
- `artifacts/fsc/fsc.dll`: the `fsc` of the same checkout.
- `artifacts/compiler/source.txt`: the checkout and commit that the build used.

By default the script builds the commit in `eng/fsharp.commit`. `-FSharpRepo <checkout>` (or
`FSHARP_EE_FSHARP_REPO`) builds a local checkout instead. The user's normal setup builds a local
`dotnet/fsharp` checkout in Debug, because it has optimizer fixes that are not released yet.

A new `dotnet/fsharp` commit can break the build of `Evaluation.fs`, because the evaluator uses
internals. `docs/FCS-INTERNALS.md` lists them. Generate it again with
`eng/List-CompilerInternals.fsx` after you move the pin.

## Which fsc compiles what

The projects compile with the SDK's `fsc` unless you pass `DotnetFscCompilerPath`. Always pass
the private fsc to `dotnet build` and `dotnet test`, as CI does:

```powershell
dotnet build FSharp.ExpressionEvaluator.slnx -p:DotnetFscCompilerPath="$PWD\artifacts\fsc\fsc.dll"
dotnet test FSharp.ExpressionEvaluator.slnx -p:DotnetFscCompilerPath="$PWD\artifacts\fsc\fsc.dll"
```

Reasons:

- The released SDK's compiler has Debug regressions: inlining, and resumable state machines that
  are not lowered. TestDebuggee and the test fixtures must look like what the private compiler
  makes, because the evaluator must handle that output.
- `eng/Deploy-Experimental.ps1` builds with the SDK's fsc. Build first with the private fsc, then
  deploy with `-SkipBuild`.

## Test projects

| Project | Target | What it tests |
|---|---|---|
| `tests/FSharp.ExpressionEvaluator.ResultProvider.Tests` | net11.0 | Previews, type names, children and full names over live values, through `ReflectionAdapter.fs` (an `IType`/`IValue` over System.Reflection). Fast. |
| `tests/FSharp.ExpressionEvaluator.ExpressionCompiler.Tests` | net11.0 | Frame names (`MethodNameTests.fs`), the expression compiler (`EvaluationTests.fs`) and the colors of Immediate-window input (`InputColorsTests.fs`). The test assembly is its own debuggee: a test makes a session from the loaded modules, compiles a query in a frame of a fixture method, and runs it. About 35 seconds. |
| `tests/TestDebuggee` | net11.0 (x64), net48 (x86) | Not a test project. The app that the live checks debug. |
| `tests/EarlyDebuggee` | net11.0 (x64), net48 (x86) | Not a test project. A small app that stops before the runtime loads FSharp.Core. |

Fixture code for the compiler tests is in `EvalFixtures` (top of `EvaluationTests.fs`),
`Fixtures.fs`, `SweepFixtures.fs` and the startup fixtures. A test does not stop in the fixture.
It takes the fixture method by reflection (`methodOf`), and `frameOf` makes its `FrameContext`
from the method's PDB locals. Then `evaluate` compiles the text and calls the query method, with
argument values in place of the frame's values. Read a nearby test before you add one.

The compiler tests compile with `Optimize` false, so that closures and state machines look as
they do in a Debug debuggee.

## Versions

Versions are `Major.Minor.Commits`. `VersionMajorMinor` is in `Directory.Build.props`, and the
commit count comes from `Directory.Build.targets` (`-p:GitHeight=<n>` sets it).

## CI and release

- `.github/workflows/build.yml`: builds the private compiler (cached), then builds and tests with
  the private fsc. Each push to `master` uploads the VSIX to the Open VSIX Gallery.
- `.github/workflows/release.yml`: manual. It publishes the head of `master` to the Marketplace
  with Trusted Publishing and makes the GitHub release `v<version>`.

Live checks in Visual Studio: [live-debugger.md](live-debugger.md).
