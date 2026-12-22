/// Compiles F# expressions in the context of a stopped stack frame, for the Visual Studio
/// debugger's F# expression evaluator. The result is a small assembly with one static method
/// whose parameters mirror the frame, which the debugger executes against the frame's values.
module internal FSharp.ExpressionEvaluator.Evaluation

/// The contents of a module loaded in the debuggee.
[<RequireQualifiedAccess>]
type DebuggeeImage =
    /// A complete PE image (file layout). Needed for the frame's own module, whose method bodies
    /// supply the frame's local signature.
    | PE of image: byte[]

    /// The module's metadata blob (as the debugger exposes it) and some of its embedded managed
    /// resources, each with its offset in the resources directory. F# signature and optimization
    /// data are such resources; other resources and method bodies are not needed for references.
    | Metadata of metadata: byte[] * resources: (int * byte[]) list

/// A module loaded in the debuggee.
type DebuggeeModule =
    {
        /// The module's path in the debuggee, used to identify it; it need not exist on this machine.
        FileName: string

        Image: DebuggeeImage

        /// The session can do without the module: an assembly that loaded ones reference but that
        /// is not loaded itself. The session leaves it out when the compiler can't import it.
        IsOptional: bool
    }

/// Why a metadata blob is not an assembly's metadata that can be read, or None when it is. An
/// empty blob is not.
val assemblyMetadataError: metadata: byte[] -> string option

/// A local variable of the frame that is in scope at the stop location (from the PDB).
type FrameLocal =
    {
        Name: string

        /// Index of the local in the frame method's local signature.
        Slot: int

        /// IL offset where the local's scope starts. In a state machine it orders the local among
        /// the hoisted variables of the same name: the one that starts later shadows the other.
        Start: int
    }

/// What a debugger alias stands for (Concord's DkmClrAliasKind).
[<RequireQualifiedAccess>]
type AliasKind =
    /// `$exception`: the exception being thrown.
    | Exception

    /// `$stowedexception`: a WinRT stowed exception.
    | StowedException

    /// `$ReturnValue`, `$ReturnValue1`, ...: the value returned by a method just stepped over.
    | ReturnValue

    /// `$1`, `$2`, ...: an object id the user made.
    | ObjectId

    /// A variable the user declared in the Immediate window.
    | Variable

/// A pseudo-variable the debugger provides, read through its intrinsic methods.
type Alias =
    {
        /// The name the expression uses, e.g. `$exception` or `$1`.
        Name: string

        Kind: AliasKind

        /// The value's runtime type, as a CLR type name (assembly-qualified or not, with generic
        /// arguments in `[[...]]`). A type the session can't find reads as `obj`.
        TypeName: string

        /// An Immediate-window variable declared `let mutable`: expressions can assign to it with
        /// `<-`. Edits of its row (an assignment) can change any variable, as they can frame values.
        IsMutable: bool
    }

/// The stopped frame an expression is evaluated in.
type FrameContext =
    {
        /// Simple name of the assembly that contains the frame's method.
        AssemblyName: string

        /// Metadata token of the frame's method.
        MethodToken: int

        /// Token of the frame method's local signature (StandAloneSig), as the debugger reports it,
        /// or 0 to take it from the method body (which needs a PE image of the frame's module).
        LocalSignatureToken: int

        /// Namespaces and modules opened at the frame's location (from the PDB import scope).
        Opens: string list

        /// Locals in scope at the frame's location, innermost last (later names shadow earlier ones).
        Locals: FrameLocal list

        /// The frame's IL offset in its method.
        ILOffset: int

        /// The IL of the frame's method (the code alone, without header), or empty when it couldn't
        /// be read. In a state machine's `MoveNext` it tells which hoisted variables are in scope at
        /// `ILOffset`: the compiler stores each one where it is bound and clears it where its scope
        /// ends. Without it, all of them are in scope.
        MethodIL: byte[]

        /// The debugger's pseudo-variables.
        Aliases: Alias list

        /// Display name of the assembly defining `Microsoft.VisualStudio.Debugger.Clr.IntrinsicMethods`,
        /// which aliases are read through.
        IntrinsicsAssembly: string
    }

/// A compiled expression: an assembly with `TypeName.MethodName(this?, parameters...)`.
type CompiledExpression =
    {
        Assembly: byte[]
        TypeName: string
        MethodName: string

        /// The F# type of the result, for display.
        ResultType: string

        /// The F# type of the result when it says more than its CLR type (units of measure, type
        /// abbreviations outside FSharp.Core), for the result provider's Type column.
        FSharpType: string option

        /// Format specifiers that followed the expression (`x, h` gives `h`).
        FormatSpecifiers: string list

        /// The expression may have side effects (assignments, calls, function applications), so
        /// the debugger won't run it where side effects are not allowed.
        PotentialSideEffect: bool

        /// The result is not a variable that can be assigned to.
        ReadOnlyResult: bool

        /// The result is a `bool` (as a breakpoint condition needs).
        BoolResult: bool
    }

/// A variable of the Locals window: the query method that reads it.
type CompiledLocal =
    {
        /// The variable's name, as the Locals window shows it (`x`, `this`, `$exception`,
        /// `x (shadowed)` for one an inner `x` hides).
        Name: string

        /// How an expression names the variable: the name, in double backticks for a shadowed
        /// one (``x (shadowed)``).
        FullName: string

        MethodName: string

        /// The F# type of the variable, for display.
        ResultType: string

        /// As `CompiledExpression.FSharpType`.
        FSharpType: string option

        /// The variable can't be assigned to.
        ReadOnlyResult: bool

        /// For the `[compiler generated]` row (`CompilerGeneratedRow`): the compiler temporaries
        /// under it, as expressions name them (`matchValue`, ``x@5``). Empty for other rows.
        CompilerGenerated: string list
    }

/// The Locals window's query: an assembly with one method per variable.
type CompiledLocals =
    {
        Assembly: byte[]
        TypeName: string
        Locals: CompiledLocal list
    }

/// The name of the Locals row that the compiler temporaries are listed under (docs/DESIGN.md §6.4).
[<Literal>]
val CompilerGeneratedRow: string = "[compiler generated]"

/// A diagnostic from compiling an expression.
type EvaluationDiagnostic =
    {
        Number: int
        Message: string
        IsError: bool

        /// Where in the expression text the diagnostic is: lines from 1, columns from 0. None
        /// when it is not in the text (e.g. in the frame's context).
        Range: FSharp.Compiler.Text.range option
    }

/// The modules of a session have no FSharp.Core that the compiler can import: the debuggee has not
/// loaded it yet, and its file was not found. The message is for the user.
exception FSharpCoreNotAvailable

/// Type-checking state for one debuggee: imports built once, reused for every expression.
/// Disposing it releases the copies of the debuggee's modules it holds.
[<Sealed>]
type EvaluationSession =
    interface System.IDisposable

    /// Creates a session over the modules the debuggee has loaded, read from memory: no file
    /// of the debuggee needs to exist on this machine. Throws FSharpCoreNotAvailable when they have
    /// no FSharp.Core: the compiler would take its own, which is not the debuggee's.
    static member Create: modules: DebuggeeModule list -> EvaluationSession

    /// Compiles an expression in the context of a frame. The query method takes the frame's
    /// `this` and parameters as parameters and starts its locals with the frame's local signature,
    /// so the debugger can run it against the frame. With `localsAsParameters` the frame's locals
    /// are trailing parameters instead, so the method can be invoked directly (for testing).
    /// In a generic frame the query class takes the frame's class type parameters and the query
    /// method its method type parameters, to be instantiated as the frame's.
    member CompileExpression:
        frame: FrameContext * text: string * ?localsAsParameters: bool ->
            Result<CompiledExpression, EvaluationDiagnostic list>

    /// Compiles a statement of the Immediate window: a declaration `let x = ...` or
    /// `let mutable x: T = ...` declares a debugger variable `x` (docs/DESIGN.md §17, item 31),
    /// through the debugger's `CreateVariable` and `GetVariableAddress<T>`, and returns its value;
    /// anything else is an expression, as CompileExpression compiles it. A value whose type the
    /// expression itself defines (an anonymous record it builds) is declared as `obj`, and the
    /// query returns a message that says so instead of the value.
    member CompileStatement:
        frame: FrameContext * text: string * ?localsAsParameters: bool ->
            Result<CompiledExpression, EvaluationDiagnostic list>

    /// Compiles the Locals window's query for a frame: one method per variable shown, in order:
    /// the debugger's aliases, `this`, the parameters, a closure's captured values or a state
    /// machine's hoisted variables, then the locals in scope. Compiler temporaries are left out. A
    /// variable an inner one of the same name shadows is listed as `x (shadowed)`, read-only;
    /// expressions name it ``x (shadowed)``.
    /// With `argumentsOnly`, only the parameters (for the call stack's argument values).
    /// When the query fails, it is compiled again without the frame's opens, then each variable
    /// alone: the variables that fail alone are left out and logged.
    member CompileLocals:
        frame: FrameContext * argumentsOnly: bool * ?localsAsParameters: bool ->
            Result<CompiledLocals, EvaluationDiagnostic list>

    /// How many query modules the session has compiled, for tests: a failed query costs more
    /// than one.
    member CompileCount: int

    /// Compiles `target <- value` in the context of a frame, as for the debugger's edits of a
    /// value: the frame's parameters, locals and the fields of `this` can be assigned. The query
    /// method is as for `CompileExpression` and returns unit.
    member CompileAssignment:
        frame: FrameContext * target: string * value: string * ?localsAsParameters: bool ->
            Result<CompiledExpression, EvaluationDiagnostic list>

    /// The F# names of the types of a frame method's parameters, in IL order, and of its return type,
    /// for the call stack (docs/DESIGN.md §7): Some where the F# type says more than the IL type
    /// (units of measure, the user's abbreviations) and has no type variables, otherwise None. Empty
    /// when the method is not an F# value. Cached by method.
    member SignatureTypeNames: assemblyName: string * methodToken: int -> string option list * string option

    /// Compiles an expression and the Locals query in the frame and throws them away, so that the
    /// first real queries find the imports they need loaded and the compiler's code compiled by the
    /// JIT (docs/DESIGN.md §6.9). Returns whether both compiled; errors are otherwise ignored.
    member WarmUp: frame: FrameContext -> bool

    /// A frame of the given method as far as it is known without the debugger: no locals, opens or
    /// aliases.
    static member MethodFrame: assemblyName: string * methodToken: int -> FrameContext

    /// Runs the compiler once over a session of this process's own FSharp.Core and runtime
    /// assemblies, read from disk, then disposes it. Started before the debuggee's first break, it
    /// leaves the compiler's code compiled by the JIT for the debuggee's session (docs/DESIGN.md
    /// §6.9). Returns how many modules the session had and whether its queries compiled.
    static member WarmUpCompiler: unit -> int * bool
