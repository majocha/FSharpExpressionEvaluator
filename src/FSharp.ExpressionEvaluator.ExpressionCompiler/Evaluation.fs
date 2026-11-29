module internal FSharp.ExpressionEvaluator.Evaluation

// FS0009: `fixed` and native pointers, to read metadata without a copy.
#nowarn "9"

open System
open System.Collections.Immutable
open System.IO
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open Internal.Utilities.Library
open FSharp.Compiler
open FSharp.Compiler.AbstractIL.IL
open FSharp.Compiler.AbstractIL.ILBinaryReader
open FSharp.Compiler.AbstractIL.ILBinaryWriter
open FSharp.Compiler.CheckBasics
open FSharp.Compiler.CheckDeclarations
open FSharp.Compiler.CheckExpressions
open FSharp.Compiler.CheckExpressionsOps
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.CompilerConfig
open FSharp.Compiler.CompilerDiagnostics
open FSharp.Compiler.CompilerImports
open FSharp.Compiler.DependencyManager
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.DiagnosticsLogger
open FSharp.Compiler.IlxGen
open FSharp.Compiler.Lexhelp
open FSharp.Compiler.NameResolution
open FSharp.Compiler.OptimizeInputs
open FSharp.Compiler.ParseAndCheckInputs
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open FSharp.Compiler.Text.Range
open FSharp.Compiler.TypedTree
open FSharp.Compiler.TypedTreeBasics
open FSharp.Compiler.TypedTreeOps

[<RequireQualifiedAccess>]
type DebuggeeImage =
    | PE of image: byte[]
    | Metadata of metadata: byte[] * resources: (int * byte[]) list

type DebuggeeModule =
    {
        FileName: string
        Image: DebuggeeImage
        IsOptional: bool
    }

type FrameLocal = { Name: string; Slot: int; Start: int }

[<RequireQualifiedAccess>]
type AliasKind =
    | Exception
    | StowedException
    | ReturnValue
    | ObjectId
    | Variable

type Alias =
    {
        Name: string
        Kind: AliasKind
        TypeName: string
        IsMutable: bool
    }

type FrameContext =
    {
        AssemblyName: string
        MethodToken: int
        LocalSignatureToken: int
        Opens: string list
        Locals: FrameLocal list
        ILOffset: int
        MethodIL: byte[]
        Aliases: Alias list
        IntrinsicsAssembly: string
    }

type CompiledExpression =
    {
        Assembly: byte[]
        TypeName: string
        MethodName: string
        ResultType: string
        FSharpType: string option
        FormatSpecifiers: string list
        PotentialSideEffect: bool
        ReadOnlyResult: bool
        BoolResult: bool
    }

type CompiledLocal =
    {
        Name: string
        FullName: string
        MethodName: string
        ResultType: string
        FSharpType: string option
        ReadOnlyResult: bool
        CompilerGenerated: string list
    }

type CompiledLocals =
    {
        Assembly: byte[]
        TypeName: string
        Locals: CompiledLocal list
    }

[<Literal>]
let CompilerGeneratedRow = "[compiler generated]"

type EvaluationDiagnostic =
    {
        Number: int
        Message: string
        IsError: bool
        Range: range option
    }

/// Sequences the compilation phases, stopping at the first that reports errors.
type private ResultBuilder() =
    member _.Bind(r: Result<'T, 'E>, f: 'T -> Result<'U, 'E>) = Result.bind f r
    member _.Return x : Result<'T, 'E> = Ok x
    member _.Zero() : Result<unit, 'E> = Ok()
    member _.Combine(r: Result<unit, 'E>, rest: Result<'T, 'E>) = Result.bind (fun () -> rest) r
    member _.Delay f = f ()

let private result = ResultBuilder()

/// Names of the synthesized query module and method (as Roslyn's `<>x.<>m0`).
[<Literal>]
let private QueryTypeName = "<>x"

[<Literal>]
let private QueryMethodName = "<>m0"

/// The name of the n-th query method of the query module: `<>m0`, `<>m1`, ...
let private queryMethodName (n: int) = $"<>m{n}"

let private isQueryMethodName (name: string) = name.StartsWith "<>m"

/// The name of a frame parameter that is plumbing, not a variable of the user's.
let private plumbingParameterName = "<>next"

let private queryFileName = "<>x.fs"

/// Placeholder methods of `<>x` standing for loads and stores of fields of compiler-generated
/// classes until code is generated (see `replaceFieldPlaceholders`): `<>ldfld0`, `<>stfld1`, ...
let private fieldPlaceholderName load (n: int) =
    if load then $"<>ldfld{n}" else $"<>stfld{n}"

let private isFieldLoadPlaceholder (mspec: ILMethodSpec) =
    mspec.MethodRef.DeclaringTypeRef.Name = QueryTypeName && mspec.Name.StartsWith "<>ldfld"

let private toDiagnostic (d: PhasedDiagnostic) =
    {
        Number = d.Number
        Message = d.FormatCore(false, false)
        IsError = (d.Severity = FSharpDiagnosticSeverity.Error)
        Range = d.Range
    }

/// Runs `f` with a capturing diagnostics logger; fails with the captured errors, if any, other
/// than the `ignored` ones.
let private withDiagnosticsIgnoring (ignored: int list) (phase: BuildPhase) (f: unit -> 'T) : Result<'T, EvaluationDiagnostic list> =
    let logger = CapturingDiagnosticsLogger("ExpressionEvaluation")

    use _ = UseBuildPhase phase
    use _ = UseDiagnosticsLogger logger

    let value =
        try
            Some(Phases.time (string phase) f)
        with
        | ReportedError _ -> None
        | e ->
            errorRecovery e range0
            None

    let errors =
        logger.Diagnostics
        |> List.map toDiagnostic
        |> List.filter (fun d -> d.IsError && not (List.contains d.Number ignored))

    match value with
    | Some value when errors.IsEmpty -> Result.Ok value
    | _ -> Result.Error errors

let private withDiagnostics phase f = withDiagnosticsIgnoring [] phase f

/// A type definition by name, if there is one.
let private tryFindTypeDefByName (typeDefs: ILTypeDefs) (name: string) =
    if typeDefs.ExistsByName name then Some(typeDefs.FindByName name) else None

/// Finds a method definition by token, with the chain of type definitions enclosing it.
let private tryFindMethod (ilModule: ILModuleDef) (token: int) =
    let rid = token &&& 0x00FFFFFF

    // `reversed` is the chain of enclosing types, innermost first: the path is made only on a hit.
    let rec search (reversed: ILTypeDef list) (typeDefs: ILTypeDef list) =
        typeDefs
        |> List.tryPick (fun td ->
            match td.Methods.AsList() |> List.tryFind (fun md -> md.MetadataIndex = rid) with
            | Some md -> Some(List.rev (td :: reversed), md)
            | None ->
                match td.NestedTypes.AsList() with
                | [] -> None
                | nested -> search (td :: reversed) nested)

    search [] (ilModule.TypeDefs.AsList())

/// The module or namespace at a path of names, e.g. `["TestDebuggee"; "Program"]`.
let rec private tryModuleOrNamespace (modul: ModuleOrNamespace) path =
    match path with
    | [] -> Some modul
    | part :: rest ->
        match modul.ModuleOrNamespaceType.ModulesAndNamespacesByDemangledName.TryFind part with
        | Some child -> tryModuleOrNamespace child rest
        | None -> None

/// The F# entities corresponding to a chain of IL type definitions, outermost first, as far as
/// they exist in the F# view of the assembly (closures and other generated types do not).
let private fsharpEntities (ccu: CcuThunk) (enclosing: ILTypeDef list) =
    match enclosing with
    | [] -> []
    | outer :: nested ->
        let ns, name = splitILTypeName outer.Name

        match tryModuleOrNamespace ccu.Contents ns with
        | None -> []
        | Some nsEntity ->
            let rec types (parent: Entity) (names: string list) acc =
                match names with
                | [] -> List.rev acc
                | compiledName :: rest ->
                    match parent.ModuleOrNamespaceType.AllEntitiesByCompiledAndLogicalMangledNames.TryFind compiledName with
                    | Some e -> types e rest (e :: acc)
                    | None -> List.rev acc

            types nsEntity (name :: (nested |> List.map _.Name)) []

/// The modules whose top-level code a frame is in: `main@` of an implicit entry point, or a static
/// initializer. That code is in `<StartupCode$Assembly>.$My.Program`, which is no F# entity, so the
/// modules' values (mutable ones are not locals there) would not be in scope. A file that starts
/// with a module names the type after it. A file that starts with a namespace names it after the
/// file, and its modules are those whose values the code sets: the type has a field `name@line`
/// for each of them, outer modules first.
let private startupCodeModules (ccu: CcuThunk) (enclosing: ILTypeDef list) =
    match enclosing with
    | [ td ] when td.Name.StartsWith "<StartupCode$" ->
        match td.Name.IndexOf ">.$" with
        | -1 -> []
        | i ->
            match tryModuleOrNamespace ccu.Contents (List.ofArray (td.Name.Substring(i + 3).Split '.')) with
            | Some modul when modul.IsModule -> [ modul ]
            | _ ->
                let fields =
                    td.Fields.AsList()
                    |> List.choose (fun f ->
                        match f.Name.LastIndexOf '@' with
                        | -1 -> None
                        | at ->
                            match Int32.TryParse(f.Name.Substring(at + 1)) with
                            | true, line -> Some(f.Name.Substring(0, at), line)
                            | _ -> None)
                    |> set

                let rec modules (parent: ModuleOrNamespace) =
                    [
                        for child in parent.ModuleOrNamespaceType.ModuleAndNamespaceDefinitions do
                            if child.IsModule then
                                child
                            yield! modules child
                    ]

                modules ccu.Contents
                |> List.filter (fun modul ->
                    modul.ModuleOrNamespaceType.AllValsAndMembers
                    |> Seq.exists (fun v -> fields.Contains(v.LogicalName, v.Range.StartLine)))
    | _ -> []

/// The path of a module or namespace as an `open` names it, e.g. `global.TestDebuggee.Program`.
let private sourcePath (e: Entity) =
    PrettyNaming.MangledGlobalName :: e.CompilationPath.MangledPath @ [ e.DisplayName ]

/// Lines of the query source before the expression: the module, `let <>m0 () =` and `(`.
[<Literal>]
let private LinesBeforeExpression = 3

/// Columns the expression is indented by in the query source.
[<Literal>]
let private ExpressionIndent = 8

/// The source of the query module: `let <>m0 () = (expression)` and so on, one method per
/// expression. The frame's opens are not in it but in the environment it is checked in, under the
/// frame's values, which an open would otherwise shadow. The texts' line breaks are `\n`.
let private querySource (texts: string list) =
    let query n (text: string) =
        let indented =
            text.Split('\n')
            |> Array.map (fun line -> String(' ', ExpressionIndent) + line)
            |> String.concat "\n"

        $"let ``{queryMethodName n}`` () =\n    (\n{indented}\n    )\n"

    $"module ``{QueryTypeName}``\n" + String.concat "" (List.mapi query texts)

/// The end of the lexical unit of `text` at `i`: past a string or character literal, a
/// backticked name or a line comment starting there, otherwise `i + 1`.
let private unitEnd (text: string) i =
    let n = text.Length

    let at i (s: string) =
        String.CompareOrdinal(text, i, s, 0, s.Length) = 0

    let after (closing: string) from =
        match text.IndexOf(closing, from, StringComparison.Ordinal) with
        | -1 -> n
        | j -> j + closing.Length

    // End of the string literal starting at i (regular, verbatim or triple-quoted)
    let stringEnd i =
        if at i "\"\"\"" then
            after "\"\"\"" (i + 3)
        else
            let verbatim = i > 0 && text[i - 1] = '@'

            let rec scan j =
                if j >= n then n
                elif verbatim && at j "\"\"" then scan (j + 2)
                elif not verbatim && text[j] = '\\' then scan (j + 2)
                elif text[j] = '"' then j + 1
                else scan (j + 1)

            scan (i + 1)

    if text[i] = '"' then
        stringEnd i
    elif at i "``" then
        after "``" (i + 2)
    elif at i "//" then
        after "\n" i
    elif text[i] = '\'' && i + 2 < n && text[i + 2] = '\'' then
        i + 3
    elif text[i] = '\'' && i + 1 < n && text[i + 1] = '\\' then
        after "'" (i + 2)
    else
        i + 1

/// Alias names such as `$exception` and `$1` are not F# identifiers: outside string and character
/// literals, backticked names and line comments, `$name` becomes ``$name``.
let private quoteDollarNames (text: string) =
    let out = Text.StringBuilder()
    // For each character of the output, the index of the input character it comes from
    let origins = ResizeArray<int>()
    let n = text.Length
    let isNameChar c = Char.IsLetterOrDigit c || c = '_'

    let rec go i =
        if i < n then
            if
                text[i] = '$'
                && i + 1 < n
                && isNameChar text[i + 1]
                && (i = 0 || not (isNameChar text[i - 1]))
            then
                let mutable j = i + 1

                while j < n && isNameChar text[j] do
                    j <- j + 1

                out.Append("``").Append(text, i, j - i).Append("``") |> ignore
                origins.AddRange [ i; i ]
                origins.AddRange [ i .. j - 1 ]
                origins.AddRange [ j; j ]
                go j
            else
                let next = unitEnd text i
                out.Append(text, i, next - i) |> ignore
                origins.AddRange [ i .. next - 1 ]
                go next

    go 0
    out.ToString(), origins.ToArray()

/// Maps a range of the query source onto the user's expression text (before `$name` quoting):
/// lines from 1, columns from 0, in a file named "expression". Ranges outside it map to None.
let private rangeInExpression (text: string) (quoted: string) (origins: int[]) (r: range) =
    let lineStarts (s: string) =
        [|
            yield 0
            for i in 0 .. s.Length - 1 do
                if s[i] = '\n' then
                    yield i + 1
        |]

    let quotedStarts = lineStarts quoted
    let textStarts = lineStarts text
    let first = LinesBeforeExpression + 1

    let toExpression (p: pos) =
        let line = p.Line - first

        if line < 0 || line >= quotedStarts.Length then
            None
        else
            let lineEnd =
                if line + 1 < quotedStarts.Length then
                    quotedStarts[line + 1] - 1
                else
                    quoted.Length

            let offset = min lineEnd (quotedStarts[line] + max 0 (p.Column - ExpressionIndent))

            let original =
                if offset < origins.Length then
                    origins[offset]
                else
                    text.Length

            let textLine = (textStarts |> Array.findIndexBack (fun start -> start <= original))
            Some(Position.mkPos (textLine + 1) (original - textStarts[textLine]))

    match toExpression r.Start, toExpression r.End with
    | Some startPos, Some endPos -> Some(mkRange "expression" startPos endPos)
    | _ -> None

/// The format specifiers that the debugger and the result providers write into full names
/// themselves: Raw View (`x, raw`), Results View (`x, results`) and Dynamic View rows. They come
/// back here on Add Watch and re-evaluation. Users' specifiers (`h`, `nq`, `nse`, `view(...)`) are
/// not F#, so they aren't accepted: `x, h` is a tuple (docs/DESIGN.md §6.7).
let private knownFormatSpecifiers = set [ "dynamic"; "raw"; "results" ]

/// Splits trailing format specifiers off an expression: `x, raw` is `x` with `raw`. A trailing run
/// of known specifiers after top-level commas counts, so `(x, raw)` stays a tuple.
let private splitFormatSpecifiers (text: string) =
    // Top-level commas, outside brackets, literals and comments
    let commas =
        let rec go i depth acc =
            if i >= text.Length then
                List.rev acc
            else
                match text[i] with
                | '('
                | '['
                | '{' -> go (i + 1) (depth + 1) acc
                | ')'
                | ']'
                | '}' -> go (i + 1) (depth - 1) acc
                | ',' when depth = 0 -> go (i + 1) depth (i :: acc)
                | _ -> go (unitEnd text i) depth acc

        go 0 0 []

    let isSpecifier (s: string) = knownFormatSpecifiers.Contains s

    // Walk the segments after the commas from the end while they are specifiers.
    let ends = commas @ [ text.Length ]

    let segments =
        List.zip (-1 :: commas) ends
        |> List.map (fun (start, stop) -> text.Substring(start + 1, stop - start - 1).Trim())

    let specifiers = segments |> List.rev |> List.takeWhile isSpecifier |> List.rev

    if specifiers.IsEmpty || specifiers.Length = segments.Length then
        text, []
    else
        let cut = List.item (commas.Length - specifiers.Length) commas
        text.Substring(0, cut), specifiers

/// A CLR type name as the debugger reports it, e.g. ``System.Collections.Generic.List`1[[System.Int32, System.Private.CoreLib]][], System.Private.CoreLib``.
type private ClrTypeName =
    {
        /// Full name, nested types separated by '+'
        Name: string
        Args: ClrTypeName list
        ArrayRanks: int list
        Assembly: string option
    }

let private parseClrTypeName (s: string) =
    let mutable i = 0
    let peek () = if i < s.Length then s[i] else '\000'

    // `nested`: inside brackets, where an assembly name ends at ']'
    let rec parse nested =
        let start = i

        while i < s.Length && "[],".IndexOf s[i] < 0 do
            i <- i + 1

        let name = s.Substring(start, i - start).Trim()

        let args =
            if peek () = '[' && i + 1 < s.Length && s[i + 1] <> ']' && s[i + 1] <> ',' then
                i <- i + 1

                let rec loop acc =
                    let arg =
                        if peek () = '[' then
                            i <- i + 1
                            let arg = parse true
                            i <- i + 1 // ']'
                            arg
                        else
                            parse true

                    if peek () = ',' then
                        i <- i + 1
                        loop (arg :: acc)
                    else
                        i <- i + 1 // ']'
                        List.rev (arg :: acc)

                loop []
            else
                []

        let ranks =
            [
                while peek () = '[' do
                    let close = s.IndexOf(']', i)
                    let close = if close < 0 then s.Length - 1 else close
                    yield s.Substring(i + 1, close - i - 1).Split(',').Length
                    i <- close + 1
            ]

        let assembly =
            if peek () = ',' then
                i <- i + 1
                let start = i

                while i < s.Length && not (nested && s[i] = ']') do
                    i <- i + 1

                Some(s.Substring(start, i - start).Trim())
            else
                None

        {
            Name = name
            Args = args
            ArrayRanks = ranks
            Assembly = assembly
        }

    parse false

/// An imported type with FSharp.Core's abbreviations, as the checker writes them (`int list`, not
/// `List<int>`): importing gives the types they abbreviate. Only names change; the types are the same.
let private niceType (g: TcGlobals.TcGlobals) ty =
    // `TcGlobals` only has `unit` as a type.
    let unitAbbreviation =
        match g.unit_ty with
        | TType_app(tcref, _, _) -> [ g.unit_tcr_canon, tcref ]
        | _ -> []

    let abbreviations =
        unitAbbreviation
        @ [
            g.list_tcr_canon, g.list_tcr_nice
            g.option_tcr_canon, g.option_tcr_nice
            g.valueoption_tcr_canon, g.valueoption_tcr_nice
            g.refcell_tcr_canon, g.refcell_tcr_nice
        ]

    let rec nice ty =
        match ty with
        | TType_app(tcref, args, nullness) ->
            let tcref =
                abbreviations
                |> List.tryPick (fun (canon, abbreviation) -> if tyconRefEq g tcref canon then Some abbreviation else None)
                |> Option.defaultValue tcref

            TType_app(tcref, List.map nice args, nullness)
        | TType_fun(domain, range, nullness) -> TType_fun(nice domain, nice range, nullness)
        | TType_tuple(info, elements) -> TType_tuple(info, List.map nice elements)
        | TType_anon(info, args) -> TType_anon(info, List.map nice args)
        | _ -> ty

    nice ty

/// NicePrint's text of a type, with the names of types, modules, namespaces and anonymous record
/// fields in double backticks where F# needs them (`` ``Odd Box`` list ``). NicePrint adds them to
/// generic types' names only (`Entity.GetDisplayName` quotes just those).
let private typeText denv ty =
    NicePrint.prettyLayoutOfTypeNoCx denv ty
    |> LayoutRender.toArray
    |> Array.map (fun t ->
        match t.Tag with
        | TextTag.Class
        | TextTag.Union
        | TextTag.Record
        | TextTag.Struct
        | TextTag.Interface
        | TextTag.Enum
        | TextTag.Delegate
        | TextTag.Alias
        | TextTag.Module
        | TextTag.Namespace
        | TextTag.RecordField
        | TextTag.UnknownEntity
        | TextTag.UnknownType when not (t.Text.StartsWith "``") && not (t.Text.Contains ".") ->
            PrettyNaming.NormalizeIdentifierBackticks t.Text
        | TextTag.LineBreak -> " "
        | _ -> t.Text)
    |> String.concat ""

/// The F# name of a result's type when it says more than its CLR type, from which the result
/// provider names types on its own (docs/DESIGN.md §6.8): units of measure (`float<m>`) and type
/// abbreviations outside FSharp.Core (`type Ids = int list`). Laid out as the result provider
/// writes types: a space after the commas between generic arguments (`Map<string, Id>`), and
/// `float<m>[,]` for NicePrint's `float<m> array2d`.
let private fsharpTypeName (g: TcGlobals.TcGlobals) (denv: DisplayEnv) ty =
    let isFSharpCore (tcref: TyconRef) =
        match ccuOfTyconRef tcref with
        | Some ccu -> ccuEq ccu g.fslibCcu
        | None -> false

    let rec saysMore ty =
        match stripTyparEqns ty with
        | TType_app(tcref, args, _) -> (tcref.IsTypeAbbrev && not (isFSharpCore tcref)) || List.exists saysMore args
        | TType_fun(domain, range, _) -> saysMore domain || saysMore range
        | TType_tuple(_, elements)
        | TType_anon(_, elements) -> List.exists saysMore elements
        | TType_measure _ -> true
        | _ -> false

    if saysMore ty then
        let name =
            Text.RegularExpressions.Regex.Replace(
                typeText denv ty,
                @" array(\d+)d\b",
                fun m -> "[" + String(',', int m.Groups[1].Value - 1) + "]"
            )

        let text = Text.StringBuilder()

        // Commas also separate the dimensions of an array type (`int[,]`), and stay as they are there.
        name
        |> String.iteri (fun i c ->
            text.Append c |> ignore

            if c = ',' && i + 1 < name.Length && name[i + 1] <> ',' && name[i + 1] <> ']' && name[i + 1] <> ' ' then
                text.Append ' ' |> ignore)

        Some(string text)
    else
        None

/// The F# types of a module function's or member's parameters, in the order of its compiled
/// method's (curried groups and tupled arguments flattened, a lone `unit` and a member's `this`
/// left out, as IlxGen compiles them), and its return type (None for `unit`). In terms of the
/// value's own typars.
let private compiledSignature (g: TcGlobals.TcGlobals) (v: Val) numEnclosingTypars =
    match v.ValReprInfo with
    | Some valReprInfo ->
        let _, _, curriedArgs, returnType, _ =
            match v.MemberInfo with
            | Some memberInfo ->
                GetMemberTypeInMemberForm g memberInfo.MemberFlags valReprInfo numEnclosingTypars v.Type v.Range
            | None -> GetValReprTypeInCompiledForm g valReprInfo numEnclosingTypars v.Type v.Range

        Some(curriedArgs |> List.concat |> List.map fst, returnType)
    | None -> None

/// The F# value of a frame's method, when it is a module function or a member, with the F# types of
/// its parameters and its return type (`compiledSignature`): found on its module, or on its type, by
/// compiled name and number of typars and parameters, preferring an overload whose parameter types
/// erase to the frame's IL types.
let private tryFrameValue
    (g: TcGlobals.TcGlobals)
    (amap: Import.ImportMap)
    (scope: ILScopeRef)
    (entities: Entity list)
    (enclosing: ILTypeDef list)
    (methodDef: ILMethodDef)
    =
    let declaringType = List.last enclosing
    let typarCount = declaringType.GenericParams.Length + methodDef.GenericParams.Length

    match List.tryLast entities with
    | Some entity when entities.Length = enclosing.Length ->
        // A module's values are in its own table; a type's members on the type.
        let candidates =
            if entity.IsModuleOrNamespace then
                Seq.toList entity.ModuleOrNamespaceType.AllValsAndMembers
            else
                entity.MembersOfFSharpTyconSorted |> List.map _.Deref

        // Whether a parameter's F# type erases to its IL type; an IL type F# can't import
        // doesn't count against the value.
        let erasesTo (v: Val) fsharpType (p: ILParameter) =
            try
                let tinst = v.Typars |> List.map mkTyparTy
                let ilType = Import.ImportILType amap range0 tinst (rescopeILType scope p.Type)
                typeEquivAux EraseAll g fsharpType ilType
            with _ ->
                true

        // Units of measure are erased: IL has no type parameters for the value's measure typars, nor
        // for its type's.
        let ilTyparCount (typars: Typars) =
            typars |> List.filter (fun tp -> tp.Kind = TyparKind.Type) |> List.length

        let enclosingTyparCount =
            if entity.IsModuleOrNamespace then 0 else entity.Typars.Length

        let matching =
            candidates
            |> List.filter (fun v ->
                ilTyparCount v.Typars = typarCount
                && v.CompiledName g.CompilerGlobalState = methodDef.Name)
            |> List.choose (fun v ->
                match compiledSignature g v enclosingTyparCount with
                | Some(types, returnType) when types.Length = methodDef.Parameters.Length -> Some(v, types, returnType)
                | _ -> None)

        matching
        |> List.tryFind (fun (v, types, _) -> List.forall2 (erasesTo v) types methodDef.Parameters)
        |> Option.orElse (List.tryHead matching)
    | _ -> None

/// The F# type for a CLR type name, looked up in the given assembly when it names one the
/// session imports, otherwise in every imported assembly.
let private resolveClrType
    (g: TcGlobals.TcGlobals)
    (amap: Import.ImportMap)
    (scopes: ILScopeRef list)
    (scopeOfAssembly: string -> ILScopeRef option)
    (typeName: string)
    =
    let m = range0

    let rec resolve (t: ClrTypeName) =
        let path = t.Name.Split('+') |> List.ofArray
        let enclosing, name = List.frontAndBack path

        let candidates =
            match t.Assembly |> Option.bind scopeOfAssembly with
            | Some scope -> scope :: scopes
            | None -> scopes

        let tcref =
            candidates
            |> List.tryPick (fun scope ->
                match ILTypeRef.Create(scope, enclosing, name) with
                | Import.TryImportILTypeRef amap m tcref -> Some tcref
                | _ -> None)

        let args = t.Args |> List.map resolve

        match tcref with
        | Some(tcref: TyconRef) when args |> List.forall Option.isSome && tcref.Typars.Length = args.Length ->
            let ty = g.improveType tcref (args |> List.choose id) g.knownWithoutNull

            Some(
                (ty, List.rev t.ArrayRanks)
                ||> List.fold (fun ty rank ->
                    if rank = 1 then
                        mkArrayType g ty
                    else
                        mkArrayTy g rank g.knownWithoutNull ty m)
            )
        | _ -> None

    try
        resolve (parseClrTypeName typeName) |> Option.map (niceType g)
    with _ ->
        None
    |> Option.defaultValue g.obj_ty_ambivalent

/// Options of a typed tree rewrite: `intercept` before a node's children, `transform` after them.
let private rewriting intercept transform rewriteQuotations =
    {
        PreIntercept = intercept
        PostTransform = transform
        PreInterceptBinding = None
        RewriteQuotations = rewriteQuotations
        StackGuard = StackGuard("ExpressionEvaluation")
    }

/// Replaces reads and writes of the given Vals with expressions built at their range: field
/// variables become field loads and stores on `this` (as class `let` fields are compiled), aliases
/// become calls to the debugger's intrinsic methods. The address of a variable in `addresses` (as
/// the checker takes it for a struct's field or member) becomes the given address.
let private replaceVariables
    (reads: (Val * (range -> Expr)) list)
    (writes: (Val * (range -> Expr -> Expr)) list)
    (addresses: (Val * (range -> Expr)) list)
    expr
    =
    match reads, writes with
    | [], [] -> expr
    | _ ->
        let readsByStamp = reads |> List.map (fun (v, f) -> v.Stamp, f) |> dict
        let writesByStamp = writes |> List.map (fun (v, f) -> v.Stamp, f) |> dict
        let addressesByStamp = addresses |> List.map (fun (v, f) -> v.Stamp, f) |> dict

        let intercept recurse (e: Expr) =
            match e with
            | Expr.Val(vref, _, m) when readsByStamp.ContainsKey vref.Stamp ->
                let read = readsByStamp[vref.Stamp]
                Some(read m)
            | Expr.Op(TOp.LValueOp(LAddrOf _, vref), _, [], m) when addressesByStamp.ContainsKey vref.Stamp ->
                Some(addressesByStamp[vref.Stamp] m)
            | Expr.Op(TOp.LValueOp(LSet, vref), _, [ value ], m) when writesByStamp.ContainsKey vref.Stamp ->
                let write = writesByStamp[vref.Stamp]
                Some(write m (recurse value))
            | _ -> None

        RewriteExpr (rewriting (Some intercept) (fun _ -> None) true) expr

/// Gives `<>m0` the frame's `this`, parameters and locals as its own parameters: the type checker
/// saw them as free locals, so after this rewrite IlxGen stores them as method arguments. Other
/// variables (fields of `this`, aliases) are replaced by their reads, and a generic result type
/// is fixed to `obj`, since the debugger runs the query without choosing type arguments for it.
/// In a generic frame `<>m0` is generic over the frame's type parameters, class ones first.
let private bindFrameValues
    (g: TcGlobals.TcGlobals)
    (frameTypars: Typars)
    (frameVals: Val list)
    (reads: (Val * (range -> Expr)) list)
    (writes: (Val * (range -> Expr -> Expr)) list)
    (addresses: (Val * (range -> Expr)) list)
    (declare: (Expr -> TType -> Expr * TType) option)
    (contents: ModuleOrNamespaceContents)
    =
    let checkedBodies = Collections.Generic.Dictionary<string, Expr * TType>()

    let rewriteBinding (TBind(v, expr, sp) as bind) =
        if not (isQueryMethodName v.LogicalName) then
            bind
        else
            let expr =
                match stripDebugPoints expr with
                | Expr.TyLambda(_, typars, body, _, _) ->
                    instExpr g (mkTyparInst typars (typars |> List.map (fun _ -> g.obj_ty_ambivalent))) body
                | expr -> expr

            match stripDebugPoints expr with
            | Expr.Lambda(_, _, _, [ unitArg ], body0, m, valueTy) ->
                let body = replaceVariables reads writes addresses body0

                // A declaration wraps the value: it declares the variable, then returns the value.
                let body, bodyTy =
                    match declare with
                    | Some declare -> declare body valueTy
                    | None -> body, valueTy

                // Frame values are mutable only so that an assignment checks; its writes are now
                // stores to the arguments. Immutable copies keep the optimizer from turning them
                // into ref cells (as it does for mutable values used in an inner lambda).
                let frameVals, body =
                    if frameVals |> List.exists _.IsMutable then
                        let copies =
                            frameVals |> List.map (fun v -> fst (mkLocal v.Range v.LogicalName v.Type))

                        let remap =
                            (Remap.Empty, frameVals, copies)
                            |||> List.fold2 (fun r v c -> addValRemap v c r)

                        copies, remapExpr g CloneAll remap body
                    else
                        frameVals, body

                let lambda, args =
                    if frameVals.IsEmpty then
                        let (ValReprInfo(_, args, _)) = v.ValReprInfo.Value
                        let lambda = mkLambda m unitArg (body, bodyTy)
                        mkTypeLambda m frameTypars (lambda, tyOfExpr g lambda), args
                    else
                        // One group of tupled arguments, as a method with byref parameters has. The
                        // IL method is the same as for curried arguments, but curried ones are one
                        // nested lambda each, and LowerLocalMutables collects the free variables of
                        // each nested body again: with N frame values, N² for one query and N³ for
                        // a Locals query of N variables.
                        mkMultiLambdas g m frameTypars [ frameVals ] (body, bodyTy),
                        [ frameVals |> List.map (fun _ -> ValReprInfo.unnamedTopArg1) ]

                v.SetValReprInfo(Some(ValReprInfo(ValReprInfo.InferTyparInfo frameTypars, args, ValReprInfo.unnamedRetVal)))
                v.SetType(tyOfExpr g lambda)
                checkedBodies[v.LogicalName] <- (body0, valueTy)
                TBind(v, lambda, sp)
            | _ -> bind

    let rec rewrite contents =
        match contents with
        | TMDefRec(isRec, opens, tycons, bindings, m) ->
            let bindings =
                bindings
                |> List.map (function
                    | ModuleOrNamespaceBinding.Binding bind -> ModuleOrNamespaceBinding.Binding(rewriteBinding bind)
                    | ModuleOrNamespaceBinding.Module(mspec, def) -> ModuleOrNamespaceBinding.Module(mspec, rewrite def))

            TMDefRec(isRec, opens, tycons, bindings, m)
        | TMDefLet(bind, m) -> TMDefLet(rewriteBinding bind, m)
        | TMDefs defs -> TMDefs(defs |> List.map rewrite)
        | TMDefDo _
        | TMDefOpens _ -> contents

    let contents = rewrite contents
    contents, checkedBodies

/// FSharp.Core functions known to have no side effects, by module and name.
let private pureFSharpCoreFunctions =
    set
        [
            "Operators.fst"
            "Operators.snd"
            "Operators.id"
            "List.length"
            "List.isEmpty"
            "List.head"
            "List.tail"
            "Array.length"
            "Option.isSome"
            "Option.isNone"
            "Option.get"
        ]

/// Whether an expression may have side effects: assignments, method and constructor calls and
/// function applications may; field reads, property getters, inline functions (operators) and
/// some FSharp.Core functions don't.
let private mayHaveSideEffects (g: TcGlobals.TcGlobals) (expr: Expr) =
    let mutable sideEffects = false

    let isPure (vref: ValRef) =
        vref.ShouldInline
        || vref.IsPropertyGetterMethod
        || (match ccuOfValRef vref with
            | Some ccu when ccuEq ccu g.fslibCcu && vref.HasDeclaringEntity ->
                pureFSharpCoreFunctions.Contains(vref.DeclaringEntity.DisplayName + "." + vref.LogicalName)
            | _ -> false)

    let hasSideEffects instr =
        match instr with
        | I_call(_, mspec, _) when isFieldLoadPlaceholder mspec -> false
        | I_stfld _
        | I_stsfld _
        | I_stelem _
        | I_stelem_any _
        | I_stind _
        | I_call _
        | I_callvirt _
        | I_callconstraint _
        | I_newobj _ -> true
        | _ -> false

    let intercept _ (e: Expr) =
        match e with
        | Expr.App(f, _, _, args, _) ->
            match stripDebugPoints f with
            | Expr.Val(vref, _, _) when isPure vref -> ()
            | Expr.Val _ when args.IsEmpty -> ()
            | _ -> sideEffects <- true
        | Expr.Op(op, _, _, _) ->
            match op with
            | TOp.LValueOp((LSet | LByrefSet), _)
            | TOp.ValFieldSet _
            | TOp.UnionCaseFieldSet _
            | TOp.ExnFieldSet _ -> sideEffects <- true
            | TOp.ILCall(isCtor = isCtor; isProperty = isProperty; ilMethRef = mref) when
                isCtor || not (isProperty && mref.Name.StartsWith "get_")
                ->
                sideEffects <- true
            | TOp.ILAsm(instrs, _) when List.exists hasSideEffects instrs -> sideEffects <- true
            | _ -> ()
        | _ -> ()

        None

    RewriteExpr (rewriting (Some intercept) (fun _ -> None) false) expr |> ignore

    sideEffects

/// Turns `Seq.toList` and `Seq.toArray` into `List.ofSeq` and `Array.ofSeq`, which IlxGen leaves as
/// calls. It lowers the former, for list and array expressions (`[ 1 .. 3 ]`, `[| for … |]`), to
/// loops filling a ListCollector/ArrayCollector struct local, but the debugger runs queries with an
/// IL interpreter that passes a struct local to a call by copy, so the result would come out empty.
let private avoidCollectorLowering (g: TcGlobals.TcGlobals) (implFile: CheckedImplFile) =
    // The replacements have the same signatures, `seq<'T> -> 'T list` and `seq<'T> -> 'T[]`, so
    // they link with the same key, under another FSharp.Core module and name.
    let sibling (vref: ValRef) moduleName name =
        let nlr = vref.nlr
        let enclosing = nlr.EnclosingEntity.nlr
        let path = Array.append (Array.truncate (enclosing.Path.Length - 1) enclosing.Path) [| moduleName |]
        let key = ValLinkageFullKey({ nlr.ItemKey.PartialKey with LogicalName = name }, nlr.ItemKey.TypeForLinkage)
        mkNonLocalValRef (mkNonLocalEntityRef enclosing.Ccu path) key

    let replacements =
        [
            g.seq_to_list_vref, sibling g.seq_to_list_vref "ListModule" "ofSeq"
            g.seq_to_array_vref, sibling g.seq_to_array_vref "ArrayModule" "ofSeq"
        ]

    let replace (e: Expr) =
        match e with
        | Expr.App(Expr.Val(vref, flags, mVal), fty, tyargs, args, m) ->
            replacements
            |> List.tryPick (fun (original, replacement) -> if valRefEq g vref original then Some replacement else None)
            |> Option.map (fun replacement -> Expr.App(Expr.Val(replacement, flags, mVal), fty, tyargs, args, m))
        | _ -> None

    RewriteImplFile (rewriting None replace false) implFile

/// What the query module is compiled for.
[<RequireQualifiedAccess>]
/// A declaration in the Immediate window, `let x = ...` or `let mutable x: T = ...`: a variable of
/// the debugger, as Roslyn declares C# ones (`int x = ...;`).
type private Declaration =
    {
        Name: string
        IsMutable: bool
        /// The value, as an expression: with the declared type as an annotation, if any.
        Value: string
    }

let private declarationPattern =
    Text.RegularExpressions.Regex(
        @"^\s*let\s+(?<mutable>mutable\s+)?(?<name>``[^`\n]+``|[\p{L}_][\p{L}\p{Nd}_']*)\s*(?::(?<type>[^=]+))?=(?<value>.*\S.*)$",
        Text.RegularExpressions.RegexOptions.Singleline
    )

/// The declaration a statement is, if it is one. The value is checked later: `let x = 1 in x + 1`
/// looks like one too, and is an expression when its value doesn't compile.
let private tryDeclaration (text: string) =
    let m = declarationPattern.Match text

    if not m.Success then
        None
    else
        let name = m.Groups["name"].Value

        if List.contains name [ "rec"; "inline"; "private"; "internal"; "public"; "mutable" ] then
            None
        else
            let value = m.Groups["value"].Value.Trim()
            let typeGroup = m.Groups["type"]

            let declaration: Declaration =
                {
                    Name = if name.StartsWith "``" then name.Substring(2, name.Length - 4) else name
                    IsMutable = m.Groups["mutable"].Success
                    Value =
                        if typeGroup.Success && typeGroup.Value.Trim() <> "" then
                            $"({value} : {typeGroup.Value.Trim()})"
                        else
                            value
                }

            Some declaration

type private QueryRequest =
    /// One expression (or assignment) as the user wrote it.
    | Expression of text: string
    /// A variable declared in the Immediate window, with its value.
    | Declaration of Declaration
    /// One query per variable the Locals window shows (only the parameters with argumentsOnly).
    /// With `rows`, only the variables named there. `listed` receives the names of all of them,
    /// before they are compiled.
    | Locals of argumentsOnly: bool * rows: Set<string> option * listed: ResizeArray<string>
    /// An assignment to a field of an anonymous record (`r.Name <- value`), which F# rejects with
    /// FS0799. It is checked as `[ (target); (value) ]`, which reads the field and types the value
    /// as the field, and then made a store to the field's backing field.
    | AnonymousFieldStore of target: string * value: string

/// Compiler temporaries the Locals window doesn't show (docs/DESIGN.md §6.4); expressions can
/// still name them.
let private isHiddenLocalName (name: string) =
    name.Contains "@"
    || name.StartsWith "_arg"
    || name.StartsWith "activePatternResult"
    || name.StartsWith "unitVar"
    || List.contains
        name
        [
            "matchValue"
            "copyOfStruct"
            "tupledArg"
            "patternInput"
            "inputSequence"
            "enumerator"
            "resultOfApply"
            "objectArg"
        ]

/// A query of the module: its method and the properties of its result.
type private CompiledQuery =
    {
        /// The variable, for a Locals query
        Name: string
        MethodName: string
        ResultType: string
        FSharpType: string option
        PotentialSideEffect: bool
        /// A Locals variable an inner one of the same name shadows (`x (shadowed)`)
        Shadowed: bool
        ReadOnlyResult: bool
        BoolResult: bool
        /// For the `[compiler generated]` row: the temporaries under it, as expressions name them
        CompilerGenerated: string list
    }

/// The compiled expression of a query module holding a single query.
let private compiledExpression (formatSpecifiers: string list) (assembly: byte[], queries: CompiledQuery list) =
    let query = List.exactlyOne queries

    {
        Assembly = assembly
        TypeName = QueryTypeName
        MethodName = query.MethodName
        ResultType = query.ResultType
        FSharpType = query.FSharpType
        FormatSpecifiers = formatSpecifiers
        PotentialSideEffect = query.PotentialSideEffect
        ReadOnlyResult = query.ReadOnlyResult
        BoolResult = query.BoolResult
    }

/// A PE image holding only a metadata blob and embedded managed resources (at their original
/// offsets in the resources directory): enough for the IL reader to import a reference.
type private MetadataOnlyPEBuilder(metadata: byte[], resources: byte[]) =
    inherit PEBuilder(PEHeaderBuilder.CreateLibraryHeader(), null)

    let directories = PEDirectoriesBuilder()

    override _.CreateSections() =
        ImmutableArray.Create(
            PEBuilder.Section(
                ".text",
                SectionCharacteristics.MemRead
                ||| SectionCharacteristics.ContainsInitializedData
            )
        )

    override _.SerializeSection(_name, location) =
        let corHeaderSize = 72
        let metadataRva = location.RelativeVirtualAddress + corHeaderSize
        let resourcesRva = metadataRva + ((metadata.Length + 3) &&& ~~~3)
        let builder = BlobBuilder()

        // CLI header (ECMA-335 II.25.3.3)
        builder.WriteInt32 corHeaderSize
        builder.WriteUInt16 2us
        builder.WriteUInt16 5us
        builder.WriteInt32 metadataRva
        builder.WriteInt32 metadata.Length
        builder.WriteInt32 1 // COMIMAGE_FLAGS_ILONLY
        builder.WriteInt32 0 // entry point
        builder.WriteInt32(if resources.Length = 0 then 0 else resourcesRva)
        builder.WriteInt32 resources.Length

        // strong name signature, code manager, vtable fixups, export address table jumps, managed native header
        for _ in 1..5 do
            builder.WriteInt64 0L

        builder.WriteBytes metadata
        builder.Align 4
        builder.WriteBytes resources
        directories.CorHeaderTable <- DirectoryEntry(location.RelativeVirtualAddress, corHeaderSize)
        builder

    override _.GetDirectories() = directories

/// Reads metadata in a byte array without a copy (ImmutableArray.Create copies the whole array).
/// The array is pinned only while `read` runs: `read` must not keep the reader or values that
/// refer to it.
let private readMetadataBytes (metadata: byte[]) (read: MetadataReader -> 'T) =
    use ptr = fixed metadata
    read (MetadataReader(ptr, metadata.Length))

let assemblyMetadataError (metadata: byte[]) =
    try
        readMetadataBytes metadata (fun md ->
            if not md.IsAssembly then
                Some "no assembly definition"
            else
                md.GetString(md.GetAssemblyDefinition().Name) |> ignore

                for h in md.AssemblyReferences do
                    md.GetString((md.GetAssemblyReference h).Name) |> ignore

                for h in md.TypeDefinitions do
                    md.GetString((md.GetTypeDefinition h).Name) |> ignore

                None)
    with e ->
        Some e.Message

/// Reads a PE image in a byte array without a copy, as `readMetadataBytes` does.
let private readPEImage (image: byte[]) (read: PEReader -> 'T) =
    use ptr = fixed image
    use pe = new PEReader(ptr, image.Length)
    read pe

/// Reads the metadata of a module image without a copy, as `readMetadataBytes` does.
let private readImageMetadata (image: DebuggeeImage) (read: MetadataReader -> 'T) =
    match image with
    | DebuggeeImage.Metadata(metadata, _) -> readMetadataBytes metadata read
    | DebuggeeImage.PE image -> readPEImage image (fun pe -> read (pe.GetMetadataReader()))

let private metadataOnlyImage (metadata: byte[]) (resources: (int * byte[]) list) =
    // Each resource is a length-prefixed blob at its offset in the resources directory. The IL
    // reader reads every embedded resource listed in the metadata, so resources that were not
    // provided get an empty blob at their offset.
    let allOffsets =
        readMetadataBytes metadata (fun md -> MetadataTypes.embeddedResources md |> List.map snd)

    let size =
        let provided =
            resources
            |> List.fold (fun size (offset, data: byte[]) -> max size (offset + 4 + data.Length)) 0

        allOffsets |> List.fold (fun size offset -> max size (offset + 4)) provided

    let directory = Array.zeroCreate<byte> size

    for offset, data in resources do
        BitConverter.GetBytes(data.Length).CopyTo(directory, offset)
        data.CopyTo(directory, offset + 4)

    let blob = BlobBuilder()
    MetadataOnlyPEBuilder(metadata, directory).Serialize(blob) |> ignore
    blob.ToArray()

/// A type in a local signature, with whether the local is pinned.
[<Struct>]
type private SignatureType = { Type: ILType; Pinned: bool }

/// Decodes a method's local signature (StandAloneSig) from the module's metadata, giving the same
/// AbstractIL locals the IL reader would produce from the method body.
/// `md` is used only while this runs; the result does not refer to it.
let private decodeLocalSignature
    (g: TcGlobals.TcGlobals)
    (md: MetadataReader)
    (scopeRef: ILScopeRef)
    (assemblyRefs: ILAssemblyRef list)
    (classTypars: int)
    (token: int)
    : ILLocals =
    let plain t = { Type = t; Pinned = false }

    let fullName (ns: StringHandle) (name: StringHandle) =
        match md.GetString ns with
        | "" -> md.GetString name
        | ns -> ns + "." + md.GetString name

    let rec typeDefRef (h: TypeDefinitionHandle) =
        let td = md.GetTypeDefinition h
        let declaring = td.GetDeclaringType()

        if declaring.IsNil then
            ILTypeRef.Create(scopeRef, [], fullName td.Namespace td.Name)
        else
            let outer = typeDefRef declaring
            ILTypeRef.Create(scopeRef, outer.Enclosing @ [ outer.Name ], md.GetString td.Name)

    let rec typeRefRef (h: TypeReferenceHandle) =
        let tr = md.GetTypeReference h
        let scope = tr.ResolutionScope

        match scope.Kind with
        | HandleKind.TypeReference ->
            let outer = typeRefRef (TypeReferenceHandle.op_Explicit scope)
            ILTypeRef.Create(outer.Scope, outer.Enclosing @ [ outer.Name ], md.GetString tr.Name)
        | HandleKind.AssemblyReference ->
            let row =
                MetadataTokens.GetRowNumber(AssemblyReferenceHandle.op_Explicit scope: AssemblyReferenceHandle)

            ILTypeRef.Create(ILScopeRef.Assembly assemblyRefs[row - 1], [], fullName tr.Namespace tr.Name)
        | HandleKind.ModuleReference ->
            let moduleRef = md.GetModuleReference(ModuleReferenceHandle.op_Explicit scope)

            ILTypeRef.Create(
                ILScopeRef.Module(ILModuleRef.Create(md.GetString moduleRef.Name, true, None)),
                [],
                fullName tr.Namespace tr.Name
            )
        | _ -> ILTypeRef.Create(scopeRef, [], fullName tr.Namespace tr.Name)

    let named (tref: ILTypeRef) (rawKind: byte) =
        let spec = ILTypeSpec.Create(tref, [])
        // SignatureTypeKind.ValueType
        plain (
            if rawKind = 0x11uy then
                ILType.Value spec
            else
                ILType.Boxed spec
        )

    let types =
        { new ISignatureTypeProvider<SignatureType, unit> with
            member _.GetPrimitiveType code =
                plain (
                    match code with
                    | PrimitiveTypeCode.Void -> ILType.Void
                    | PrimitiveTypeCode.Boolean -> g.ilg.typ_Bool
                    | PrimitiveTypeCode.Char -> g.ilg.typ_Char
                    | PrimitiveTypeCode.SByte -> g.ilg.typ_SByte
                    | PrimitiveTypeCode.Byte -> g.ilg.typ_Byte
                    | PrimitiveTypeCode.Int16 -> g.ilg.typ_Int16
                    | PrimitiveTypeCode.UInt16 -> g.ilg.typ_UInt16
                    | PrimitiveTypeCode.Int32 -> g.ilg.typ_Int32
                    | PrimitiveTypeCode.UInt32 -> g.ilg.typ_UInt32
                    | PrimitiveTypeCode.Int64 -> g.ilg.typ_Int64
                    | PrimitiveTypeCode.UInt64 -> g.ilg.typ_UInt64
                    | PrimitiveTypeCode.Single -> g.ilg.typ_Single
                    | PrimitiveTypeCode.Double -> g.ilg.typ_Double
                    | PrimitiveTypeCode.String -> g.ilg.typ_String
                    | PrimitiveTypeCode.IntPtr -> g.ilg.typ_IntPtr
                    | PrimitiveTypeCode.UIntPtr -> g.ilg.typ_UIntPtr
                    | PrimitiveTypeCode.TypedReference -> g.ilg.typ_TypedReference
                    | _ -> g.ilg.typ_Object
                )

            member _.GetTypeFromDefinition(_, h, rawKind) = named (typeDefRef h) rawKind
            member _.GetTypeFromReference(_, h, rawKind) = named (typeRefRef h) rawKind

            member this.GetTypeFromSpecification(_, context, h, _) =
                (md.GetTypeSpecification h).DecodeSignature(this, context)

            member _.GetGenericInstantiation(generic, args) =
                let args = [ for a in args -> a.Type ]

                plain (
                    match generic.Type with
                    | ILType.Value spec -> ILType.Value(ILTypeSpec.Create(spec.TypeRef, args))
                    | ILType.Boxed spec -> ILType.Boxed(ILTypeSpec.Create(spec.TypeRef, args))
                    | t -> t
                )

            member _.GetSZArrayType element =
                plain (mkILArrTy (element.Type, ILArrayShape.SingleDimensional))

            member _.GetArrayType(element, shape) =
                plain (mkILArrTy (element.Type, ILArrayShape.FromRank shape.Rank))

            member _.GetByReferenceType element = plain (ILType.Byref element.Type)
            member _.GetPointerType element = plain (ILType.Ptr element.Type)
            member _.GetGenericTypeParameter(_, index) = plain (ILType.TypeVar(uint16 index))

            member _.GetGenericMethodParameter(_, index) =
                plain (ILType.TypeVar(uint16 (classTypars + index)))

            member _.GetFunctionPointerType _ = plain g.ilg.typ_IntPtr

            member _.GetModifiedType(modifier, unmodified, isRequired) =
                { unmodified with
                    Type = ILType.Modified(isRequired, modifier.Type.TypeRef, unmodified.Type)
                }

            member _.GetPinnedType element = { element with Pinned = true }
        }

    let signature =
        md.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(token &&& 0x00FFFFFF))

    [
        for local in signature.DecodeLocalSignature(types, ()) ->
            {
                Type = local.Type
                IsPinned = local.Pinned
                DebugInfo = None
            }
    ]

/// A method with its IL body changed by `f`.
let private mapILBody (f: ILMethodBody -> ILMethodBody) (md: ILMethodDef) =
    match md.Body with
    | MethodBody.IL body -> md.With(body = notlazy (MethodBody.IL(notlazy (f body.Value))))
    | _ -> md

/// IlxGen saw the frame's locals as the trailing parameters of `<>m0`. The debugger instead
/// needs them as the method's leading locals, in the frame's exact local signature: drop those
/// parameters, prepend the frame's locals, and retarget argument and local instructions.
let private parametersToFrameLocals (frameLocalSignature: ILLocals) (slots: int list) (md: ILMethodDef) =
    let ownParameters = md.Parameters.Length - slots.Length
    let shift = uint16 frameLocalSignature.Length
    let slotOf (i: uint16) = uint16 slots[int i - ownParameters]
    let isFrameLocal (i: uint16) = int i >= ownParameters

    let rewrite instr =
        match instr with
        | I_ldarg i when isFrameLocal i -> I_ldloc(slotOf i)
        | I_ldarga i when isFrameLocal i -> I_ldloca(slotOf i)
        | I_starg i when isFrameLocal i -> I_stloc(slotOf i)
        | I_ldloc i -> I_ldloc(i + shift)
        | I_ldloca i -> I_ldloca(i + shift)
        | I_stloc i -> I_stloc(i + shift)
        | instr -> instr

    let shiftLocals (body: ILMethodBody) =
        let code =
            { body.Code with
                Instrs = body.Code.Instrs |> Array.map rewrite
                Locals =
                    body.Code.Locals
                    |> List.map (fun info ->
                        { info with
                            DebugMappings =
                                info.DebugMappings
                                |> List.map (fun mapping ->
                                    { mapping with
                                        LocalIndex = mapping.LocalIndex + int shift
                                    })
                        })
            }

        { body with
            Locals = (frameLocalSignature |> List.map (fun l -> { l with DebugInfo = None })) @ body.Locals
            Code = code
        }

    (mapILBody shiftLocals md).With(parameters = List.take ownParameters md.Parameters)

/// Replaces the calls to field placeholders in a generated type (and its nested types, e.g. a
/// lambda's closure) with the field loads and stores they stand for. Until then the fields of
/// compiler-generated classes stay out of the typed tree: those classes are not in their assembly's
/// F# signature, so the compiler could not import them to check the fields' accessibility. A call
/// takes the owner (and the value) and returns the value (or nothing), as the instruction does.
let rec private replaceFieldPlaceholders (fields: Collections.Generic.IReadOnlyDictionary<string, ILInstr>) (td: ILTypeDef) =
    let replace instr =
        match instr with
        | I_call(_, mspec, _) when mspec.MethodRef.DeclaringTypeRef.Name = QueryTypeName ->
            match fields.TryGetValue mspec.Name with
            | true, field -> field
            | _ -> instr
        | _ -> instr

    let methods =
        td.Methods.AsList()
        |> List.map (mapILBody (fun body ->
            { body with
                Code = { body.Code with Instrs = Array.map replace body.Code.Instrs }
            }))

    td.With(
        methods = mkILMethods methods,
        nestedTypes = mkILTypeDefs (td.NestedTypes.AsList() |> List.map (replaceFieldPlaceholders fields))
    )

/// The placeholder of `GetVariableAddress<T>` in the typed tree: a generic method of FSharp.Core's
/// `Operators` module, which `replaceVariableAddresses` turns into the debugger's intrinsic once code
/// is generated. The intrinsics' own type can't be in the typed tree: in a generic frame the
/// post-inference checks run again, and they import the declaring type of a generic IL call
/// (FS1108, as the session doesn't have the intrinsics assembly). An F# module is skipped there.
let private variableAddressPlaceholder = "<>GetVariableAddress"


/// The placeholder of a store to a field of an anonymous record, in the typed tree: a generic method
/// of FSharp.Core's `Operators` module, over the record's field types, which takes the record and
/// the value. The method's name ends with the field's name. `replaceAnonymousFieldStores` turns it
/// into the `stfld` once code is generated. Until then the anonymous record's class stays out of
/// field instructions: the optimizer imports the declaring type of a field it sees (to check for
/// protected fields), and the class is not an entity of its assembly's F# signature.
let private anonymousFieldStorePlaceholder = "<>StoreAnonymousField:"

/// Replaces the placeholders of anonymous record field stores with the stores. The record's type
/// is the first argument's, with the call's type arguments, and the field is of the type parameter
/// that the value's type names.
let rec private replaceAnonymousFieldStores (td: ILTypeDef) =
    let replace instr =
        match instr with
        | I_call(_, mspec, _) when mspec.Name.StartsWith anonymousFieldStorePlaceholder ->
            match mspec.MethodRef.ArgTypes with
            | [ recordType; ILType.TypeVar n ] ->
                let declaringType = mkILBoxedTy recordType.TypeRef mspec.GenericArgs
                let name = mspec.Name.Substring anonymousFieldStorePlaceholder.Length
                I_stfld(Aligned, Nonvolatile, mkILFieldSpecInTy (declaringType, name, ILType.TypeVar n))
            | _ -> instr
        | _ -> instr

    let methods =
        td.Methods.AsList()
        |> List.map (mapILBody (fun body ->
            { body with
                Code = { body.Code with Instrs = Array.map replace body.Code.Instrs }
            }))

    td.With(
        methods = mkILMethods methods,
        nestedTypes = mkILTypeDefs (td.NestedTypes.AsList() |> List.map replaceAnonymousFieldStores)
    )

/// Replaces the placeholders of `GetVariableAddress<T>` with calls to the debugger's intrinsic.
let rec private replaceVariableAddresses (intrinsics: ILType) (td: ILTypeDef) =
    let replace instr =
        match instr with
        | I_call(tail, mspec, varargs) when mspec.Name = variableAddressPlaceholder ->
            let placeholder = mspec.MethodRef

            let methodRef =
                mkILMethRef (intrinsics.TypeRef, ILCallingConv.Static, "GetVariableAddress", 1, placeholder.ArgTypes, placeholder.ReturnType)

            I_call(tail, mkILMethSpecForMethRefInTy (methodRef, intrinsics, mspec.GenericArgs), varargs)
        | _ -> instr

    let methods =
        td.Methods.AsList()
        |> List.map (mapILBody (fun body ->
            { body with
                Code = { body.Code with Instrs = Array.map replace body.Code.Instrs }
            }))

    td.With(
        methods = mkILMethods methods,
        nestedTypes = mkILTypeDefs (td.NestedTypes.AsList() |> List.map (replaceVariableAddresses intrinsics))
    )

/// `IgnoresAccessChecksToAttribute` (defined in the query assembly, as the runtime expects) applied
/// for the debuggee's assemblies. The debugger's IL interpreter ignores accessibility; this lets
/// CoreCLR do the same when the query assembly runs as ordinary code (func-eval of lambdas, tests).
let private ignoresAccessChecksTo (g: TcGlobals.TcGlobals) (assemblyNames: string list) =
    let name = "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute"
    let typeRef = mkILTyRef (ILScopeRef.Local, name)
    let ty = mkILNonGenericBoxedTy typeRef

    let ctor =
        mkILSimpleStorageCtor (
            Some g.ilg.typ_Attribute.TypeSpec,
            ty,
            [ mkILParamNamed ("assemblyName", g.ilg.typ_String) ],
            [],
            ILMemberAccess.Public,
            None,
            None
        )

    let typeDef =
        (mkILSimpleClass
            g.ilg
            (name,
             ILTypeDefAccess.Public,
             mkILMethods [ ctor ],
             emptyILFields,
             emptyILTypeDefs,
             emptyILProperties,
             emptyILEvents,
             emptyILCustomAttrs,
             ILTypeInit.BeforeField))
            .With(extends = notlazy (Some g.ilg.typ_Attribute))

    let attributes =
        assemblyNames
        |> List.map (fun n -> mkILCustomAttribute (typeRef, [ g.ilg.typ_String ], [ ILAttribElem.String(Some n) ], []))

    typeDef, attributes

/// The token of a method's local signature, read from its body in a full image (0 when it has none).
let private localSignatureTokenOf (image: byte[]) (methodToken: int) =
    readPEImage image (fun pe ->
        let md = pe.GetMetadataReader()
        let methodDef = md.GetMethodDefinition(MetadataTypes.methodHandle methodToken)

        if methodDef.RelativeVirtualAddress = 0 then
            0
        else
            let body = pe.GetMethodBody methodDef.RelativeVirtualAddress

            if body.LocalSignature.IsNil then
                0
            else
                MetadataTokens.GetToken(StandaloneSignatureHandle.op_Implicit body.LocalSignature: EntityHandle))

/// Operand sizes of the IL instructions by opcode (-1 for `switch`, whose operand gives its own size).
let private operandSizes =
    lazy
        (let sizes = Collections.Generic.Dictionary<int, int>()

         for field in typeof<Reflection.Emit.OpCodes>.GetFields() do
             match field.GetValue null with
             | :? Reflection.Emit.OpCode as op ->
                 sizes[int (uint16 op.Value)] <-
                     match op.OperandType with
                     | Reflection.Emit.OperandType.InlineNone -> 0
                     | Reflection.Emit.OperandType.ShortInlineBrTarget
                     | Reflection.Emit.OperandType.ShortInlineI
                     | Reflection.Emit.OperandType.ShortInlineVar -> 1
                     | Reflection.Emit.OperandType.InlineVar -> 2
                     | Reflection.Emit.OperandType.InlineI8
                     | Reflection.Emit.OperandType.InlineR -> 8
                     | Reflection.Emit.OperandType.InlineSwitch -> -1
                     | _ -> 4
             | _ -> ()

         sizes)

/// Where a method stores to the instance fields of its own type: each field's name with the IL
/// offsets of its first and last `stfld`. `il` is the method's code. In the `MoveNext` of a
/// resumable state machine these delimit the scope of a hoisted variable: it is stored where it is
/// bound, and cleared where its scope ends (LowerStateMachines, `RepresentBindingAsStateVar`).
/// `md` is used only while this runs.
let private fieldStores (md: MetadataReader) (methodToken: int) (il: byte[]) : Map<string, int * int> =
    let declaring =
        md.GetMethodDefinition(MetadataTypes.methodHandle methodToken).GetDeclaringType()

    // A generic type's own fields are named through an instantiation of it (a TypeSpec).
    let isDeclaring (parent: EntityHandle) =
        match parent.Kind with
        | HandleKind.TypeDefinition -> TypeDefinitionHandle.op_Explicit parent = declaring
        | HandleKind.TypeSpecification ->
            let mutable blob =
                md.GetBlobReader(md.GetTypeSpecification(TypeSpecificationHandle.op_Explicit parent).Signature)

            // GENERICINST (CLASS|VALUETYPE) TypeDefOrRef ...
            if blob.ReadSignatureTypeCode() = SignatureTypeCode.GenericTypeInstance then
                blob.ReadSignatureTypeCode() |> ignore
                let h = blob.ReadTypeHandle()
                h.Kind = HandleKind.TypeDefinition && TypeDefinitionHandle.op_Explicit h = declaring
            else
                false
        | _ -> false

    let fieldName (token: int) =
        let handle = MetadataTokens.EntityHandle token

        match handle.Kind with
        | HandleKind.FieldDefinition ->
            let field = md.GetFieldDefinition(FieldDefinitionHandle.op_Explicit handle)
            if field.GetDeclaringType() = declaring then Some(md.GetString field.Name) else None
        | HandleKind.MemberReference ->
            let reference = md.GetMemberReference(MemberReferenceHandle.op_Explicit handle)
            if isDeclaring reference.Parent then Some(md.GetString reference.Name) else None
        | _ -> None

    let stfld = int (uint16 Reflection.Emit.OpCodes.Stfld.Value)
    let mutable stores = Map.empty
    let mutable i = 0

    while i < il.Length do
        let offset = i

        let code =
            if il[i] = 0xFEuy && i + 1 < il.Length then
                i <- i + 2
                0xFE00 ||| int il[i - 1]
            else
                i <- i + 1
                int il[i - 1]

        match operandSizes.Value.TryGetValue code with
        | true, -1 when i + 4 <= il.Length && BitConverter.ToInt32(il, i) >= 0 -> i <- i + 4 + 4 * BitConverter.ToInt32(il, i)
        | true, size when size >= 0 ->
            if code = stfld && i + 4 <= il.Length then
                match fieldName (BitConverter.ToInt32(il, i)) with
                | Some name ->
                    let first =
                        match stores.TryFind name with
                        | Some(first, _) -> first
                        | None -> offset

                    stores <- stores.Add(name, (first, offset))
                | None -> ()

            i <- i + size
        // Not IL this reads: stop with what was found.
        | _ -> i <- il.Length

    stores

/// The options of the IL writer for a query assembly.
let private writerOptions ilg checksumAlgorithm pathMap : FSharp.Compiler.AbstractIL.ILBinaryWriter.options =
    {
        ilg = ilg
        outfile = QueryTypeName + ".dll"
        pdbfile = None
        emitTailcalls = false
        deterministic = true
        portablePDB = false
        embeddedPDB = false
        embedAllSource = false
        embedSourceList = []
        allGivenSources = []
        sourceLink = ""
        checksumAlgorithm = checksumAlgorithm
        signer = None
        dumpDebugInfo = false
        referenceAssemblyOnly = false
        referenceAssemblyAttribOpt = None
        referenceAssemblySignatureHash = None
        pathMap = pathMap
        moduleCustomDebugInfoRows = []
        methodCustomDebugInfoRows = Map.empty
    }

/// A new compiler configuration, before the references and the settings of a session.
let private newTcConfigBuilder binariesDir =
    TcConfigBuilder.CreateNew(
        SimulatedMSBuildReferenceResolver.getResolver (),
        defaultFSharpBinariesDir = binariesDir,
        reduceMemoryUsage = ReduceMemoryFlag.Yes,
        implicitIncludeDir = Directory.GetCurrentDirectory(),
        isInteractive = false,
        isInvalidationSupported = false,
        defaultCopyFSharpCore = CopyFSharpCoreFlag.No,
        tryGetMetadataSnapshot = (fun _ -> None),
        sdkDirOverride = None,
        rangeForErrors = range0
    )

/// The warm-up expression: a closure and FSharp.Core functions, so that optimization and code
/// generation run through more of the compiler.
let private warmUpExpression = "[ 0 ] |> List.map (fun i -> i + 1) |> List.sum"

/// Parses the warm-up expression as a query, for the JIT. The parser needs no imports, so this can
/// run while a session imports (docs/DESIGN.md §6.9).
let private warmUpParser () =
    let tcConfig = TcConfig.Create(newTcConfigBuilder AppContext.BaseDirectory, validate = false)

    withDiagnostics BuildPhase.Parse (fun () ->
        ParseOneInputSourceText(
            tcConfig,
            LexResourceManager(),
            queryFileName,
            (true, true),
            DiagnosticsThreadStatics.DiagnosticsLogger,
            SourceText.ofString (querySource [ warmUpExpression ])
        ))
    |> Result.isOk

/// Writes a small assembly, for the JIT. The IL writer needs no imports, so this can run while a
/// session imports.
let private warmUpWriter () =
    let scope (t: Type) =
        ILScopeRef.Assembly(ILAssemblyRef.FromAssemblyName(t.Assembly.GetName()))

    let ilg = mkILGlobals (scope typeof<obj>, [], scope typeof<unit>)

    let body =
        mkMethodBody (false, [], 2, nonBranchingInstrsToCode [ I_ldarg 0us; mkLdcInt32 1; AI_add; I_ret ], None, None)

    let methodDef =
        mkILNonGenericStaticMethod (
            QueryMethodName,
            ILMemberAccess.Public,
            [ mkILParamNamed ("x", ilg.typ_Int32) ],
            mkILReturn ilg.typ_Int32,
            body
        )

    let typeDef =
        mkILSimpleClass
            ilg
            (QueryTypeName,
             ILTypeDefAccess.Public,
             mkILMethods [ methodDef ],
             mkILFields [],
             emptyILTypeDefs,
             mkILProperties [],
             mkILEvents [],
             emptyILCustomAttrs,
             ILTypeInit.BeforeField)

    let ilModule =
        mkILSimpleModule
            QueryTypeName
            (QueryTypeName + ".dll")
            true
            (4, 0)
            false
            (mkILTypeDefs [ typeDef ])
            None
            None
            0x0
            (mkILExportedTypes [])
            ""

    let options = writerOptions ilg AbstractIL.ILPdbWriter.HashAlgorithm.Sha256 Internal.Utilities.PathMap.empty
    (fst (WriteILBinaryInMemory(options, ilModule, id))).Length > 0

/// The core library the queries reference, as the debuggee's runtime has it: System.Runtime on .NET
/// (Core), mscorlib on .NET Framework. A .NET Framework process doesn't load the System.Runtime facade,
/// so a query referencing it can't run there.
let private primaryAssemblyOf (modules: DebuggeeModule list) =
    let has name =
        modules
        |> List.exists (fun m -> String.Equals(Path.GetFileName m.FileName, name, StringComparison.OrdinalIgnoreCase))

    if not (has "System.Private.CoreLib.dll") && has "mscorlib.dll" then
        PrimaryAssembly.Mscorlib
    else
        PrimaryAssembly.System_Runtime

/// The debuggee's modules as files for the compiler, served from memory. The compiler reads every
/// assembly through its FileSystem, which this compiler copy has to itself. Each session's modules
/// are files under a directory of their own, as sessions may see different contents at one path;
/// the directory doesn't exist, and other paths go to the disk.
[<Sealed>]
type private DebuggeeFileSystem() =
    inherit FSharp.Compiler.IO.DefaultFileSystem()

    static let instance =
        lazy
            (let fs = DebuggeeFileSystem()
             FSharp.Compiler.IO.FileSystemAutoOpens.FileSystem <- fs
             fs)

    // FCS reads a file once more when it is no longer cached: the time keeps cached copies valid.
    static let writeTime = DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)

    let files = System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<byte[]>>(StringComparer.OrdinalIgnoreCase)
    let mutable sessions = 0

    /// The file system, installed as the compiler's on first use.
    static member Instance = instance.Value

    /// Adds a session's modules, under a new directory, and returns their paths in the same order.
    member _.Add(modules: (string * Lazy<byte[]>) list) =
        let n = Threading.Interlocked.Increment &sessions
        let root = Path.Combine(Path.GetTempPath(), "FSharpExpressionEvaluator", $"session{n}")

        modules
        |> List.map (fun (path: string, contents) ->
            // The debuggee's path, made relative: `C:\app\a.dll` is `<root>\C\app\a.dll`.
            let file = Path.Combine(root, path.Replace(":", "").TrimStart('\\', '/'))
            files[file] <- contents
            file)

    member _.Remove(paths: string list) =
        for path in paths do
            files.TryRemove path |> ignore

    override _.FileExistsShim path =
        files.ContainsKey path || base.FileExistsShim path

    override _.OpenFileForReadShim(path, ?useMemoryMappedFile, ?shouldShadowCopy) =
        match files.TryGetValue path with
        | true, contents -> new MemoryStream(contents.Value, false) :> Stream
        | _ -> base.OpenFileForReadShim(path, ?useMemoryMappedFile = useMemoryMappedFile, ?shouldShadowCopy = shouldShadowCopy)

    override _.GetLastWriteTimeShim path =
        if files.ContainsKey path then writeTime else base.GetLastWriteTimeShim path

/// An instance field that reads as a variable of the query, read from an owner object.
type private FieldVariable =
    {
        FieldName: string

        /// The compiler marked the field as its own (CompilerGeneratedAttribute).
        IsCompilerGenerated: bool
        FieldILType: ILType
        FieldType: TType
        ReadField: range -> Expr
        WriteField: range -> Expr -> Expr
    }

/// A variable of the query that `bindFrameValues` replaces by reads (and writes) of what it
/// stands for: a field of `this`, a ref cell's contents, an alias, a shadowed variable.
type private ReplacedVariable =
    {
        Var: Val
        Read: range -> Expr
        /// None for variables an assignment can't target.
        Write: (range -> Expr -> Expr) option
    }

[<Sealed>]
type EvaluationSession
    (
        tcConfig: TcConfig,
        tcGlobals: TcGlobals.TcGlobals,
        tcImports: TcImports,
        modules: Map<string, DebuggeeImage>,
        files: string list
    ) =

    let ctok = AssumeCompilationThreadWithoutEvidence()
    let lexResourceManager = LexResourceManager()
    let amap = tcImports.GetImportMap()

    /// The F# view of an imported assembly.
    let tryCcuOf (scope: ILScopeRef) =
        tcImports.GetImportedAssemblies()
        |> List.tryFind (fun a -> a.ILScopeRef = scope)
        |> Option.map _.FSharpViewOfMetadata

    /// A frame's method: its assembly, the assembly's F# view and IL module, and the method with
    /// the type definitions enclosing it, outermost first. None when the method is not found.
    let tryFrameMethod (assemblyName: string) (methodToken: int) =
        let dllInfo = tcImports.FindDllInfo(ctok, range0, assemblyName)

        match tryCcuOf dllInfo.ILScopeRef, dllInfo.RawMetadata.TryGetILModuleDef() with
        | Some ccu, Some ilModule ->
            tryFindMethod ilModule methodToken
            |> Option.map (fun (enclosing, methodDef) -> dllInfo, ccu, ilModule, enclosing, methodDef)
        | _ -> None

    // Call stack type names by frame method: the frame decoder asks for every frame it names.
    let signatureTypeNames =
        Collections.Concurrent.ConcurrentDictionary<string * int, string option list * string option>()

    let mutable compiles = 0

    interface IDisposable with
        member _.Dispose() =
            DebuggeeFileSystem.Instance.Remove files

    static member Create(modules: DebuggeeModule list) =
        let images =
            modules
            |> List.map (fun m ->
                m,
                lazy
                    (match m.Image with
                     | DebuggeeImage.PE image -> image
                     | DebuggeeImage.Metadata(metadata, resources) ->
                         Phases.time "PE images" (fun () -> metadataOnlyImage metadata resources)))

        // One module that the compiler can't import fails the whole import. An F# assembly that is
        // not loaded is such a module: the debugger gives its metadata only, without the F#
        // signature data it lists, and the compiler reads that data. An optional module that lacks
        // F# resources is left out. If the import fails all the same, it is done again without
        // any optional module.
        let lacksFSharpResources (m: DebuggeeModule) =
            match m.Image with
            | DebuggeeImage.PE _ -> false
            | DebuggeeImage.Metadata(metadata, resources) ->
                try
                    readMetadataBytes metadata (fun md ->
                        MetadataTypes.embeddedResources md
                        |> List.exists (fun (name, offset) ->
                            name.StartsWith "FSharp" && not (resources |> List.exists (fun (o, _) -> o = offset))))
                with _ ->
                    // Not metadata at all: the compiler ignores such a file.
                    false

        let images =
            images
            |> List.filter (fun (m, _) ->
                if m.IsOptional && lacksFSharpResources m then
                    Log.write "EE" $"{Path.GetFileName m.FileName} left out of the session: its F# resources are not available"
                    false
                else
                    true)

        try
            EvaluationSession.Build images
        with e when images |> List.exists (fun (m, _) -> m.IsOptional) ->
            Log.exn "EE" "Session with the optional modules" e
            EvaluationSession.Build(images |> List.filter (fun (m, _) -> not m.IsOptional))

    static member private Build(images: (DebuggeeModule * Lazy<byte[]>) list) =
        let modules = images |> List.map fst
        let files = DebuggeeFileSystem.Instance.Add [ for m, image in images -> m.FileName, image ]

        let fsharpCore =
            files
            |> List.tryFind (fun file -> String.Equals(Path.GetFileName file, "FSharp.Core.dll", StringComparison.OrdinalIgnoreCase))

        let binariesDir =
            match fsharpCore with
            | Some file ->
                Path.GetDirectoryName file
                |> Option.ofObj
                |> Option.defaultValue AppContext.BaseDirectory
            | None -> AppContext.BaseDirectory

        let tcConfigB = newTcConfigBuilder binariesDir

        // Compile against exactly what the debuggee has loaded: implementation assemblies, no SDK packs.
        tcConfigB.implicitlyReferenceDotNetAssemblies <- false
        tcConfigB.implicitlyResolveAssemblies <- false
        tcConfigB.SetUseSdkRefs false
        tcConfigB.primaryAssembly <- primaryAssemblyOf modules
        tcConfigB.target <- CompilerTarget.Dll
        tcConfigB.debuginfo <- false
        tcConfigB.emitTailcalls <- false
        // A query is one small module: nothing to gain from generating its code in parallel.
        tcConfigB.parallelIlxGen <- false

        tcConfigB.optSettings <-
            { tcConfigB.optSettings with
                jitOptUser = Some false
                localOptUser = Some false
            }

        for file in files do
            tcConfigB.AddReferencedAssemblyByPath(range0, file)

        let tcConfig = Phases.time "TcConfig" (fun () -> TcConfig.Create(tcConfigB, validate = false))
        let tcConfigP = TcConfigProvider.Constant tcConfig

        let tcGlobals, tcImports =
            try
                // As TcImports.BuildTcImports, with a time for each step.
                let frameworkDLLs, nonFrameworkReferences, knownUnresolved =
                    Phases.time "resolve" (fun () -> TcAssemblyResolutions.SplitNonFoundationalResolutions tcConfig)

                let tcGlobals, frameworkTcImports =
                    Phases.time "framework imports" (fun () ->
                        TcImports.BuildFrameworkTcImports(tcConfigP, frameworkDLLs, nonFrameworkReferences)
                        |> Async.RunSynchronouslyImmediate)

                let tcImports =
                    Phases.time "other imports" (fun () ->
                        TcImports.BuildNonFrameworkTcImports(
                            tcConfigP,
                            frameworkTcImports,
                            nonFrameworkReferences,
                            knownUnresolved,
                            new DependencyProvider()
                        )
                        |> Async.RunSynchronouslyImmediate)

                tcGlobals, tcImports
            with _ ->
                DebuggeeFileSystem.Instance.Remove files
                reraise ()

        new EvaluationSession(
            tcConfig,
            tcGlobals,
            tcImports,
            List.zip files modules |> List.map (fun (file, m) -> file, m.Image) |> Map.ofList,
            files
        )

    /// Compiles the user's text with ref cells read as their contents, or else as ref cells
    /// (`cell.Value`, `!cell`). An assignment is also tried with the parameters' IL types, so that
    /// editing `d: float<m>` to `5.0` works as it does for a local. The errors are those of the first.
    member private this.CompileText(frame: FrameContext, text: string, localsAsParameters: bool, assigning: bool) =
        let compile (refCellsAsContents, fsharpParameterTypes) =
            this.Compile(
                frame,
                QueryRequest.Expression text,
                localsAsParameters,
                assigning,
                refCellsAsContents,
                fsharpParameterTypes
            )

        let retries = [ false, true; if assigning then true, false ]

        match compile (true, true) with
        | Error _ as first ->
            retries
            |> List.tryPick (fun attempt ->
                match compile attempt with
                | Ok _ as result -> Some result
                | Error _ -> None)
            |> Option.defaultValue first
        | result -> result

    member this.CompileExpression(frame: FrameContext, text: string, ?localsAsParameters: bool) =
        let text, formatSpecifiers = splitFormatSpecifiers text

        this.CompileText(frame, text, defaultArg localsAsParameters false, false)
        |> Result.map (compiledExpression formatSpecifiers)

    member this.CompileStatement(frame: FrameContext, text: string, ?localsAsParameters: bool) =
        let localsAsParameters = defaultArg localsAsParameters false

        match tryDeclaration text with
        | None -> this.CompileExpression(frame, text, localsAsParameters)
        | Some declaration ->
            let compile refCellsAsContents =
                this.Compile(frame, QueryRequest.Declaration declaration, localsAsParameters, false, refCellsAsContents, true)

            match compile true with
            | Ok _ as declared -> declared |> Result.map (compiledExpression [])
            | Error declarationErrors ->
                match compile false with
                | Ok _ as declared -> declared |> Result.map (compiledExpression [])
                | Error _ ->
                    // `let x = 1 in x + 1` is an expression; otherwise the declaration's errors.
                    match this.CompileExpression(frame, text, localsAsParameters) with
                    | Ok _ as compiled -> compiled
                    | Error _ -> Result.Error declarationErrors

    member this.CompileAssignment(frame: FrameContext, target: string, value: string, ?localsAsParameters: bool) =
        let text = $"{target} <- (\n{value}\n)"
        let localsAsParameters = defaultArg localsAsParameters false

        match this.CompileText(frame, text, localsAsParameters, true) with
        // F# can't assign a field of an anonymous record (FS0799): the store is made after checking.
        | Result.Error diagnostics as first when diagnostics |> List.exists (fun d -> d.Number = 799) ->
            let store refCellsAsContents =
                this.Compile(frame, QueryRequest.AnonymousFieldStore(target, value), localsAsParameters, true, refCellsAsContents, true)

            match store true with
            | Ok _ as stored -> stored
            | Result.Error storeErrors ->
                match store false with
                | Ok _ as stored -> stored
                // The target is a field of an anonymous record, and the value is wrong (FS0001):
                // those errors. Otherwise it is not such a field: the assignment's own errors.
                | Result.Error _ when storeErrors |> List.forall (fun d -> d.Number <> 799) -> Result.Error storeErrors
                | Result.Error _ -> first
        | result -> result
        |> Result.map (compiledExpression [])

    member this.CompileLocals(frame: FrameContext, argumentsOnly: bool, ?localsAsParameters: bool) =
        let compile frame rows =
            let listed = ResizeArray()

            let compiled =
                this.Compile(
                    frame,
                    QueryRequest.Locals(argumentsOnly, rows, listed),
                    defaultArg localsAsParameters false,
                    false,
                    true,
                    true
                )

            compiled, List.ofSeq listed

        // The PDB's opens can name namespaces of assemblies the debuggee has not loaded. Then all
        // variables fail, and the query is compiled again without the opens: the usual case, so it
        // comes before the variables alone.
        let frame, first =
            match compile frame None with
            | Result.Error _, _ when not frame.Opens.IsEmpty ->
                let withoutOpens = { frame with Opens = [] }
                withoutOpens, compile withoutOpens None
            | first -> frame, first

        // One variable that doesn't compile fails the query of all of them. Then each one is
        // compiled alone, and those that fail are left out and logged (only on this path: the query
        // of all of them is one compilation). When all fail alone, the error stays.
        let compile = compile frame

        let compiled =
            match first with
            | Result.Error diagnostics, listed when not listed.IsEmpty ->
                let failing =
                    listed
                    |> List.choose (fun name ->
                        match compile (Some(Set.singleton name)) with
                        | Result.Error errors, _ -> Some(name, errors)
                        | Result.Ok _, _ -> None)

                if failing.IsEmpty || failing.Length = listed.Length then
                    Result.Error diagnostics
                else
                    for name, errors in failing do
                        let error =
                            match errors with
                            | d :: _ -> $"error FS{d.Number:D4}: {d.Message}"
                            | [] -> "an error without diagnostics"

                        Log.write "EE" $"Locals: '{name}' left out: {error}"

                    fst (compile (Some(set listed - set (List.map fst failing))))
            | compiled, _ -> compiled

        compiled
        |> Result.map (fun (assembly, queries) ->
            {
                Assembly = assembly
                TypeName = QueryTypeName
                Locals =
                    queries
                    |> List.map (fun q ->
                        {
                            Name = q.Name
                            // As F# names it: in double backticks when it isn't an identifier
                            // (`the sum`, `type`, `x (shadowed)`).
                            FullName = if q.Shadowed then $"``{q.Name}``" else PrettyNaming.NormalizeIdentifierBackticks q.Name
                            MethodName = q.MethodName
                            ResultType = q.ResultType
                            FSharpType = q.FSharpType
                            ReadOnlyResult = q.ReadOnlyResult
                            CompilerGenerated = q.CompilerGenerated
                        })
            })

    member _.CompileCount = compiles

    member _.SignatureTypeNames(assemblyName: string, methodToken: int) =
        signatureTypeNames.GetOrAdd(
            (assemblyName, methodToken),
            fun _ ->
                let g = tcGlobals

                try
                    match tryFrameMethod assemblyName methodToken with
                    | Some(dllInfo, ccu, _, enclosing, methodDef) ->
                        let entities = fsharpEntities ccu enclosing

                        match tryFrameValue g amap dllInfo.ILScopeRef entities enclosing methodDef with
                        | Some(_, parameterTypes, returnType) ->
                            // Named as in the frame's scope: FSharp.Core's namespaces and the frame's
                            // enclosing modules are open.
                            let fsharpCore =
                                [ "Core"; "Collections"; "Control" ]
                                |> List.fold (fun (denv: DisplayEnv) ns -> denv.AddOpenPath [ "Microsoft"; "FSharp"; ns ]) (DisplayEnv.Empty g)

                            let denv =
                                (fsharpCore, entities @ startupCodeModules ccu enclosing)
                                ||> List.fold (fun denv e ->
                                    if e.IsModuleOrNamespace then
                                        denv.AddOpenPath(e.CompilationPath.MangledPath @ [ e.LogicalName ])
                                    else
                                        denv)

                            // A type with type variables is left to the frame decoder, which names the
                            // frame's actual type arguments.
                            let name ty =
                                if (freeInType CollectTypars ty).FreeTypars.IsEmpty then
                                    fsharpTypeName g denv ty
                                else
                                    None

                            parameterTypes |> List.map name, returnType |> Option.bind name
                        | None -> [], None
                    | None -> [], None
                with e ->
                    // Cached like a result: the call stack keeps its IL type names for this method.
                    Log.exn "EE" $"F# signature types of 0x{methodToken:X8} in '{assemblyName}'" e
                    [], None
        )

    member this.WarmUp(frame: FrameContext) =
        try
            let expression, expressionTimes =
                Phases.record (fun () -> this.CompileExpression(frame, warmUpExpression))

            let locals, localsTimes = Phases.record (fun () -> this.CompileLocals(frame, false))
            Log.write "EE" $"warm-up queries: expression {expressionTimes}, Locals {localsTimes}"
            Result.isOk expression && Result.isOk locals
        with _ ->
            false

    /// A frame of a method as far as it is known without the debugger: no locals, opens or aliases.
    static member MethodFrame(assemblyName: string, methodToken: int) =
        {
            AssemblyName = assemblyName
            MethodToken = methodToken
            LocalSignatureToken = 0
            Opens = []
            Locals = []
            ILOffset = 0
            MethodIL = [||]
            Aliases = []
            IntrinsicsAssembly = ""
        }

    static member WarmUpCompiler() =
        let sw = Diagnostics.Stopwatch.StartNew()

        // Beside the imports and the queries, on other threads: the parser and the IL writer need
        // no imports. The JIT compiles each method once, for all threads.
        let beside (name: string) (warmUp: unit -> bool) =
            Threading.Tasks.Task.Run(fun () ->
                let sw = Diagnostics.Stopwatch.StartNew()

                let ok =
                    try
                        warmUp ()
                    with e ->
                        Log.exn "EE" $"compiler warm-up: {name}" e
                        false

                name, ok, sw.ElapsedMilliseconds)

        let besides = [ beside "parser" warmUpParser; beside "IL writer" warmUpWriter ]
        let fsharpCore = typeof<unit>.Assembly.Location
        let runtimeDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)

        let metadata (image: byte[]) =
            (new PEReader(ImmutableArray.Create<byte>(image))).GetMetadataReader()

        // The runtime's assemblies by simple name, each with its type forwarders.
        let runtime = Collections.Generic.Dictionary<string, (string * byte[] * Map<string * string, string>) option>()

        let runtimeAssembly name =
            match runtime.TryGetValue name with
            | true, a -> a
            | _ ->
                let path = Path.Combine(runtimeDir, name + ".dll")

                let a =
                    if File.Exists path then
                        let image = File.ReadAllBytes path
                        let md = metadata image

                        let forwarders =
                            Map.ofList
                                [
                                    for h in md.ExportedTypes do
                                        let t = md.GetExportedType h

                                        if t.IsForwarder && t.Implementation.Kind = HandleKind.AssemblyReference then
                                            let target = md.GetAssemblyReference(AssemblyReferenceHandle.op_Explicit t.Implementation)
                                            (md.GetString t.Namespace, md.GetString t.Name), md.GetString target.Name
                                ]

                        Some(path, image, forwarders)
                    else
                        None

                runtime[name] <- a
                a

        // The assemblies FSharp.Core's types are in: those it references, and the ones they forward
        // its types to (netstandard to mscorlib, System, System.Numerics on .NET Framework;
        // netstandard to System.Runtime and others, then System.Private.CoreLib, on .NET). Not the
        // whole runtime, whose imports would take as long as the debuggee's.
        let needed = Collections.Generic.HashSet<string>()

        let rec resolve name typeName =
            match runtimeAssembly name with
            | Some(_, _, forwarders) ->
                needed.Add name |> ignore

                match forwarders.TryFind typeName with
                | Some target -> resolve target typeName
                | None -> ()
            | None -> ()

        let fsharpCoreImage = File.ReadAllBytes fsharpCore
        let md = metadata fsharpCoreImage

        for h in md.TypeReferences do
            let t = md.GetTypeReference h

            if t.ResolutionScope.Kind = HandleKind.AssemblyReference then
                let scope = md.GetAssemblyReference(AssemblyReferenceHandle.op_Explicit t.ResolutionScope)
                resolve (md.GetString scope.Name) (md.GetString t.Namespace, md.GetString t.Name)

        let modules =
            {
                FileName = fsharpCore
                Image = DebuggeeImage.PE fsharpCoreImage
                IsOptional = false
            }
            :: [
                for name in needed do
                    match runtime[name] with
                    | Some(path, image, _) ->
                        {
                            FileName = path
                            Image = DebuggeeImage.PE image
                            IsOptional = false
                        }
                    | None -> ()
            ]

        // A frame of `String.length`: a module function with a parameter, not generic.
        let token =
            md.MethodDefinitions
            |> Seq.find (fun h ->
                let method = md.GetMethodDefinition h
                let declaring = md.GetTypeDefinition(method.GetDeclaringType())
                md.GetString method.Name = "Length" && md.GetString declaring.Name = "StringModule")
            |> fun h -> MetadataTokens.GetToken(EntityHandle.op_Implicit h)

        let read = sw.ElapsedMilliseconds
        let session, createTimes = Phases.record (fun () -> EvaluationSession.Create modules)
        use session = session
        Log.write "EE" $"compiler warm-up: {modules.Length} modules read in {read} ms, Create {createTimes}"
        let compiled = session.WarmUp(EvaluationSession.MethodFrame("FSharp.Core", token))
        let besides = [ for task in besides -> task.Result ]
        let text = besides |> List.map (fun (name, ok, ms) -> $"{name} {ms} ms ({ok})") |> String.concat ", "
        Log.write "EE" $"compiler warm-up beside the imports: {text}"
        modules.Length, compiled && besides |> List.forall (fun (_, ok, _) -> ok)

    member private _.Compile
        (
            frame: FrameContext,
            request: QueryRequest,
            localsAsParameters: bool,
            assigning: bool,
            refCellsAsContents: bool,
            fsharpParameterTypes: bool
        ) =
        Threading.Interlocked.Increment &compiles |> ignore
        let g = tcGlobals
        let m = range0

        // An expression can't name a variable without a name, and the Locals window can't list it
        // (its full name would be null): the debugger can give an alias without a full name.
        let frame =
            { frame with
                Aliases = frame.Aliases |> List.filter (fun a -> not (String.IsNullOrEmpty a.Name))
                Locals = frame.Locals |> List.filter (fun l -> not (String.IsNullOrEmpty l.Name))
            }

        let text =
            match request with
            | QueryRequest.Expression text -> text.Replace("\r\n", "\n")
            | QueryRequest.Declaration declaration -> declaration.Value.Replace("\r\n", "\n")
            | QueryRequest.Locals _ -> ""
            | QueryRequest.AnonymousFieldStore(target, value) -> $"[ ({target}); (\n{value}\n) ]".Replace("\r\n", "\n")

        let quoted, origins = quoteDollarNames text

        // Ranges of diagnostics are given in the user's text, as far as they fall in it.
        let inExpression (diagnostics: EvaluationDiagnostic list) =
            match request with
            | QueryRequest.Expression _
            | QueryRequest.Declaration _ ->
                diagnostics
                |> List.map (fun d ->
                    { d with
                        Range = d.Range |> Option.bind (rangeInExpression text quoted origins)
                    })
            | QueryRequest.Locals _
            | QueryRequest.AnonymousFieldStore _ -> diagnostics |> List.map (fun d -> { d with Range = None })

        result {
            // The frame's method and the F# entities enclosing it.
            let! dllInfo, ccu, ilModule, enclosing, methodDef =
                withDiagnostics BuildPhase.TypeCheck (fun () ->
                    match tryFrameMethod frame.AssemblyName frame.MethodToken with
                    | Some frameMethod -> frameMethod
                    | None -> failwith $"Method 0x{frame.MethodToken:X8} not found in '{frame.AssemblyName}'")

            let entities = fsharpEntities ccu enclosing

            // The modules whose values the frame sees unqualified, and whose private ones it can access.
            let scopeEntities = entities @ startupCodeModules ccu enclosing

            // Opens: enclosing namespace and modules (their values are in scope unqualified), then the PDB's.
            let opens =
                [
                    for e in scopeEntities do
                        if
                            e.IsModuleOrNamespace
                            && not (EntityHasWellKnownAttribute g WellKnownEntityAttributes.RequireQualifiedAccessAttribute e)
                        then
                            sourcePath e
                    for o in frame.Opens do
                        List.ofArray (o.Split '.')
                ]
                |> List.distinct

            // `this` and the parameters, as locals the expression can name.
            let declaringType = enclosing |> List.last

            let declaringTypeRef =
                mkRefForNestedILTypeDef dllInfo.ILScopeRef (enclosing |> List.take (enclosing.Length - 1), declaringType)

            // The frame's type parameters, class ones first (as IL numbers them), become rigid
            // typars the expression can name and that `<>m0` is generic over. When the frame's
            // method is an F# value (a module function or a member), they are copies of its
            // typars, so they keep the F# constraints IL does not record (comparison, equality,
            // member constraints); a member's typars are its class's and then its own.
            // The frame's F# value, with the F# types of its parameters as IL lists them.
            let frameVal =
                tryFrameValue g amap dllInfo.ILScopeRef entities enclosing methodDef
                |> Option.map (fun (v, parameterTypes, _) -> v, parameterTypes)

            let frameTypars, frameParameterTypes =
                match frameVal with
                | Some(v, parameterTypes) ->
                    let copies = copyTypars false v.Typars
                    let inst = mkTyparInst v.Typars (copies |> List.map mkTyparTy)

                    for copy, original in List.zip copies v.Typars do
                        copy.SetConstraints(instTyparConstraints inst original.Constraints)

                    copies, parameterTypes |> List.map (instType inst)
                | None ->
                    (declaringType.GenericParams @ methodDef.GenericParams)
                    |> List.map (fun p -> Construct.NewRigidTypar p.Name m),
                    []

            // IL type variables number the typars that are not units of measure, which IL erases.
            let ilTypars = frameTypars |> List.filter (fun tp -> tp.Kind = TyparKind.Type)
            let classTypars = List.take declaringType.GenericParams.Length ilTypars
            let frameTinst = ilTypars |> List.map mkTyparTy

            // Anonymous record types are classes the compiler generates in each assembly that uses
            // them (`<>f__AnonymousType<hash>`1`, generic over the field types in field-name order),
            // not entities of its signature, so `ImportILType` can't import them. They become
            // `{| … |}` types again: the field names are the properties typed by each type
            // parameter, and the assembly is the CCU defining the class. IlxGen derives the class's
            // name from the CCU's name and the field names, which must give back this class, so
            // that queries name the frame's class (IlxGen only generates one for the query's own CCU).
            let tryAnonRecdInfo (tref: ILTypeRef) =
                // The frame's own module names its types with a local scope.
                let tref = rescopeILTypeRef dllInfo.ILScopeRef tref

                if not (tref.Name.StartsWith "<>f__AnonymousType") || not tref.Enclosing.IsEmpty then
                    None
                else
                    let typeDefsOf (binary: ImportedBinary) =
                        binary.RawMetadata.TryGetILModuleDef() |> Option.map _.TypeDefs

                    let typeDefs =
                        if tref.Scope = dllInfo.ILScopeRef then
                            Some ilModule.TypeDefs
                        else
                            match tref.Scope with
                            | ILScopeRef.Assembly aref ->
                                tcImports.TryFindDllInfo(ctok, m, aref.Name, lookupOnly = true)
                                |> Option.bind typeDefsOf
                            | _ -> None

                    match typeDefs, tryCcuOf tref.Scope with
                    | Some typeDefs, Some ccu ->
                        match tryFindTypeDefByName typeDefs tref.Name with
                        | Some td ->
                            let names =
                                td.GenericParams
                                |> List.mapi (fun i _ ->
                                    td.Properties.AsList()
                                    |> List.tryFind (fun p -> p.PropertyType = ILType.TypeVar(uint16 i))
                                    |> Option.map _.Name)

                            if names |> List.forall Option.isSome then
                                let ids = names |> List.map (fun n -> Ident(n.Value, m)) |> Array.ofList
                                let info = AnonRecdTypeInfo.Create(ccu, TupInfo.Const td.IsStruct, ids)

                                if info.ILTypeRef.Name = tref.Name && info.ILTypeRef.Scope = tref.Scope then
                                    Some info
                                else
                                    None
                            else
                                None
                        | None -> None
                    | _ -> None

            let rec containsAnonRecd (ty: ILType) =
                match ty with
                | ILType.Boxed tspec
                | ILType.Value tspec ->
                    (tryAnonRecdInfo tspec.TypeRef).IsSome
                    || tspec.GenericArgs |> List.exists containsAnonRecd
                | ILType.Array(_, ty)
                | ILType.Byref ty
                | ILType.Modified(_, _, ty) -> containsAnonRecd ty
                | _ -> false

            // `ImportILType`, but for types with anonymous records in them.
            let rec importILType ty =
                if not (containsAnonRecd ty) then
                    Import.ImportILType amap m frameTinst ty
                else
                    match ty with
                    | ILType.Boxed tspec
                    | ILType.Value tspec ->
                        let args = tspec.GenericArgs |> List.map importILType

                        match tryAnonRecdInfo tspec.TypeRef with
                        | Some info -> TType_anon(info, args)
                        | None ->
                            let tcref = Import.ImportILTypeRef amap m tspec.TypeRef
                            g.improveType tcref args (Nullness.Known NullnessInfo.AmbivalentToNull)
                    | ILType.Array(bounds, ty) ->
                        mkArrayTy g bounds.Rank (Nullness.Known NullnessInfo.AmbivalentToNull) (importILType ty) m
                    | ILType.Byref ty -> mkByrefTy g (importILType ty)
                    | ILType.Modified(_, _, ty) -> importILType ty
                    | _ -> Import.ImportILType amap m frameTinst ty

            let importType ty = niceType g (importILType ty)

            // Some types of frame values have no F# view (an anonymous record class whose name doesn't
            // match its fields, for example).
            let tryImportType ty =
                let logger = CapturingDiagnosticsLogger("ExpressionEvaluation")
                use _ = UseDiagnosticsLogger logger

                try
                    let imported = importType ty
                    if logger.ErrorCount = 0 then Some imported else None
                with _ ->
                    None

            let isValueType = declaringType.IsStruct

            let thisILType =
                let args = classTypars |> List.mapi (fun i _ -> ILType.TypeVar(uint16 i))

                if isValueType then
                    mkILValueTy declaringTypeRef args
                else
                    mkILBoxedTy declaringTypeRef args

            let isGenerated (t: ILType) =
                t.IsNominal
                && (t.TypeRef.Name.Contains "@"
                    || t.TypeRef.Enclosing |> List.exists (fun n -> n.Contains "@"))

            // Compiler-generated types (closures, `seq` and `task` state machines) are not part of
            // the assembly's F# signature, and the user didn't write them: their `this` is hidden,
            // and the original `this`, if any, is their hoisted `this` field. A generated class's
            // `this` is typed as the nearest base type F# can see (e.g. FSharpFunc<_,_>); a
            // resumable state machine's (a struct) as `nativeint` for checking, then given the
            // struct's byref type in IL. Field loads still name the generated type: it exists in IL.
            let isGeneratedFrame = entities.Length <> enclosing.Length
            let isStateMachine = isGeneratedFrame && isValueType

            // The type of `this` in a member of the type. IL has no type parameters for the type's units
            // of measure (`Quantity<'u, 'T>` is ``Quantity`1``): the frame's F# value has them, as
            // the first of its typars. Not for a generated type, which F# can't import.
            let thisType () =
                let imported = importType thisILType

                match frameVal, tryTcrefOfAppTy g imported with
                | Some _, ValueSome tcref when
                    tcref.Typars.Length <> classTypars.Length && tcref.Typars.Length <= frameTypars.Length
                    ->
                    let tinst = frameTypars |> List.take tcref.Typars.Length |> List.map mkTyparTy
                    TType_app(tcref, tinst, g.knownWithoutNull)
                | _ -> imported

            let thisVal =
                if methodDef.IsStatic then
                    []
                elif isStateMachine then
                    [ fst (mkLocal m "<>this" g.nativeint_ty) ]
                elif isGeneratedFrame then
                    let baseType =
                        match declaringType.Extends.Value with
                        | Some baseType -> rescopeILType dllInfo.ILScopeRef baseType
                        | None -> g.ilg.typ_Object

                    [ fst (mkLocal m "<>this" (importType baseType)) ]
                elif isValueType then
                    [ fst (mkLocal m "this" (mkByrefTy g (thisType ()))) ]
                else
                    [ fst (mkLocal m "this" (thisType ())) ]

            // Variables of the frame. When compiling an assignment they are mutable, so the checker
            // lets the expression assign them (and, as F# requires, no closure captures them).
            let mkVariable name ty =
                fst (mkLocalAux m name ty (if assigning then Mutable else Immutable) false)

            // A `let mutable` that a closure captures becomes a ref cell of the same name
            // (LowerLocalMutables), as a local and as the closure's field, so it reads and writes as
            // its contents, as in source (docs/DESIGN.md §6.4). `let x = ref …` looks the same, so the
            // expression is compiled again with ref cells as they are when it doesn't check this way.
            let contentsTypeOf ty =
                if refCellsAsContents && isRefCellTy g ty then
                    Some(destRefCellTy g ty)
                else
                    None

            // A type definition of the frame's assembly.
            let tryFindTypeDef (tref: ILTypeRef) =
                match tref.Enclosing @ [ tref.Name ] with
                | outer :: nested when tref.Scope = dllInfo.ILScopeRef ->
                    (tryFindTypeDefByName ilModule.TypeDefs outer, nested)
                    ||> List.fold (fun td name -> td |> Option.bind (fun td -> tryFindTypeDefByName td.NestedTypes name))
                | _ -> None

            // Loads and stores of fields of generated types, by the name of the placeholder method
            // standing for them (`replaceFieldPlaceholders`).
            let fieldPlaceholders = Collections.Generic.Dictionary<string, ILInstr>()

            let fieldAccess load (field: ILFieldSpec) (ownerType: ILType) =
                let instr = if load then mkNormalLdfld field else mkNormalStfld field

                if isGenerated ownerType then
                    let name = fieldPlaceholderName load fieldPlaceholders.Count
                    fieldPlaceholders[name] <- instr
                    let queryType = mkILNonGenericBoxedTy (mkILTyRef (ILScopeRef.Local, QueryTypeName))

                    let args, ret =
                        if load then [ ownerType ], field.FormalType else [ ownerType; field.FormalType ], ILType.Void

                    I_call(Normalcall, mkILNonGenericStaticMethSpecInTy (queryType, name, args, ret), None)
                else
                    instr

            // Instance fields that read as variables: those of `ownerType` (defined by `td`), read
            // from `owner`. Compiler-generated and backing fields (`X@`, `_tag`) are left out.
            let fieldsOf (td: ILTypeDef) (ownerType: ILType) (owner: range -> Expr) =
                td.Fields.AsList()
                |> List.filter (fun f ->
                    not f.IsStatic
                    && not (f.Name.Contains "@")
                    && not (f.Name.StartsWith "_")
                    && not (isGenerated (rescopeILType dllInfo.ILScopeRef f.FieldType)))
                |> List.choose (fun f ->
                    let formalType = rescopeILType dllInfo.ILScopeRef f.FieldType
                    let fieldType = instILType ownerType.GenericArgs formalType

                    tryImportType fieldType
                    |> Option.map (fun ty ->
                        let field = mkILFieldSpecInTy (ownerType, f.Name, formalType)
                        let load = fieldAccess true field ownerType
                        let store = fieldAccess false field ownerType

                        {
                            FieldName = f.Name
                            IsCompilerGenerated =
                                f.CustomAttrs.AsList()
                                |> List.exists (fun a -> a.Method.DeclaringType.TypeRef.Name = "CompilerGeneratedAttribute")
                            FieldILType = fieldType
                            FieldType = ty
                            ReadField = fun m -> mkAsmExpr ([ load ], [], [ owner m ], [ ty ], m)
                            WriteField = fun m value -> mkAsmExpr ([ store ], [], [ owner m; value ], [], m)
                        }))

            // Plumbing fields of state machines, not user variables: those of resumable code
            // (`task`), and of `seq` (a GeneratedSequenceBase<_> subclass).
            let isSeq =
                isGeneratedFrame
                && match declaringType.Extends.Value with
                   | Some baseType when baseType.IsNominal ->
                       baseType.TypeRef.FullName = "Microsoft.FSharp.Core.CompilerServices.GeneratedSequenceBase`1"
                   | _ -> false

            // The variables of both kinds are fields of the frame's `this`, bound and cleared in its
            // code, and the compiler names them as the source does, with a number after a clash.
            let hasHoistedVariables = isStateMachine || isSeq

            let withoutDigits (name: string) = name.TrimEnd([| '0' .. '9' |])

            let isEnumerator (f: FieldVariable) =
                match tryTcrefOfAppTy g f.FieldType with
                | ValueSome tcref ->
                    List.contains
                        tcref.CompiledRepresentationForNamedType.FullName
                        [
                            "System.Collections.IEnumerator"
                            "System.Collections.Generic.IEnumerator`1"
                            "System.Collections.Generic.IAsyncEnumerator`1"
                        ]
                | ValueNone -> false

            // A `seq`'s `for` keeps its enumerator in `enum`, the next one in `enum0`, and so on.
            let isPlumbing =
                let stateMachineFields = set [ "Data"; "ResumptionPoint" ]
                let seqFields = set [ "pc"; "current"; "enum"; "redirect"; "redirectTo" ]

                fun (f: FieldVariable) ->
                    (isStateMachine && stateMachineFields.Contains f.FieldName)
                    || (isSeq
                        && (seqFields.Contains f.FieldName || (withoutDigits f.FieldName = "enum" && isEnumerator f)))

            // Where the frame's code (`MoveNext` of a resumable state machine, `GenerateNext` of a
            // `seq`) stores to each hoisted variable: first where it is bound, last where its scope
            // ends (the compiler clears it there).
            let hoistedStores =
                match modules.TryFind dllInfo.FileName with
                | Some image when hasHoistedVariables && frame.MethodIL.Length > 0 ->
                    try
                        readImageMetadata image (fun md -> fieldStores md frame.MethodToken frame.MethodIL)
                    with e ->
                        Log.exn "EE" $"Field stores of 0x{frame.MethodToken:X8}" e
                        Map.empty
                | _ -> Map.empty

            // The IL offset where a field of the frame comes into scope, or None when it is not in
            // scope at the frame's offset. A field the method never stores is bound before it runs
            // (-1): a captured value, a parameter of the function that started the state machine.
            let fieldStart name =
                match hoistedStores.TryFind name with
                | None -> Some -1
                | Some(first, last) ->
                    if first < frame.ILOffset && (first = last || frame.ILOffset <= last) then
                        Some first
                    else
                        None

            // Variables of the computation expression's builder, inlined into the state machine with
            // the user's: awaiters, the enumerator of a `for`, the parts of `while`, `use` and
            // `try`. The compiler knows them (they are compiler-generated values) but doesn't mark
            // their fields, so FSharp.Core's are recognized by name and type; a field it does mark
            // is one too. Locals lists them under `[compiler generated]`.
            let isBuilderVariable (f: FieldVariable) =
                f.IsCompilerGenerated
                || (isStateMachine
                    && match withoutDigits f.FieldName with
                       | "awaiter" -> true
                       | "savedExn" -> isOptionTy g f.FieldType
                       | "condition"
                       | "compensation" -> isFunTy g f.FieldType && isUnitTy g (domainOfFunTy g f.FieldType)
                       | "e"
                       | "resource" -> isEnumerator f
                       | _ -> false)

            // Fields of `this` as variables: a closure's captured values, a class's `let` fields, a
            // state machine's hoisted variables. A hoisted `this` also brings the fields of the
            // original `this`, shadowed by the frame's own.
            // The frame's own fields, which a generated frame's Locals flatten, come with where
            // their scope starts and whether they are the builder's. Those out of scope are left out.
            let originalThisFields, ownFields =
                match thisVal with
                | [ thisVal ] ->
                    let own =
                        fieldsOf declaringType thisILType (fun m -> exprForVal m thisVal)
                        |> List.filter (fun f -> not (isPlumbing f))

                    let ofOriginalThis =
                        match own |> List.tryFind (fun f -> f.FieldName = "this") with
                        | Some { FieldILType = ILType.Boxed _ as originalThisType; ReadField = read } ->
                            match tryFindTypeDef originalThisType.TypeRef with
                            | Some td -> fieldsOf td originalThisType read
                            | None -> []
                        | _ -> []

                    let variable name (f: FieldVariable) =
                        match contentsTypeOf f.FieldType with
                        | Some ty ->
                            {
                                Var = mkVariable name ty
                                Read = fun m -> mkRefCellGet g m ty (f.ReadField m)
                                Write = Some(fun m value -> mkRefCellSet g m ty (f.ReadField m) value)
                            }
                        | None ->
                            {
                                Var = mkVariable name f.FieldType
                                Read = f.ReadField
                                Write = Some f.WriteField
                            }

                    let ownNames = own |> List.map _.FieldName

                    let own =
                        own
                        |> List.indexed
                        |> List.choose (fun (i, f) ->
                            fieldStart f.FieldName
                            |> Option.map (fun start ->
                                let isBuilder = f.FieldName <> "this" && isBuilderVariable f

                                // A variable that shadows a hoisted one of the same name is hoisted
                                // under that name and a number (`x0`, after `x`): it reads as `x`.
                                // A variable the user named `x0`, after an `x`, looks the same.
                                let name =
                                    let source = withoutDigits f.FieldName

                                    if
                                        hasHoistedVariables
                                        && not isBuilder
                                        && source <> f.FieldName
                                        && List.contains source (List.truncate i ownNames)
                                    then
                                        source
                                    else
                                        f.FieldName

                                variable name f, start, isBuilder))

                    ofOriginalThis |> List.map (fun f -> variable f.FieldName f), own
                | _ -> [], []

            let fieldVariables =
                originalThisFields @ (ownFields |> List.map (fun (f, _, _) -> f))

            // A class's `static let` values are static fields, in scope in all of its members, as in
            // source, and in closures and state machines inside them.
            let staticFieldVariables =
                // The class whose member the frame is in, as an IL type in the frame's type variables,
                // and its definition.
                let owner =
                    if not isGeneratedFrame then
                        match List.tryLast entities with
                        | Some entity when not entity.IsModuleOrNamespace -> Some(thisILType, declaringType)
                        | _ -> None
                    else
                        // The class of a closure or state machine is nested in the module's class, or
                        // at namespace level in the file's `<StartupCode$…>` class: never in the class
                        // whose member made it. Its hoisted `this` is of that class. Without one (a
                        // lambda of a static member, or one that uses nothing of `this`), nothing in
                        // the metadata names the class: the generated name (`Lookup@424`) has the
                        // member's name and line only, which other classes can share. Those frames
                        // don't see the static fields.
                        declaringType.Fields.AsList()
                        |> List.tryFind (fun f -> not f.IsStatic && f.Name = "this")
                        |> Option.bind (fun f ->
                            let ownerType = instILType thisILType.GenericArgs (rescopeILType dllInfo.ILScopeRef f.FieldType)

                            if ownerType.IsNominal then
                                tryFindTypeDef ownerType.TypeRef |> Option.map (fun td -> ownerType, td)
                            else
                                None)

                match owner with
                | Some(ownerType, td) ->
                    td.Fields.AsList()
                    |> List.filter (fun f ->
                        f.IsStatic
                        && not f.IsLiteral
                        && not (f.Name.Contains "@")
                        && not (f.Name.StartsWith "_"))
                    |> List.choose (fun f ->
                        let formalType = rescopeILType dllInfo.ILScopeRef f.FieldType

                        tryImportType (instILType ownerType.GenericArgs formalType)
                        |> Option.map (fun ty ->
                            let field = mkILFieldSpecInTy (ownerType, f.Name, formalType)

                            {
                                Var = mkVariable f.Name ty
                                Read = fun m -> mkAsmExpr ([ I_ldsfld(Nonvolatile, field) ], [], [], [ ty ], m)
                                Write = Some(fun m value -> mkAsmExpr ([ I_stsfld(Nonvolatile, field) ], [], [ value ], [], m))
                            }))
                | None -> []

            // The debugger's intrinsic methods (docs/DESIGN.md §2), called as raw IL against the
            // assembly that defines them, so the checker never imports it.
            let intrinsics =
                lazy
                    (let assembly =
                        ILAssemblyRef.FromAssemblyName(Reflection.AssemblyName frame.IntrinsicsAssembly)

                     mkILNonGenericBoxedTy (
                         mkILTyRef (ILScopeRef.Assembly assembly, "Microsoft.VisualStudio.Debugger.Clr.IntrinsicMethods")
                     ))

            let call name argTys args (retILTy, retTy) m =
                let spec =
                    mkILNonGenericStaticMethSpecInTy (intrinsics.Value, name, argTys, retILTy)

                mkAsmExpr ([ mkNormalCall spec ], [], args, [ retTy ], m), retTy

            let scopes = tcImports.GetImportedAssemblies() |> List.map _.ILScopeRef

            let scopeOfAssembly (name: string) =
                try
                    tcImports.TryFindDllInfo(ctok, m, Reflection.AssemblyName(name).Name, lookupOnly = true)
                    |> Option.map _.ILScopeRef
                with _ ->
                    None

            // `GetVariableAddress<T>(name)`: the address of a variable of the debugger, a `T&`; a
            // placeholder until code is generated (`replaceVariableAddresses`).
            let variableAddress m (ty: TType) (name: string) =
                // The intrinsics' type, which the placeholder becomes.
                intrinsics.Force() |> ignore

                let methodRef =
                    mkILMethRef (
                        mkILTyRef (g.fslibCcu.ILScopeRef, "Microsoft.FSharp.Core.Operators"),
                        ILCallingConv.Static,
                        variableAddressPlaceholder,
                        1,
                        [ g.ilg.typ_String ],
                        ILType.Byref(mkILTyvarTy 0us)
                    )

                Expr.Op(
                    TOp.ILCall(false, false, false, false, NormalValUse, false, false, methodRef, [], [ ty ], [ mkByrefTy g ty ]),
                    [],
                    [ mkString g m name ],
                    m
                )

            // A store to a variable of the debugger, through its address (as Roslyn writes one).
            let storeVariable m (ty: TType) (name: string) (value: Expr) =
                mkCompGenLetIn m "address" (mkByrefTy g ty) (variableAddress m ty name) (fun (address, _) ->
                    mkAddrSet m (mkLocalValRef address) value)

            // The debugger's aliases, read through its intrinsic methods (as Roslyn binds them).
            let aliasVariables =
                let exn = g.iltyp_Exception, g.exn_ty
                let obj = g.ilg.typ_Object, g.obj_ty_ambivalent

                frame.Aliases
                |> List.map (fun alias ->
                    let ty = resolveClrType g amap scopes scopeOfAssembly alias.TypeName

                    let read m =
                        let value, valueTy =
                            match alias.Kind with
                            | AliasKind.Exception -> call "GetException" [] [] exn m
                            | AliasKind.StowedException -> call "GetStowedException" [] [] exn m
                            | AliasKind.ReturnValue ->
                                // `$ReturnValue` is the last value returned, `$ReturnValueN` the Nth.
                                let index =
                                    match Int32.TryParse(alias.Name.Substring(min alias.Name.Length "$ReturnValue".Length)) with
                                    | true, index -> index
                                    | _ -> 0

                                call "GetReturnValue" [ g.ilg.typ_Int32 ] [ mkInt32 g m index ] obj m
                            | AliasKind.ObjectId
                            | AliasKind.Variable -> call "GetObjectByAlias" [ g.ilg.typ_String ] [ mkString g m alias.Name ] obj m

                        if typeEquiv g valueTy ty then
                            value
                        else
                            mkCallUnbox g m ty (mkCoerceIfNeeded g g.obj_ty_ambivalent valueTy value)

                    // An Immediate-window variable can be assigned (when declared mutable, or in an
                    // edit of its row), through its address of the type it was declared with: not
                    // when that type isn't found here and reads as `obj`.
                    let isVariable = alias.Kind = AliasKind.Variable

                    let typeFound =
                        not (typeEquiv g ty g.obj_ty_ambivalent) || alias.TypeName.StartsWith "System.Object"

                    let write =
                        if isVariable && typeFound then
                            Some(fun m value -> storeVariable m ty alias.Name value)
                        else
                            None

                    let mutability =
                        if isVariable && (alias.IsMutable || assigning) && write.IsSome then Mutable else Immutable

                    { Var = fst (mkLocalAux m alias.Name ty mutability false); Read = read; Write = write })

            let parameterVals =
                methodDef.Parameters
                |> List.mapi (fun i p ->
                    // A parameter keeps its position among the query's arguments: `obj` when its type
                    // can't be imported. The frame's F# value gives its F# type, with the units of
                    // measure and abbreviations IL has lost, where that erases to the IL type. IL
                    // has one byref type: the F# type also tells an inref and an outref.
                    let sameByref fsharpType ilType =
                        isByrefTy g fsharpType
                        && isByrefTy g ilType
                        && typeEquivAux EraseAll g (destByrefTy g fsharpType) (destByrefTy g ilType)

                    let ty =
                        match tryImportType (rescopeILType dllInfo.ILScopeRef p.Type), List.tryItem i frameParameterTypes with
                        | Some ilType, Some fsharpType when
                            fsharpParameterTypes
                            && (typeEquivAux EraseAll g fsharpType ilType || sameByref fsharpType ilType)
                            ->
                            fsharpType
                        | Some ilType, _ -> ilType
                        | None, _ -> g.obj_ty_ambivalent

                    // `GenerateNext` of a `seq` takes where the sequence continues (`next`): plumbing
                    // of the state machine, as its fields `pc` and `current` are. It keeps its
                    // position, under a name that expressions can't write and Locals doesn't list.
                    let name =
                        match p.Name with
                        | Some "next" when isSeq && methodDef.Name = "GenerateNext" -> plumbingParameterName
                        | name -> defaultArg name $"arg{i}"

                    mkVariable name ty)

            // A byref parameter or local (`x: byref<T>`, `let x = &a[0]`) and a struct's `this` read
            // and write as the value they point to. The checker must not see the byref itself in the
            // query method's lambda (FS0406: a byref can't be captured); after `bindFrameValues` it
            // is an argument of the method, which a byref can be. What an inref points to can't be
            // assigned.
            let byrefContents (v: Val) =
                if isByrefTy g v.Type then
                    let ty = destByrefTy g v.Type

                    if isInByrefTy g v.Type then
                        Some
                            {
                                Var = fst (mkLocal m v.LogicalName ty)
                                Read = fun m -> mkAddrGet m (mkLocalValRef v)
                                Write = None
                            }
                    else
                        Some
                            {
                                Var = mkVariable v.LogicalName ty
                                Read = fun m -> mkAddrGet m (mkLocalValRef v)
                                Write = Some(fun m value -> mkAddrSet m (mkLocalValRef v) value)
                            }
                else
                    None

            let parameterContents =
                thisVal @ parameterVals
                |> List.choose (fun v -> byrefContents v |> Option.map (fun c -> v, c))

            // `this` and the parameters as expressions name them.
            let scopedThis, scopedParameters =
                let scoped (vals: Val list) =
                    vals
                    |> List.map (fun v ->
                        parameterContents
                        |> List.tryPick (fun (p, contents) -> if valEq p v then Some contents.Var else None)
                        |> Option.defaultValue v)

                scoped thisVal, scoped parameterVals

            // The frame's locals, typed from its own local signature: decoded from the module's
            // metadata by token, or taken from the method body when the module is a full image.
            let frameLocalSignature =
                match modules.TryFind dllInfo.FileName with
                | Some image ->
                    let token =
                        match image with
                        | _ when frame.LocalSignatureToken <> 0 -> frame.LocalSignatureToken
                        | DebuggeeImage.PE image -> localSignatureTokenOf image frame.MethodToken
                        // Only a full image has method bodies; a metadata-only one has nothing to read
                        | DebuggeeImage.Metadata _ -> 0

                    if token = 0 then
                        []
                    else
                        readImageMetadata image (fun md ->
                            decodeLocalSignature
                                g
                                md
                                dllInfo.ILScopeRef
                                dllInfo.ILAssemblyRefs
                                declaringType.GenericParams.Length
                                token)
                | None -> []

            // Locals whose type can't be imported are left out.
            let typedLocals =
                frame.Locals
                |> List.filter (fun l -> l.Slot < frameLocalSignature.Length)
                |> List.choose (fun l -> tryImportType frameLocalSignature[l.Slot].Type |> Option.map (fun ty -> l, ty))

            let localVals = typedLocals |> List.map (fun (l, ty) -> mkVariable l.Name ty)

            let localSlots = typedLocals |> List.map (fun (l, _) -> l.Slot)

            // Ref cell and byref locals as their contents: the names bind to these, read and written
            // through the frame's locals.
            let contentsVariables =
                localVals
                |> List.choose (fun cell ->
                    match byrefContents cell with
                    | Some contents -> Some(cell, contents)
                    | None ->
                        contentsTypeOf cell.Type
                        |> Option.map (fun ty ->
                            cell,
                            {
                                Var = mkVariable cell.LogicalName ty
                                Read = fun m -> mkRefCellGet g m ty (exprForVal m cell)
                                Write = Some(fun m value -> mkRefCellSet g m ty (exprForVal m cell) value)
                            }))

            let scopedLocals =
                localVals
                |> List.map (fun v ->
                    contentsVariables
                    |> List.tryPick (fun (cell, contents) -> if valEq cell v then Some contents.Var else None)
                    |> Option.defaultValue v)

            // The frame's variables the Locals window shows, outermost first, each with its type and
            // read: the parameters, a generated frame's own fields (a closure's captured values, a
            // state machine's hoisted variables; a class's fields are shown under `this`), then the
            // locals in scope. Expressions need them too, for the shadowed ones.
            let frameRows =
                let argumentsOnly =
                    match request with
                    | QueryRequest.Locals(argumentsOnly, _, _) -> argumentsOnly
                    | QueryRequest.Expression _
                    | QueryRequest.Declaration _
                    | QueryRequest.AnonymousFieldStore _ -> false

                let localNames = localVals |> List.map _.LogicalName |> set

                // Pieces of a tuple parameter (`pair_0`, `pair_1`) when the tuple is a local (`pair`)
                let isTuplePiece (name: string) =
                    match name.LastIndexOf '_' with
                    | i when i > 0 && i + 1 < name.Length ->
                        localNames.Contains(name.Substring(0, i))
                        && Seq.forall Char.IsDigit (name.Substring(i + 1))
                    | _ -> false

                let parameters =
                    parameterVals
                    |> List.filter (fun v ->
                        not (
                            isHiddenLocalName v.LogicalName
                            || isTuplePiece v.LogicalName
                            || v.LogicalName = plumbingParameterName
                        ))
                    |> List.map (fun v ->
                        match parameterContents |> List.tryFind (fun (p, _) -> valEq p v) with
                        | Some(_, contents) -> contents.Var.LogicalName, contents.Var.Type, contents.Read
                        | None -> v.LogicalName, v.Type, (fun m -> exprForVal m v))

                // Each with where its scope starts, and whether it is a field.
                let fields =
                    if isGeneratedFrame then
                        ownFields
                        |> List.filter (fun (f, _, isBuilder) ->
                            let name = f.Var.LogicalName
                            name <> "this" && not isBuilder && not (isHiddenLocalName name))
                        |> List.map (fun (f, start, _) -> start, true, (f.Var.LogicalName, f.Var.Type, f.Read))
                    else
                        []

                let locals =
                    List.zip typedLocals localVals
                    |> List.filter (fun (_, v) -> not (isHiddenLocalName v.LogicalName))
                    |> List.map (fun ((l, _), local) ->
                        l.Start,
                        false,
                        match contentsVariables |> List.tryFind (fun (cell, _) -> valEq cell local) with
                        | Some(_, contents) -> contents.Var.LogicalName, contents.Var.Type, contents.Read
                        | None -> local.LogicalName, local.Type, (fun m -> exprForVal m local))

                // In a state machine the hoisted variables and the locals are of the same scopes:
                // the one bound later is the inner one. A variable can be both, a local copied to its
                // field where it is bound (`use!`): after an await only the field has its value, so
                // the local is not a row of its own.
                let fields, locals =
                    if hasHoistedVariables then
                        let rows = fields @ locals |> List.sortBy (fun (start, _, _) -> start)

                        let isCopied i (_, isField, (name, ty, _)) =
                            not isField
                            && rows
                               |> List.skip (i + 1)
                               |> List.exists (fun (_, isField, (n, t, _)) -> isField && n = name && typeEquiv g t ty)

                        [], rows |> List.indexed |> List.filter (fun (i, row) -> not (isCopied i row)) |> List.map snd
                    else
                        fields, locals

                let fields = fields |> List.map (fun (_, _, row) -> row)
                let locals = locals |> List.map (fun (_, _, row) -> row)

                if argumentsOnly then parameters else parameters @ fields @ locals

            // Locals rows for frame variables an inner one of the same name shadows (`for x in xs`
            // in `f x`): `x` reads the inner one, as in source, and `x (shadowed)` the outer one,
            // numbered from the outermost when there are several. They are variables of expressions
            // too, named in double backticks (``x (shadowed)``), which is the rows' full name. The
            // compiler already names some shadowed locals `x (shadowed)` in the PDB; they are
            // numbered with the others.
            let frameRowNames, shadowedVariables =
                let suffix = " (shadowed)"

                let names =
                    frameRows
                    |> List.map (fun (name, _, _) ->
                        if name.EndsWith suffix then name.Substring(0, name.Length - suffix.Length) else name)

                let isShadowed i name =
                    (let n, _, _ = frameRows[i] in n.EndsWith suffix)
                    || names |> List.skip (i + 1) |> List.contains name

                // How many of each name are shadowed, and how many of those come before row i.
                let shadowed = names |> List.indexed |> List.filter (fun (i, name) -> isShadowed i name)
                let count name = shadowed |> List.filter (fun (_, n) -> n = name) |> List.length
                let ordinal i name = shadowed |> List.filter (fun (j, n) -> n = name && j <= i) |> List.length

                let rows =
                    List.zip names frameRows
                    |> List.mapi (fun i (name, (_, ty, read)) ->
                        if isShadowed i name then
                            let rowName =
                                if count name = 1 then name + suffix else $"{name} (shadowed {ordinal i name})"

                            rowName, Some { Var = fst (mkLocal m rowName ty); Read = read; Write = None }
                        else
                            name, None)

                rows |> List.map fst, rows |> List.choose snd

            let shadowedNames = shadowedVariables |> List.map _.Var.LogicalName |> set

            // Compiler temporaries (§6.4) are not rows of their own: the Locals window lists them,
            // as expressions name them, under one `[compiler generated]` row. The row reads a null
            // `obj`: a `unit` query compiles to a `void` method, which the debugger shows as having no
            // value, without asking a result provider.
            let compilerGenerated =
                match request with
                | QueryRequest.Locals(false, _, _) ->
                    [
                        for v in parameterVals do
                            if isHiddenLocalName v.LogicalName then
                                v.LogicalName
                        if isGeneratedFrame then
                            for f, _, isBuilder in ownFields do
                                let name = f.Var.LogicalName

                                if name <> "this" && (isBuilder || isHiddenLocalName name) then
                                    name
                        for v in localVals do
                            if isHiddenLocalName v.LogicalName then
                                v.LogicalName
                    ]
                    |> List.distinct
                    |> List.map PrettyNaming.NormalizeIdentifierBackticks
                | _ -> []

            let frameVals = thisVal @ parameterVals @ localVals

            // Assignments to frame values store to the query's arguments, which the frame's values
            // are (IlxGen never stores to an argument itself); for locals in the frame's slots that
            // becomes a store to the slot.
            let frameValueWrites =
                frameVals
                |> List.mapi (fun i v -> v, (fun m value -> mkAsmExpr ([ I_starg(uint16 i) ], [], [ value ], [], m)))

            // Name scopes, outermost first: static fields of the type and fields of `this` are
            // shadowed by parameters, those by locals, and those by the debugger's variables.
            let scopedVals =
                let hoisted, captured = ownFields |> List.partition (fun (_, start, _) -> start >= 0)

                // In a state machine a hoisted variable and a local shadow each other by where they
                // are bound, as in the Locals rows.
                let hoistedAndLocals =
                    (hoisted |> List.map (fun (f, start, _) -> start, f.Var))
                    @ (List.zip typedLocals scopedLocals |> List.map (fun ((l, _), v) -> l.Start, v))
                    |> (if hasHoistedVariables then List.sortBy fst else id)
                    |> List.map snd

                (staticFieldVariables |> List.map _.Var)
                @ scopedThis
                @ (originalThisFields |> List.map _.Var)
                @ (captured |> List.map (fun (f, _, _) -> f.Var))
                @ scopedParameters
                @ hoistedAndLocals
                @ (aliasVariables |> List.map _.Var)
                @ (shadowedVariables |> List.map _.Var)

            // The query module's expressions, each with what it stands for: the user's expression,
            // or one per variable the Locals window shows. Locals with no variable to show still
            // compile one (unnamed, `()`), which is not returned.
            let queries =
                match request with
                | QueryRequest.Expression _
                | QueryRequest.Declaration _
                | QueryRequest.AnonymousFieldStore _ -> [ text, quoted ]
                | QueryRequest.Locals(argumentsOnly, shown, listed) ->
                    let names =
                        if argumentsOnly then
                            frameRowNames
                        else
                            [
                                yield! frame.Aliases |> List.map _.Name
                                // `this` as the user wrote it: a generated frame's own `this` is hidden,
                                // its hoisted `this` field stands for it.
                                if
                                    thisVal |> List.exists (fun v -> v.LogicalName = "this")
                                    || fieldVariables |> List.exists (fun f -> f.Var.LogicalName = "this")
                                then
                                    "this"
                                yield! frameRowNames
                            ]

                    let names =
                        List.distinct names @ (if compilerGenerated.IsEmpty then [] else [ CompilerGeneratedRow ])

                    listed.AddRange names
                    let isShown name = shown |> Option.forall (Set.contains name)

                    match names |> List.filter isShown with
                    | [] -> [ "", "()" ]
                    | names ->
                        names
                        |> List.map (fun name -> name, (if name = CompilerGeneratedRow then "(null: obj)" else $"``{name}``"))

            let! parsed =
                withDiagnostics BuildPhase.Parse (fun () ->
                    let source = querySource (List.map snd queries)

                    ParseOneInputSourceText(
                        tcConfig,
                        lexResourceManager,
                        queryFileName,
                        (true, true),
                        DiagnosticsThreadStatics.DiagnosticsLogger,
                        SourceText.ofString source
                    ))

            // The frame's module and assembly grant private and internal access to the expression.
            let accessPaths =
                [
                    yield CompPath(dllInfo.ILScopeRef, SyntaxAccess.Unknown, [])
                    for e in scopeEntities -> e.CompilationPath.NestedCompPath e.LogicalName (ModuleOrType)
                ]

            // In a generic frame the checker sees the frame's typars as free in `<>m0` until
            // `bindFrameValues` makes it generic over them, so its scope errors (FS3187, FS3188) wait for
            // the post-inference checks rerun on the rewritten tree.
            // A variable of a byref-like type (`Span<T>`, an `[<IsByRefLike>]` struct, a byref-like
            // struct's `this`) is free in `<>m0` in the same way, which the checks see as a closure that
            // captures it (FS0406). After the rewrite it is an argument of the method, which it can be,
            // and the checks run again: they still report an expression that captures it in a lambda.
            // An assignment can also store to a field that isn't mutable (a record field, a class's
            // `val`), as the debugger lets users edit any value (§6.6): the checker reports FS0005 as a
            // recoverable error and still builds the store, which IlxGen emits to the backing field.
            let byrefLikeInScope =
                scopedVals |> List.exists (fun v -> isByrefLikeTy g m v.Type && not (isByrefTy g v.Type))

            let rerunChecks = not frameTypars.IsEmpty || byrefLikeInScope

            let deferredErrors =
                (if frameTypars.IsEmpty then [] else [ 3187; 3188 ])
                @ (if byrefLikeInScope then [ 406 ] else [])
                @ (if assigning then [ 5 ] else [])

            let! tcState, topAttrs, implFile, denv =
                withDiagnosticsIgnoring deferredErrors BuildPhase.TypeCheck (fun () ->
                    let tcEnv0, openDecls0 =
                        GetInitialTcEnv(QueryTypeName, m, tcConfig, tcImports, tcGlobals)

                    let tcState =
                        GetInitialTcState(m, QueryTypeName, tcConfig, tcGlobals, tcImports, tcEnv0, openDecls0)

                    // The access rights are computed from the paths here, as the opens below need them.
                    let tcEnv =
                        let internalsVisible = accessPaths @ tcEnv0.eInternalsVisibleCompPaths

                        { tcEnv0 with
                            eInternalsVisibleCompPaths = internalsVisible
                            eAccessRights = ComputeAccessRights tcEnv0.eAccessPath internalsVisible tcEnv0.eFamilyType
                        }

                    let tcEnv = AddDeclaredTypars NoCheckForDuplicateTypars frameTypars tcEnv

                    let tcEnv =
                        (tcEnv, opens)
                        ||> List.fold (fun env path ->
                            let longId = path |> List.map (fun name -> Ident(name, m))
                            fst (TcOpenModuleOrNamespaceDecl TcResultsSink.NoSink g amap m env (longId, m)))

                    let tcEnv =
                        (tcEnv, scopedVals)
                        ||> List.fold (fun env v -> AddLocalVal g TcResultsSink.NoSink m v env)

                    let implInput =
                        match parsed with
                        | ParsedInput.ImplFile implInput -> implInput
                        | ParsedInput.SigFile _ -> failwith "unexpected signature file"

                    let topAttrs, implFile, tcEnvAtEnd, _, _ =
                        CheckOneImplFile(
                            g,
                            amap,
                            tcState.Ccu,
                            openDecls0,
                            (fun () -> DiagnosticsThreadStatics.DiagnosticsLogger.ErrorCount > 0),
                            tcConfig.conditionalDefines |> Some,
                            TcResultsSink.NoSink,
                            false,
                            tcEnv,
                            None,
                            implInput,
                            tcConfig.diagnosticsOptions
                        )
                        |> Cancellable.runWithoutCancellation

                    tcState, topAttrs, implFile, tcEnvAtEnd.DisplayEnv)

            // A declaration (as Roslyn compiles `int x = ...;`): the value, then `CreateVariable` with
            // its type, name and custom type info (whether it is mutable, its F# type), then a store
            // through `GetVariableAddress<T>`. The query returns the value. A type that the query
            // defines (an anonymous record it builds) is in the query's own assembly, which later
            // expressions can't name: such a value is declared as `obj`, and the query says so.
            let degradedDeclaration = ref None
            // An AnonymousFieldStore whose target is not a field of a (reference) anonymous record.
            let fieldStoreFailed = ref false

            let declaration (denv: DisplayEnv) =
                match request with
                | QueryRequest.Declaration declaration ->
                    let rec isQueryType (ty: TType) =
                        match stripTyEqns g ty with
                        | TType_anon(info, tys) -> ccuEq info.Assembly tcState.Ccu || List.exists isQueryType tys
                        | TType_app(_, tys, _)
                        | TType_tuple(_, tys) -> List.exists isQueryType tys
                        | TType_fun(domain, range, _) -> isQueryType domain || isQueryType range
                        | _ -> false

                    Some(fun (body: Expr) (ty: TType) ->
                        let degraded = isQueryType ty
                        let variableTy = if degraded then g.obj_ty_ambivalent else ty
                        let value = if degraded then mkCallBox g m ty body else body
                        let fsharpType = typeText denv ty

                        let message =
                            $"{declaration.Name} is declared as obj: its type, {fsharpType}, is defined by this expression, and later expressions can't name it"

                        if degraded then
                            degradedDeclaration.Value <- Some message

                        let create =
                            let guidTy = resolveClrType g amap scopes scopeOfAssembly "System.Guid"
                            let guidTypeRef = mkILTyRef (g.ilg.primaryAssemblyScopeRef, "System.Guid")

                            let payloadId =
                                mkAsmExpr (
                                    [ mkNormalNewobj (mkILNonGenericCtorMethSpec (guidTypeRef, [ g.ilg.typ_String ])) ],
                                    [],
                                    [ mkString g m (string FSharpTypes.Variable.payloadId) ],
                                    [ guidTy ],
                                    m
                                )

                            let payload =
                                mkArray (
                                    g.byte_ty,
                                    [ for b in FSharpTypes.Variable.encode declaration.IsMutable fsharpType -> mkByte g m b ],
                                    m
                                )

                            let spec =
                                mkILNonGenericStaticMethSpecInTy (
                                    intrinsics.Value,
                                    "CreateVariable",
                                    [ g.ilg.typ_Type; g.ilg.typ_String; mkILNonGenericValueTy guidTypeRef; g.ilg.typ_ByteArray ],
                                    ILType.Void
                                )

                            mkAsmExpr (
                                [ mkNormalCall spec ],
                                [],
                                [ mkCallTypeOf g m variableTy; mkString g m declaration.Name; payloadId; payload ],
                                [],
                                m
                            )

                        let resultTy = if degraded then g.string_ty else variableTy

                        let declared =
                            mkCompGenLetIn m "value" variableTy value (fun (_, valueExpr) ->
                                let result = if degraded then mkString g m message else valueExpr

                                mkCompGenSequential
                                    m
                                    create
                                    (mkCompGenSequential m (storeVariable m variableTy declaration.Name valueExpr) result))

                        declared, resultTy)
                | QueryRequest.AnonymousFieldStore _ ->
                    Some(fun (body: Expr) (_: TType) ->
                        let elements =
                            match stripDebugPoints body with
                            | Expr.Op(TOp.UnionCase _, _, [ target; rest ], _) ->
                                match stripDebugPoints rest with
                                | Expr.Op(TOp.UnionCase _, _, [ value; _ ], _) -> Some(stripDebugPoints target, value)
                                | _ -> None
                            | _ -> None

                        match elements with
                        // The anonymous record's class has a type parameter for each field, in the
                        // order of the sorted names, and the field `Name@` of that type parameter. The
                        // placeholder is generic in the same way, and its call has the field types.
                        | Some(Expr.Op(TOp.AnonRecdGet(info, n), tinst, [ record ], mGet), value) when
                            not (evalTupInfoIsStruct info.TupInfo)
                            ->
                            let typars = List.init tinst.Length (fun i -> mkILTyvarTy (uint16 i))

                            let methodRef =
                                mkILMethRef (
                                    mkILTyRef (g.fslibCcu.ILScopeRef, "Microsoft.FSharp.Core.Operators"),
                                    ILCallingConv.Static,
                                    anonymousFieldStorePlaceholder + info.SortedNames[n] + "@",
                                    tinst.Length,
                                    [ mkILBoxedTy info.ILTypeRef typars; mkILTyvarTy (uint16 n) ],
                                    ILType.Void
                                )

                            Expr.Op(
                                TOp.ILCall(false, false, false, false, NormalValUse, false, false, methodRef, [], tinst, []),
                                [],
                                [ record; value ],
                                mGet
                            ),
                            g.unit_ty
                        | _ ->
                            fieldStoreFailed.Value <- true
                            body, g.unit_ty)
                | _ -> None

            let implFile, checkedBodies =
                let (CheckedImplFile(qualifiedNameOfFile,
                                     signature,
                                     contents,
                                     hasExplicitEntryPoint,
                                     isScript,
                                     anonRecdTypes,
                                     namedDebugPoints)) =
                    implFile

                let replaced =
                    staticFieldVariables
                    @ fieldVariables
                    @ (parameterContents |> List.map snd)
                    @ (contentsVariables |> List.map snd)
                    @ aliasVariables
                    @ shadowedVariables

                let reads = replaced |> List.map (fun r -> r.Var, r.Read)

                let writes =
                    (replaced |> List.choose (fun r -> r.Write |> Option.map (fun write -> r.Var, write)))
                    @ frameValueWrites

                // The address of what a byref points to is the byref.
                let addresses =
                    [
                        for v, contents in parameterContents @ contentsVariables do
                            if isByrefTy g v.Type then
                                contents.Var, (fun m -> exprForVal m v)
                    ]

                let rewrittenContents, checkedBodies =
                    bindFrameValues g frameTypars frameVals reads writes addresses (declaration denv) contents

                CheckedImplFile(
                    qualifiedNameOfFile,
                    signature,
                    rewrittenContents,
                    hasExplicitEntryPoint,
                    isScript,
                    anonRecdTypes,
                    namedDebugPoints
                ),
                checkedBodies

            do!
                if fieldStoreFailed.Value then
                    Result.Error
                        [
                            {
                                Number = 799
                                Message = "Invalid assignment"
                                IsError = true
                                Range = None
                            }
                        ]
                else
                    Ok()

            if rerunChecks then
                do!
                    withDiagnostics BuildPhase.TypeCheck (fun () ->
                        let (CheckedImplFile(signature = signature; contents = contents)) = implFile

                        PostTypeCheckSemanticChecks.CheckImplFile(
                            g,
                            amap,
                            true,
                            InfoReader.InfoReader(g, amap),
                            accessPaths,
                            tcState.Ccu,
                            LightweightTcValForUsingInBuildMethodCall g traitCtxtNone,
                            denv,
                            signature,
                            contents,
                            [],
                            (false, false),
                            false
                        )
                        |> ignore)

            // Variables an assignment can target: the frame's values, fields of `this`, and the
            // user's Immediate-window variables.
            let assignable =
                [
                    yield! frameVals
                    yield! fieldVariables |> List.map _.Var
                    yield! staticFieldVariables |> List.map _.Var
                    for _, contents in parameterContents @ contentsVariables do
                        if contents.Write.IsSome then
                            contents.Var
                    for alias, variable in List.zip frame.Aliases aliasVariables do
                        if alias.Kind = AliasKind.Variable then
                            variable.Var
                ]
                |> List.map _.Stamp
                |> set

            let compiledQueries =
                queries
                |> List.mapi (fun i (name, _) ->
                    let methodName = queryMethodName i

                    match checkedBodies.TryGetValue methodName with
                    | true, (_, valueTy) when (match request with QueryRequest.Declaration _ -> true | _ -> false) ->
                        let ty = if degradedDeclaration.Value.IsSome then g.string_ty else valueTy

                        {
                            Name = name
                            MethodName = methodName
                            ResultType = typeText denv ty
                            FSharpType = fsharpTypeName g denv ty
                            PotentialSideEffect = true
                            Shadowed = false
                            ReadOnlyResult = true
                            BoolResult = typeEquiv g ty g.bool_ty
                            CompilerGenerated = []
                        }
                    | true, (body, ty) ->
                        // A field store was checked as a list of the field and the value.
                        let isStore =
                            match request with
                            | QueryRequest.AnonymousFieldStore _ -> true
                            | _ -> false

                        let ty = if isStore then g.unit_ty else ty

                        {
                            Name = name
                            MethodName = methodName
                            ResultType = typeText denv ty
                            FSharpType = fsharpTypeName g denv ty
                            PotentialSideEffect = isStore || mayHaveSideEffects g body
                            Shadowed = shadowedNames.Contains name
                            ReadOnlyResult =
                                shadowedNames.Contains name
                                ||
                                match stripDebugPoints body with
                                | Expr.Val(vref, _, _) -> not (vref.IsMutable || assignable.Contains vref.Stamp)
                                | _ -> true
                            BoolResult = typeEquiv g ty g.bool_ty
                            CompilerGenerated = if name = CompilerGeneratedRow then compilerGenerated else []
                        }
                    | _ -> failwith $"'{methodName}' not found in the checked query module")

            let! assembly =
                withDiagnostics BuildPhase.IlxGen (fun () ->
                    let tcVal = LightweightTcValForUsingInBuildMethodCall g traitCtxtNone
                    let optEnv0 = GetInitialOptimizationEnv(tcImports, tcGlobals)

                    let optimized =
                        let (CheckedAssemblyAfterOptimization files), _, _ =
                            Phases.time "optimize" (fun () ->
                                ApplyAllOptimizations(tcConfig, g, tcVal, queryFileName, amap, false, optEnv0, tcState.Ccu, [ implFile ]))

                        files
                        |> List.map (fun f ->
                            { f with
                                ImplFile = avoidCollectorLowering g f.ImplFile
                            })
                        |> CheckedAssemblyAfterOptimization

                    let ilxGenerator =
                        CreateIlxAssemblyGenerator(tcConfig, tcImports, g, tcVal, tcState.Ccu)

                    let codegen =
                        // As GenerateIlxCode, for the query type.
                        let options: IlxGenOptions =
                            {
                                generateFilterBlocks = tcConfig.generateFilterBlocks
                                emitConstantArraysUsingStaticDataBlobs = true
                                workAroundReflectionEmitBugs = false
                                generateDebugSymbols = false
                                fragName = QueryTypeName
                                localOptimizationsEnabled = tcConfig.optSettings.LocalOptimizationsEnabled
                                testFlagEmitFeeFeeAs100001 = false
                                mainMethodInfo = None
                                ilxBackend = IlWriteBackend
                                fsiMultiAssemblyEmit = false
                                useReflectionFreeCodeGen = false
                                isInteractive = false
                                isInteractiveItExpr = false
                                alwaysCallVirt = tcConfig.alwaysCallVirt
                                parallelIlxGenEnabled = false
                                alwaysInline = tcConfig.alwaysInline
                            }

                        Phases.time "generate" (fun () ->
                            ilxGenerator.GenerateCode(options, optimized, topAttrs.assemblyAttrs, topAttrs.netModuleAttrs))

                    // The frame's class type parameters move from `<>m0` to `<>x`, as the debugger
                    // instantiates the query class like the frame's: IL numbers class type parameters
                    // before method ones, so the method body's type variables keep their meaning.
                    let classTyparCount = classTypars.Length

                    let rewriteQueryMethod (md: ILMethodDef) =
                        let md =
                            if localsAsParameters || localSlots.IsEmpty then
                                md
                            else
                                parametersToFrameLocals frameLocalSignature localSlots md

                        // The state machine's `this` is a byref to the struct (typed `nativeint` for checking).
                        let md =
                            if isStateMachine then
                                md.With(
                                    parameters =
                                        (md.Parameters
                                         |> List.mapi (fun i p ->
                                             if i = 0 then
                                                 { p with
                                                     Type = ILType.Byref thisILType
                                                 }
                                             else
                                                 p))
                                )
                            else
                                md

                        md.With(genericParams = List.skip classTyparCount md.GenericParams)

                    let queryTypeDefs =
                        codegen.ilTypeDefs
                        |> List.map (replaceFieldPlaceholders fieldPlaceholders)
                        |> List.map replaceAnonymousFieldStores
                        |> List.map (if intrinsics.IsValueCreated then replaceVariableAddresses intrinsics.Value else id)
                        |> List.map (fun td ->
                            if td.Name <> QueryTypeName then
                                td
                            else
                                let queryMethod = td.Methods.FindByName QueryMethodName |> List.exactlyOne

                                if
                                    classTyparCount > 0
                                    && td.Methods.AsList() |> List.exists (fun md -> not (isQueryMethodName md.Name))
                                then
                                    failwith "Expressions that define functions are not supported yet in generic classes"

                                td.With(
                                    genericParams = List.take classTyparCount queryMethod.GenericParams,
                                    methods =
                                        mkILMethods (
                                            td.Methods.AsList()
                                            |> List.map (fun md ->
                                                if isQueryMethodName md.Name then
                                                    rewriteQueryMethod md
                                                else
                                                    md)
                                        )
                                ))

                    // Attributes the runtime lacks, generated into the query as fsc does (e.g.
                    // DynamicDependencyAttribute for an anonymous record's class on .NET Framework).
                    let embeddedTypeDefs = g.tryRemoveEmbeddedILTypeDefs ()

                    let ilModule =
                        let ignoresAccessChecks = ignoresAccessChecksTo g [ frame.AssemblyName ]

                        mkILSimpleModule
                            QueryTypeName
                            (QueryTypeName + ".dll")
                            true
                            (4, 0)
                            false
                            (mkILTypeDefs (fst ignoresAccessChecks :: queryTypeDefs @ embeddedTypeDefs))
                            None
                            None
                            0x0
                            (mkILExportedTypes [])
                            ""
                        |> fun ilModule ->
                            let manifest = ilModule.ManifestOfAssembly

                            { ilModule with
                                Manifest =
                                    Some
                                        { manifest with
                                            CustomAttrsStored = storeILCustomAttrs (mkILCustomAttrs (snd ignoresAccessChecks))
                                        }
                            }

                    let options = writerOptions g.ilg tcConfig.checksumAlgorithm tcConfig.pathMap
                    Phases.time "write" (fun () -> fst (WriteILBinaryInMemory(options, ilModule, id))))

            return
                assembly,
                (match request with
                 | QueryRequest.Expression _
                 | QueryRequest.Declaration _
                 | QueryRequest.AnonymousFieldStore _ -> compiledQueries
                 | QueryRequest.Locals _ -> compiledQueries |> List.filter (fun q -> q.Name <> ""))
        }
        |> Result.mapError inExpression
