/// Tests for FSharp.ExpressionEvaluator.Evaluation: expressions are compiled in the
/// context of methods of this assembly (the "debuggee"), then the produced query method is
/// loaded and invoked with argument values standing in for the frame's.
module FSharp.ExpressionEvaluator.Tests.EvaluationTests

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open Xunit
open FSharp.ExpressionEvaluator
open FSharp.ExpressionEvaluator.Evaluation
open Microsoft.VisualStudio.Debugger.Clr

module EvalFixtures =

    let moduleValue = [ 1; 2; 3 ]

    let private secret = 42

    let mutable moduleCounter = 7

    [<Measure>]
    type m

    [<Measure>]
    type s

    type Ids = int list

    let distance = 3.0<m>

    let ids: Ids = [ 1; 2 ]

    let idsByName: Map<string, Ids> = Map [ "a", ids ]

    /// Parameters whose F# types IL has lost: units of measure and an abbreviation.
    let speed (d: float<m>) (t: float<s>) (route: Ids) = d / t + float route.Length * 1.0<m / s>

    type Odometer() =
        member this.Add(d: float<m>, route: Ids) = d + float route.Length * 1.0<m>
        member this.Add(n: int) = n

    let mutable private privateCounter = 8

    let add (x: int) (y: int) = x + y

    let greet (name: string) = "hello " + name

    let shadowing (moduleValue: int) (set: string) = moduleValue + set.Length

    let withLocals (x: int) =
        let doubled = x * 2
        let label = "n" + string doubled
        doubled + label.Length

    /// A parameter the compiler names: `function`'s argument, `_arg1`.
    let withTemporaries (scale: int) =
        function
        | Some(n: int) -> n * scale
        | None -> 0

    let shadowedOnce (x: int) =
        let x = x + 1
        x * 2

    let shadowedTwice (x: int) =
        let x = x * 10
        let x = string x
        x.Length

    type Counter(start: int) =
        member this.Start = start
        member this.Increment(by: int) = start + by

    type Account(owner: string) =
        let mutable balance = 100

        member this.Deposit(amount: int) =
            balance <- balance + amount
            balance

        member _.Owner = owner

        member this.DepositLater(amount: int) =
            task {
                do! System.Threading.Tasks.Task.Yield()
                balance <- balance + amount
                return this.Owner, balance
            }

    let countersParameter (counter: Counter) (counters: Counter list) = counter.Start + counters.Length

    type Point = { X: int; Y: int }

    type Pair =
        val First: int
        new(first) = { First = first }

    type Shape =
        | Circle of radius: float
        | Rect of float * float

    let withUnions (shape: Shape) (rect: Shape) (result: Result<int, string>) (choice: Choice<int, string>) =
        shape, rect, result, choice

    type Tree<'T> =
        | Leaf
        | Node of 'T * Tree<'T>

    exception Boom of code: int * string

    /// Values of the shapes whose rows' full names Add Watch uses (docs/DESIGN.md §5.4).
    let withShapes
        (tuple: int * string)
        (big: int * int * int * int * int * int * int * int * int)
        (pair: struct (float * char))
        (anon: {| Count: int; Name: string |})
        (xs: int list)
        (array: float[])
        (grid: int[,])
        (m: Map<string, int>)
        (points: Map<Point, string>)
        (s: Set<int>)
        (tree: Tree<int>)
        (error: exn)
        (cell: int ref)
        (boom: Boom)
        =
        ignore (tuple, big, pair, anon, xs, array, grid, m, points, s, tree, error, cell, boom)

    /// Names that F# writes in double backticks: with spaces, and keywords.
    type Odd = { ``my field``: int; ``type``: string }

    type OddUnion =
        | ``My Case`` of ``the value``: int
        | ``Other Case``

    type ``Odd Box`` = { Inside: int }

    let backticks (``my value``: int) (``type``: string) (odd: Odd) (oddUnion: OddUnion) =
        let ``the sum`` = ``my value`` + odd.``my field``
        ``the sum``, ``type``, oddUnion

    /// Immutable fields: a record's and a class's `val`.
    let withFields (point: Point) (pair: Pair) = point.X + pair.First

    [<Struct>]
    type StructPoint = { SX: int; SY: int }

    type Holder = { Inner: StructPoint }

    /// Struct records: a parameter, a field of a record and an array element.
    let withStructRecords (sp: StructPoint) (holder: Holder) (points: StructPoint[]) =
        sp.SX + holder.Inner.SX + points.Length

    let makeClosure () =
        let captured = 5
        fun (x: int) -> captured + x

    /// A mutable local captured by a closure: a ref cell named `count`, in the frame and in the closure.
    let makeCounter (start: int) =
        let mutable count = start

        let bump (by: int) =
            count <- count + by
            count

        bump

    let pairUp (x: 'a) (n: int) = (x, n)

    let largest (xs: 'T list) = List.max xs

    let tupled (pair: int * string) (z: int) =
        let total = fst pair + z
        total

    let withAnonymousRecord (x: int) =
        let r = {| A = x |}
        r.A + 1

    let countOf (r: {| Name: string; Count: int |}) = r.Count

    let withAnonymousRecords (x: int) =
        let r = {| Name = "anon"; Count = x |}
        let inList = [ r ]
        let inOption = Some r
        let s = struct {| A = x; B = "b" |}
        let nested = {| Inner = r; Tag = 'n' |}
        r.Count + inList.Length + s.A + nested.Inner.Count + Option.count inOption

    let withFSharpTypes (xs: int list) (f: int list -> string option) =
        let names = Some [ "a" ]
        let counts = ValueSome xs
        let total = ref 0
        let units = [ () ]
        let pairs = [ (1, Some 'c') ]
        total.Value + xs.Length + names.Value.Length + counts.Value.Length + units.Length + pairs.Length + (f xs).Value.Length

    let anonymousRecordParameter (r: {| Name: string; Count: int |}) (pairs: {| Key: int |} array) = r.Count + pairs.Length

    /// Anonymous records whose fields the debugger edits: one, one inside another, and a struct one.
    let anonymousRecordEdits (r: {| Name: string; Count: int |}) (outer: {| Inner: {| Key: int |}; Tag: char |}) (s: struct {| A: int |}) =
        r.Count + outer.Inner.Key + s.A

    let makeAnonymousRecordClosure () =
        let captured = {| Name = "captured"; Count = 5 |}
        fun (x: int) -> captured.Count + x

    type Bag<'T when 'T: equality>(items: 'T list) =
        member _.Has(x: 'T) = List.contains x items

    let countUp (limit: int) =
        seq {
            for i in 1..limit do
                let square = i * i
                yield square + limit
        }

    let taskSum (x: int) =
        task {
            let doubled = x * 2
            do! System.Threading.Tasks.Task.Yield()
            let label = "n" + string doubled
            return doubled + label.Length + x
        }

    /// Where the task fixtures were when they called `probe`, by label: `MoveNext` and the IL offset in it.
    let probes = Collections.Generic.Dictionary<string, MethodBase * int>()

    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    let probe (label: string) =
        let caller = Diagnostics.StackFrame(1, false)
        lock probes (fun () -> probes[label] <- (caller.GetMethod(), caller.GetILOffset()))

    /// Hoisted variables with scopes of their own, one that shadows a parameter, the variables of
    /// the builder (`for`, `use!`, the awaiters), and `other`, both a local and a hoisted variable.
    let taskScopes (delay: int) (name: string) (items: int list) =
        task {
            probe "start"
            let before = delay * 2
            let mutable counter = 0
            do! System.Threading.Tasks.Task.Yield()
            counter <- counter + before
            let name = name.ToUpperInvariant()
            do! System.Threading.Tasks.Task.Yield()
            probe "shadowed"

            for item in items do
                let squared = item * item
                do! System.Threading.Tasks.Task.Yield()
                probe "loop"
                counter <- counter + squared

            use! other = System.Threading.Tasks.Task.FromResult(new MemoryStream())
            do! System.Threading.Tasks.Task.Yield()
            probe "end"
            return name.Length + counter + int other.Length
        }

    /// Two loops with a hoisted variable of the same name each: the compiler gives the second one
    /// another field name.
    let taskSiblings (items: int list) =
        task {
            let mutable total = 0

            for item in items do
                let squared = item * item
                do! System.Threading.Tasks.Task.Yield()
                probe "first loop"
                total <- total + squared

            for item in items do
                let squared = item * item * item
                do! System.Threading.Tasks.Task.Yield()
                probe "second loop"
                total <- total + squared

            return total
        }

    /// The same in a `seq { }`: each `squared` lives across a `yield`, so it is a field.
    let seqSiblings (items: int list) =
        seq {
            for item in items do
                let squared = item * item
                yield squared
                probe "first seq loop"
                yield squared + 1

            for item in items do
                let squared = item * item * item
                yield squared
                probe "second seq loop"
                yield squared + 1
        }

    /// A state machine of a generic function: a generic struct.
    let taskGeneric (value: 'T) =
        task {
            let items = [ value; value ]
            do! System.Threading.Tasks.Task.Yield()
            probe "generic"
            return items
        }

    type Box<'T>(value: 'T) =
        member this.Value = value
        member this.Get(n: int) = n
        member this.Map<'U>(f: 'T -> 'U) = f value

    /// What byref parameters and locals point to: a struct and a reference type.
    [<Struct>]
    type Slot =
        { mutable Count: int }

        member this.Times(n: int) = this.Count * n

    type Cell = { mutable Value: int }

    let withByrefs (slot: byref<Slot>) (cell: byref<Cell>) (n: int) =
        slot.Count <- slot.Count + n
        cell.Value + n

    let withInref (slot: inref<Slot>) (n: int) = slot.Count + n

    let withOutref (result: outref<int>) (n: int) =
        result <- n
        n

    /// As FSharp.Core's `moveNextRef`: a generic function with a byref parameter.
    let byrefGeneric (x: byref<'T>) (n: int) = n

    /// A local of a byref-like type, which can't be boxed or captured.
    let withSpan (values: int[]) (n: int) =
        let span = System.Span<int>(values)
        let total = span[0] + n
        total

    let withByrefLocal (slots: Slot[]) (n: int) =
        let slot = &slots[0]
        slot.Count <- slot.Count + n
        slot.Count

    /// A frame with 42 variables of many F# shapes, as TestDebuggee's break 1 (44 there). The timings
    /// test measures its Locals query (docs/DESIGN.md §6.9).
    let manyLocals (xs: int list) (name: string) (trip: float<m>) =
        let name = name.ToUpperInvariant()
        let point = { X = 1; Y = 2 }
        let shape = Circle 2.0
        let rect = Rect(1.0, 2.5)
        let opt = Some 42
        let none: int option = None
        let someShape = Some(Circle 1.5)
        let result: Result<int, string> = Error "failed"
        let tuple = (1, "a")
        let structTuple = struct (1.5, 'c')
        let empty: int list = []
        let nested = [ [ 1; 2 ]; [ 3 ] ]
        let longList = [ 1..200 ]
        let array = [| 1.0; 2.5 |]
        let map = Map.ofList [ "one", 1; "two", 2 ]
        let set = Set.ofList [ 3; 1; 2 ]
        let anon = {| Name = "anon"; Count = 3 |}
        let cell = ref 7
        let error = Boom(404, "not found")
        let typedError = Boom(500, "typed")
        let unitValue = ()
        let boxed: obj = box [ 1; 2 ]
        let add = fun (a: int) (b: int) -> a + b
        let created = lazy [ 1; 2 ]
        let pending = lazy 3
        let big = 12345678901234567890123I
        let ``the sum`` = 3 + 4
        let odd = { ``my field`` = 1; ``type`` = "t" }
        let oddUnion = ``My Case`` 7
        let oddBox = { Inside = 2 }
        let dict = Collections.Generic.Dictionary<string, int>()
        let ratio = 2.0
        let text = "a\tb"
        let money = 1.5M
        let letter = 'q'
        let count64 = 5L
        let grid = Array2D.init 2 3 (fun i j -> i * 3 + j)
        let tree = Node(1, Node(2, Leaf))
        let points = Map.ofList [ { X = 1; Y = 2 }, "p" ]
        let big9 = (1, 2, 3, 4, 5, 6, 7, 8, 9)

        ignore (point, shape, rect, opt, none, someShape, result, tuple, structTuple, empty, nested, longList)
        ignore (array, map, set, anon, cell, error, typedError, unitValue, boxed, add, created, pending, big)
        ignore (``the sum``, odd, oddUnion, oddBox, dict, ratio, text, money, letter, count64, grid, tree)
        ignore (points, big9, xs, name, trip)

let private all = BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance ||| BindingFlags.Static

/// What a debuggee process has loaded: the runtime's implementation assemblies, FSharp.Core and this assembly.
let private loadedAssemblies () =
    let isManaged (path: string) =
        try
            AssemblyName.GetAssemblyName path |> ignore
            true
        with _ ->
            false

    let runtimeDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)

    [
        yield! Directory.GetFiles(runtimeDir, "*.dll") |> Array.filter isManaged
        typeof<list<int>>.Assembly.Location
        Assembly.GetExecutingAssembly().Location
    ]

/// A module as the debugger sees it in memory: its metadata blob and its F# resources (with their
/// offsets in the resources directory), nothing else.
let private metadataOnly (path: string) =
    use pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead path)
    let md = pe.GetMetadataReader()
    let metadata = pe.GetMetadata().GetContent() |> Seq.toArray
    let resourcesRva = pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress

    let resources =
        [
            for h in md.ManifestResources do
                let r = md.GetManifestResource h

                if r.Implementation.IsNil && (md.GetString r.Name).StartsWith "FSharp" then
                    let mutable blob = pe.GetSectionData(resourcesRva + int r.Offset).GetReader()
                    let length = blob.ReadInt32()
                    int r.Offset, blob.ReadBytes length
        ]

    DebuggeeImage.Metadata(metadata, resources)

/// Where the debuggee's modules claim to live: directories that do not exist on this machine, as
/// for a remote debuggee, so nothing can be read from disk. The shared framework and the app are
/// in different directories, as in a real process.
let private debuggeePath (path: string) =
    let runtimeDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)
    let dir = if Path.GetDirectoryName path = runtimeDir then @"Z:\debuggee\shared" else @"Z:\debuggee\app"
    Path.Combine(dir, Path.GetFileName path)

/// The debuggee's modules, as metadata only, read from memory as the debugger would. With
/// `framePE` the frame's module (this assembly) is a full image instead.
let private debuggeeModules framePE =
    let self = Assembly.GetExecutingAssembly().Location

    loadedAssemblies ()
    |> List.map (fun path ->
        {
            FileName = debuggeePath path
            Image =
                if framePE && path = self then
                    DebuggeeImage.PE(File.ReadAllBytes path)
                else
                    metadataOnly path
            IsOptional = false
        })

let private session = lazy (EvaluationSession.Create(debuggeeModules false))

let private sessionWithFramePE = lazy (EvaluationSession.Create(debuggeeModules true))

let private fixtures = typeof<EvalFixtures.Counter>.DeclaringType

let private methodOf (t: Type) name = t.GetMethods all |> Array.find (fun m -> m.Name = name)

/// All named locals of a method, from this assembly's portable PDB, as the debugger would read them.
let private pdbLocals (frameMethod: MethodBase) =
    let pdbPath = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb")
    use provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead pdbPath)
    let pdb = provider.GetMetadataReader()
    let handle = MetadataTokens.MethodDefinitionHandle(frameMethod.MetadataToken &&& 0xFFFFFF)

    [
        for scope in pdb.GetLocalScopes handle do
            for v in (pdb.GetLocalScope scope).GetLocalVariables() do
                let local = pdb.GetLocalVariable v

                {
                    Name = pdb.GetString local.Name
                    Slot = local.Index
                    Start = (pdb.GetLocalScope scope).StartOffset
                }
    ]

let private frameOf (frameMethod: MethodBase) =
    {
        AssemblyName = Assembly.GetExecutingAssembly().GetName().Name
        MethodToken = frameMethod.MetadataToken
        LocalSignatureToken =
            match frameMethod.GetMethodBody() with
            | null -> 0
            | body -> body.LocalSignatureMetadataToken
        Opens = []
        Locals = pdbLocals frameMethod
        ILOffset = 0
        MethodIL = [||]
        Aliases = []
        // The stand-in IntrinsicMethods is defined in this assembly.
        IntrinsicsAssembly = Assembly.GetExecutingAssembly().FullName
    }

let private compileWith localsAsParameters (frameMethod: MethodBase) (text: string) =
    session.Value.CompileExpression(frameOf frameMethod, text, localsAsParameters = localsAsParameters)

let private compile frameMethod text = compileWith true frameMethod text

let private run (compiled: Result<CompiledExpression, EvaluationDiagnostic list>) (args: obj list) (text: string) =
    match compiled with
    | Ok compiled ->
        let query = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).GetMethod(compiled.MethodName, all)
        query.Invoke(null, Array.ofList args), compiled.ResultType
    | Error diagnostics -> failwithf "%s: %A" text diagnostics

/// Compiles `text` in the frame of `frameMethod`, runs it with `args` as the frame's this/parameters.
let private evaluate (frameMethod: MethodBase) (args: obj list) (text: string) =
    run (compile frameMethod text) args text

/// As `evaluate`, in a generic frame: the query class and method are instantiated as the frame's.
let private evaluateGeneric (classArgs: Type list) (methodArgs: Type list) (frameMethod: MethodBase) (args: obj list) (text: string) =
    match compile frameMethod text with
    | Ok compiled ->
        let queryType = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName)

        let queryType =
            if classArgs.IsEmpty then queryType else queryType.MakeGenericType(Array.ofList classArgs)

        let query = queryType.GetMethod(compiled.MethodName, all)

        let query =
            if methodArgs.IsEmpty then query else query.MakeGenericMethod(Array.ofList methodArgs)

        query.Invoke(null, Array.ofList args), compiled.ResultType
    | Error diagnostics -> failwithf "%s: %A" text diagnostics

/// As `evaluate`, with the debugger's aliases in scope.
let private evaluateWithAliases aliases (frameMethod: MethodBase) (args: obj list) (text: string) =
    let frame = { frameOf frameMethod with Aliases = aliases }
    run (session.Value.CompileExpression(frame, text, localsAsParameters = true)) args text

[<Fact>]
let ``the session reads every module from memory`` () =
    Assert.All(debuggeeModules false, fun m -> Assert.False(File.Exists m.FileName))
    Assert.Equal((box 3, "int"), evaluate (methodOf fixtures "add") [ 1; 2 ] "List.length moduleValue")

/// Metadata blobs the debugger can give for an assembly that is not loaded, which are not an
/// assembly's metadata: empty, cut short, and garbage.
let private unreadableBlobs =
    let xunit = typeof<FactAttribute>.Assembly.Location

    let cut =
        match metadataOnly xunit with
        | DebuggeeImage.Metadata(metadata, _) -> Array.truncate (metadata.Length / 2) metadata
        | DebuggeeImage.PE _ -> failwith "metadata expected"

    [ "empty", [||]; "cut short", cut; "garbage", Array.init 4096 (fun i -> byte (i * 7919)) ]

/// The metadata of an F# assembly and its F# resources (offsets in the resources directory).
let private fsharpMetadata =
    let compiler = Path.Combine(AppContext.BaseDirectory, "FSharp.ExpressionEvaluator.Compiler.dll")

    match metadataOnly compiler with
    | DebuggeeImage.Metadata(metadata, resources) ->
        Assert.NotEmpty resources
        metadata, resources
    | DebuggeeImage.PE _ -> failwith "metadata expected"

/// A not-loaded assembly as the debugger can give it.
let private notLoaded isOptional image =
    {
        FileName = @"Z:\debuggee\not-loaded\FSharp.ExpressionEvaluator.Compiler.dll"
        Image = image
        IsOptional = isOptional
    }

[<Fact>]
let ``an optional module that can't be imported is left out of the session`` () =
    let add = methodOf fixtures "add"
    let metadata, resources = fsharpMetadata

    let images =
        [
            // An F# assembly that is not loaded: the debugger gives its metadata only, which lists
            // F# resources it doesn't give.
            yield "F# metadata only", DebuggeeImage.Metadata(metadata, [])
            // Its F# resources there, but not readable (the session is built again without it).
            yield "garbage F# resources", DebuggeeImage.Metadata(metadata, [ for offset, _ in resources -> offset, [| 1uy; 2uy; 3uy |] ])
            for name, blob in unreadableBlobs do
                yield name, DebuggeeImage.Metadata(blob, [])
        ]

    for name, image in images do
        use session = EvaluationSession.Create(debuggeeModules false @ [ notLoaded true image ])

        match session.CompileExpression(frameOf add, "x + y", localsAsParameters = true) with
        | Ok compiled -> Assert.Equal("int", compiled.ResultType)
        | Error diagnostics -> failwithf "%s: %A" name diagnostics

    // Not optional, the F# one fails the session, as in the debugger: "Error opening binary file
    // ... end of stream".
    let e =
        Assert.ThrowsAny<exn>(fun () ->
            EvaluationSession.Create(debuggeeModules false @ [ notLoaded false (DebuggeeImage.Metadata(metadata, [])) ])
            |> ignore)

    Assert.Contains("end of stream", e.Message)

[<Fact>]
let ``a metadata blob is checked before it becomes a module`` () =
    for name, metadata in unreadableBlobs do
        Assert.True((assemblyMetadataError metadata).IsSome, name)

    match metadataOnly typeof<FactAttribute>.Assembly.Location with
    | DebuggeeImage.Metadata(metadata, _) -> Assert.Equal(None, assemblyMetadataError metadata)
    | DebuggeeImage.PE _ -> failwith "metadata expected"

/// A process that stops before it uses FSharp.Core: the few runtime assemblies it has loaded and this
/// assembly, and the modules found for what they reference. The debugger gives the metadata of a
/// not-loaded assembly, without its F# resources. This assembly claims to be in `directory`, which is
/// where FSharp.Core's file is looked for.
let private modulesWithoutFSharpCore directory =
    let runtimeDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)
    let self = Assembly.GetExecutingAssembly().Location

    let loaded =
        [ for name in [ "System.Private.CoreLib"; "System.Runtime" ] -> Path.Combine(runtimeDir, name + ".dll") ]
        @ [ self ]

    let references (path: string) =
        use pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead path)
        let md = pe.GetMetadataReader()
        [ for h in md.AssemblyReferences -> (md.GetAssemblyReference h).GetAssemblyName() ]

    let metadataOf (reference: AssemblyName) =
        [ runtimeDir; AppContext.BaseDirectory ]
        |> List.map (fun dir -> Path.Combine(dir, reference.Name + ".dll"))
        |> List.tryFind File.Exists
        |> Option.map (fun path ->
            match metadataOnly path with
            | DebuggeeImage.Metadata(metadata, _) -> metadata
            | DebuggeeImage.PE _ -> failwith "metadata expected")

    let loaded =
        [
            for path in loaded do
                let fileName = if path = self then Path.Combine(directory, Path.GetFileName path) else debuggeePath path

                { FileName = fileName; Image = metadataOnly path; IsOptional = false },
                Path.GetFileNameWithoutExtension path,
                references path
        ]

    [ for m, _, _ in loaded -> m ], ReferencedModules.modules metadataOf loaded

/// The directory of an FSharp.Core that is not the one this process uses: its module version ID differs.
let private otherFSharpCoreDirectory = Path.Combine(AppContext.BaseDirectory, "netfx")

[<Fact>]
let ``FSharp.Core that is not loaded yet is read from its file`` () =
    let loaded, referenced = modulesWithoutFSharpCore AppContext.BaseDirectory
    let moduleNamed name = referenced |> List.find (fun m -> Path.GetFileName m.FileName = name)

    match (moduleNamed "FSharp.Core.dll").Image with
    | DebuggeeImage.PE image -> Assert.Equal<byte>(File.ReadAllBytes(typeof<list<int>>.Assembly.Location), image)
    | DebuggeeImage.Metadata _ -> failwith "FSharp.Core was not read from its file"

    // Only FSharp.Core references netstandard, and only netstandard names the assembly of WebClient,
    // which FSharp.Core extends: without it, FSharp.Core's namespaces are not open.
    for name in [ "netstandard.dll"; "System.Net.WebClient.dll" ] do
        Assert.DoesNotContain(loaded, fun m -> Path.GetFileName m.FileName = name)
        moduleNamed name |> ignore

    use session = EvaluationSession.Create(loaded @ referenced)
    let frame = frameOf (methodOf fixtures "add")

    let resultType (compiled: Result<CompiledExpression, EvaluationDiagnostic list>) =
        match compiled with
        | Ok compiled -> compiled.ResultType
        | Error diagnostics -> failwithf "%A" diagnostics

    Assert.Equal("int", resultType (session.CompileExpression(frame, "x + y")))
    Assert.Equal("int list", resultType (session.CompileExpression(frame, "[ x ] |> List.map (fun i -> i + y)")))
    Assert.Equal("string", resultType (session.CompileStatement(frame, "let a = \"x\"")))

    match session.CompileLocals(frame, false) with
    | Ok compiled ->
        let names = compiled.Locals |> List.map _.Name
        Assert.Contains("x", names)
        Assert.Contains("y", names)
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``a session without the debuggee's FSharp.Core is not built with the evaluator's own`` () =
    // No file beside the debuggee's modules, and a file that is another FSharp.Core. The compiler
    // would take the FSharp.Core beside itself, which is there in this test.
    for directory in [ @"Z:\debuggee\app"; otherFSharpCoreDirectory ] do
        let loaded, referenced = modulesWithoutFSharpCore directory
        let build = Threading.Tasks.Task.Run(fun () -> EvaluationSession.Create(loaded @ referenced))

        match SessionBuild.state build (TimeSpan.FromMinutes 1.0) with
        | SessionBuild.Failed(FSharpCoreNotAvailable as e) -> Assert.Contains("has not loaded FSharp.Core yet", e.Message)
        | state -> failwithf "%A" state

[<Fact>]
let ``the directories of modules leave out modules without a full path`` () =
    let paths = [ @"C:\app\a.dll"; @"c:\APP\b.dll"; "Dynamic#1"; ""; @"C:\shared\c.dll" ]
    Assert.Equal<string list>([ @"C:\app"; @"C:\shared" ], ReferencedModules.directoriesOf paths)

[<Fact>]
let ``a failed session build answers at once, without its exception`` () =
    let failed = Threading.Tasks.Task.Run(fun () -> failwith "import failed": int)
    let sw = Diagnostics.Stopwatch.StartNew()

    for _ in 1..2 do
        match SessionBuild.state failed (TimeSpan.FromSeconds 10.0) with
        | SessionBuild.Failed e -> Assert.Equal("import failed", e.Message)
        | state -> failwithf "%A" state

    Assert.True(sw.Elapsed < TimeSpan.FromSeconds 5.0, $"{sw.Elapsed}")

    let building = Threading.Tasks.TaskCompletionSource<int>()
    Assert.Equal(SessionBuild.Building, SessionBuild.state building.Task (TimeSpan.FromMilliseconds 10.0))
    building.SetResult 3
    Assert.Equal(SessionBuild.Ready 3, SessionBuild.state building.Task (TimeSpan.FromMilliseconds 10.0))

[<Fact>]
let ``constant expression`` () =
    Assert.Equal((box 3, "int"), evaluate (methodOf fixtures "add") [ 1; 2 ] "1 + 2")

[<Fact>]
let ``parameters of the frame`` () =
    Assert.Equal((box 7, "int"), evaluate (methodOf fixtures "add") [ 3; 4 ] "x + y")
    Assert.Equal((box "hello you!", "string"), evaluate (methodOf fixtures "greet") [ "you" ] "greet name + \"!\"")

[<Fact>]
let ``module values and FSharp.Core functions`` () =
    Assert.Equal((box 3, "int"), evaluate (methodOf fixtures "add") [ 0; 0 ] "moduleValue |> List.length")
    Assert.Equal((box [ 2; 4; 6 ], "int list"), evaluate (methodOf fixtures "add") [ 2; 0 ] "moduleValue |> List.map (fun i -> i * x)")

[<Fact>]
let ``private module values are accessible from the frame's module`` () =
    Assert.Equal((box 42, "int"), evaluate (methodOf fixtures "add") [ 0; 0 ] "secret")

[<Fact>]
let ``mutable module values`` () =
    Assert.Equal((box 7, "int"), evaluate (methodOf fixtures "add") [ 0; 0 ] "moduleCounter")
    Assert.Equal((box 8, "int"), evaluate (methodOf fixtures "add") [ 0; 0 ] "privateCounter")

[<Fact>]
let ``results carry their F# type when it says more than the CLR type`` () =
    let fsharpType text =
        match compile (methodOf fixtures "add") text with
        | Ok compiled -> compiled.FSharpType
        | Error diagnostics -> failwithf "%s: %A" text diagnostics

    Assert.Equal(Some "float<m>", fsharpType "distance")
    Assert.Equal(Some "float<m/s>", fsharpType "distance / 1.5<s>")
    Assert.Equal(Some "float<m> list", fsharpType "[ distance ]")
    Assert.Equal(Some "float<m>[,]", fsharpType "Array2D.create 1 1 distance")
    Assert.Equal(Some "Ids", fsharpType "ids")
    Assert.Equal(Some "Map<string, Ids>", fsharpType "idsByName")
    Assert.Equal(Some "int * Ids", fsharpType "x, ids")
    // What the CLR type already says: FSharp.Core's abbreviations, measures erased by arithmetic.
    Assert.Equal(None, fsharpType "moduleValue")
    Assert.Equal(None, fsharpType "float distance")
    Assert.Equal(None, fsharpType "Map [ \"a\", 1 ]")
    Assert.Equal(None, fsharpType "List.length ids")

/// The top-level code of a file, in the `<StartupCode$…>` type named `typeName`.
let private startupFrame typeName =
    typeof<EvalFixtures.Counter>.Assembly.GetTypes()
    |> Array.find (fun t -> t.FullName.EndsWith("$" + typeName))
    |> _.TypeInitializer

[<Fact>]
let ``top-level code sees its module's mutable values`` () =
    let frame = startupFrame "FSharp.ExpressionEvaluator.Tests.StartupFixture"
    Assert.Equal((box 9, "int"), evaluate frame [] "startupCounter")
    Assert.Equal((box 10, "int"), evaluate frame [] "hiddenCounter")

[<Fact>]
let ``top-level code of a namespace sees the mutable values of the modules it sets`` () =
    let frame = startupFrame "NamespaceStartupFixture"
    Assert.Equal((box 11, "int"), evaluate frame [] "firstCounter")
    Assert.Equal((box 13, "int"), evaluate frame [] "nestedCounter")
    Assert.Equal((box 12, "int"), evaluate frame [] "secondCounter")

    match compile frame "helper ()" with
    | Ok _ -> failwith "Helpers sets no values, so it should not be opened"
    | Error _ -> ()

/// The assemblies a query references, by name, and the types it defines.
let private referencesAndTypes (assembly: byte[]) =
    use pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(assembly))
    let md = pe.GetMetadataReader()

    [ for h in md.AssemblyReferences -> md.GetString (md.GetAssemblyReference h).Name ],
    [ for h in md.TypeDefinitions -> md.GetString (md.GetTypeDefinition h).Name ]

/// A .NET Framework process: mscorlib, with the System.Runtime and netstandard facades only
/// referenced, and the netstandard2.0 FSharp.Core. Its frame is List.length in FSharp.Core.
let private netfxSession =
    lazy
        (let framework =
            Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.Windows, @"Microsoft.NET\Framework64\v4.0.30319")

         let fsharpCore = Path.Combine(AppContext.BaseDirectory, "netfx", "FSharp.Core.dll")

         let modules =
             [
                 for name in [ "mscorlib"; "System"; "System.Core"; "System.Numerics"; "System.Runtime"; "netstandard" ] do
                     Path.Combine(framework, name + ".dll"), @"Z:\debuggee\framework"

                 fsharpCore, @"Z:\debuggee\app"
             ]
             |> List.map (fun (path, dir) ->
                 {
                     FileName = Path.Combine(dir, Path.GetFileName path)
                     Image = metadataOnly path
                     IsOptional = false
                 })

         let lengthToken =
             use pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead fsharpCore)
             let md = pe.GetMetadataReader()

             md.TypeDefinitions
             |> Seq.map md.GetTypeDefinition
             |> Seq.filter (fun t -> md.GetString t.Name = "ListModule")
             |> Seq.collect _.GetMethods()
             |> Seq.find (fun h -> md.GetString (md.GetMethodDefinition h).Name = "Length")
             |> fun h -> MetadataTokens.GetToken(MethodDefinitionHandle.op_Implicit h: EntityHandle)

         let frame =
             {
                 AssemblyName = "FSharp.Core"
                 MethodToken = lengthToken
                 LocalSignatureToken = 0
                 Opens = []
                 Locals = []
                 ILOffset = 0
                 MethodIL = [||]
                 Aliases = []
                 IntrinsicsAssembly = ""
             }

         EvaluationSession.Create modules, frame)

let private compileNetfx text =
    let session, frame = netfxSession.Value

    match session.CompileExpression(frame, text) with
    | Ok compiled -> referencesAndTypes compiled.Assembly
    | Error diagnostics -> failwithf "%s: %A" text diagnostics

[<Fact>]
let ``queries in a .NET Framework debuggee reference mscorlib, not System.Runtime`` () =
    // The query couldn't run there if it referenced System.Runtime, which such a process never loads.
    let references, _ = compileNetfx "[ 1; 2 ] |> List.map string |> String.concat \",\""
    Assert.Contains("mscorlib", references)
    Assert.DoesNotContain("System.Runtime", references)

[<Fact>]
let ``queries define the attributes .NET Framework lacks`` () =
    // An anonymous record's class carries DynamicDependencyAttribute, which mscorlib doesn't have.
    let _, types = compileNetfx "{| Name = \"a\"; Count = 1 |}"
    Assert.Contains("DynamicDependencyAttribute", types)

[<Fact>]
let ``this and parameters of an instance member`` () =
    let increment = methodOf typeof<EvalFixtures.Counter> "Increment"
    let counter = EvalFixtures.Counter 10
    Assert.Equal((box 15, "int"), evaluate increment [ counter; 2 ] "this.Start + by + 3")

[<Fact>]
let ``errors are reported with F# diagnostics`` () =
    match compile (methodOf fixtures "add") "undefinedThing + x" with
    | Ok _ -> failwith "expected an error"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 39)

[<Fact>]
let ``locals of the frame`` () =
    let withLocals = methodOf fixtures "withLocals"
    let locals = (frameOf withLocals).Locals |> List.map _.Name
    Assert.Equal<string list>([ "doubled"; "label" ], locals)
    // With localsAsParameters the locals follow the parameters: x, doubled, label.
    Assert.Equal((box 11, "int"), evaluate withLocals [ 3; 6; "n6" ] "doubled + label.Length + x")

[<Fact>]
let ``the query method starts its locals with the frame's local signature`` () =
    let withLocals = methodOf fixtures "withLocals"

    match compileWith false withLocals "doubled + x" with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        let query = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).GetMethod(compiled.MethodName, all)
        let frameLocals = withLocals.GetMethodBody().LocalVariables |> Seq.map _.LocalType.FullName |> List.ofSeq
        let queryLocals = query.GetMethodBody().LocalVariables |> Seq.map _.LocalType.FullName |> List.ofSeq

        Assert.Equal<string list>(frameLocals, List.truncate frameLocals.Length queryLocals)
        Assert.Equal(1, query.GetParameters().Length)
        // Invoked directly the frame's locals are zero-initialized: doubled = 0.
        Assert.Equal(box 5, query.Invoke(null, [| box 5 |]))

[<Fact>]
let ``with a full image of the frame's module the local signature comes from the method body`` () =
    let withLocals = methodOf fixtures "withLocals"
    let frame = { frameOf withLocals with LocalSignatureToken = 0 }

    match sessionWithFramePE.Value.CompileExpression(frame, "doubled + label.Length + x", localsAsParameters = true) with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        let query = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).GetMethod(compiled.MethodName, all)
        Assert.Equal(box 11, query.Invoke(null, [| box 3; box 6; box "n6" |]))

[<Fact>]
let ``captured values of a closure frame`` () =
    let closure = EvalFixtures.makeClosure ()
    let invoke = closure.GetType().GetMethod("Invoke", [| typeof<int> |])
    Assert.Equal((box 6, "int"), evaluate invoke [ closure; 1 ] "captured + x")
    Assert.Equal((box 15, "int"), evaluate invoke [ closure; 1 ] "([ 1 .. x ] |> List.map (fun i -> i + captured) |> List.sum) + 9")

[<Fact>]
let ``let fields of a class member frame`` () =
    let deposit = methodOf typeof<EvalFixtures.Account> "Deposit"
    let account = EvalFixtures.Account "ann"
    Assert.Equal((box 110, "int"), evaluate deposit [ account; 10 ] "balance + amount")
    Assert.Equal((box "ann!", "string"), evaluate deposit [ account; 10 ] "owner + \"!\"")

[<Fact>]
let ``frame values shadow the opened modules`` () =
    // `moduleValue` of the frame's own module, `set` of FSharp.Core
    let shadowing = methodOf fixtures "shadowing"
    Assert.Equal((box 7, "int"), evaluate shadowing [ 4; "abc" ] "moduleValue + set.Length")

[<Fact>]
let ``generic results are fixed to obj`` () =
    let add = methodOf fixtures "add"
    let value, ty = evaluate add [ 0; 0 ] "[]"
    Assert.Equal("obj list", ty)
    Assert.Equal<obj list>([], value :?> obj list)
    Assert.Equal((null, "obj option"), evaluate add [ 0; 0 ] "None")

[<Fact>]
let ``the exception alias`` () =
    IntrinsicMethods.Exception <- InvalidOperationException "boom"

    let exceptionAlias =
        {
            Name = "$exception"
            Kind = AliasKind.Exception
            TypeName = typeof<InvalidOperationException>.AssemblyQualifiedName
            IsMutable = false
        }

    let value, ty =
        evaluateWithAliases [ exceptionAlias ] (methodOf fixtures "add") [ 1; 2 ] "$exception.Message + string x"

    Assert.Equal(box "boom1", value)
    Assert.Equal("string", ty)

    let value, ty = evaluateWithAliases [ exceptionAlias ] (methodOf fixtures "add") [ 1; 2 ] "$exception"
    Assert.IsType<InvalidOperationException>(value) |> ignore
    Assert.Equal("System.InvalidOperationException", ty)

[<Fact>]
let ``return value aliases`` () =
    IntrinsicMethods.ReturnValues <- [ box 10; box "ignored"; box 30 ]

    let returnValue name =
        {
            Name = name
            Kind = AliasKind.ReturnValue
            TypeName = "System.Int32"
            IsMutable = false
        }

    Assert.Equal(
        (box 41, "int"),
        evaluateWithAliases
            [ returnValue "$ReturnValue"; returnValue "$ReturnValue2" ]
            (methodOf fixtures "add")
            [ 1; 2 ]
            "$ReturnValue + $ReturnValue2 + x"
    )

[<Fact>]
let ``object ids and user variables`` () =
    IntrinsicMethods.Variables["$1"] <- box [ 1; 2; 3 ]
    IntrinsicMethods.Variables["total"] <- box 5

    let aliases =
        [
            {
                Name = "$1"
                Kind = AliasKind.ObjectId
                TypeName = typeof<int list>.AssemblyQualifiedName
                IsMutable = false
            }
            {
                Name = "total"
                Kind = AliasKind.Variable
                TypeName = typeof<int>.FullName
                IsMutable = false
            }
        ]

    let add = methodOf fixtures "add"
    Assert.Equal((box 11, "int"), evaluateWithAliases aliases add [ 1; 2 ] "List.sum $1 + total")
    // `$1` inside literals and comments is left alone
    Assert.Equal((box "$1 3", "string"), evaluateWithAliases aliases add [ 1; 2 ] "\"$1 \" + string $1.Length // $1")

/// A statement of the Immediate window, run in a frame with the debugger's aliases.
let private executeWithAliases aliases (frameMethod: MethodBase) (args: obj list) (text: string) =
    let frame = { frameOf frameMethod with Aliases = aliases }
    run (session.Value.CompileStatement(frame, text, localsAsParameters = true)) args text

/// The alias the debugger lists for a variable declared through CreateVariable: its type and
/// whether its custom type info says it is mutable.
let private declaredAlias name =
    let t, payloadId, payload = IntrinsicMethods.Created[name]

    {
        Name = name
        Kind = AliasKind.Variable
        TypeName = t.AssemblyQualifiedName
        IsMutable =
            match FSharp.ExpressionEvaluator.FSharpTypes.Variable.tryDecode payloadId payload with
            | Some(isMutable, _) -> isMutable
            | None -> false
    }

[<Fact>]
let ``Immediate-window declarations create debugger variables`` () =
    let add = methodOf fixtures "add"

    // The value is returned, and stored in a variable of its type.
    Assert.Equal((box [ "1"; "2" ], "string list"), executeWithAliases [] add [ 1; 2 ] "let digits = [ x; y ] |> List.map string")
    let t, payloadId, payload = IntrinsicMethods.Created["digits"]
    Assert.Equal(typeof<string list>, t)
    Assert.Equal(Some(false, "string list"), FSharp.ExpressionEvaluator.FSharpTypes.Variable.tryDecode payloadId payload)
    Assert.Equal(box [ "1"; "2" ], IntrinsicMethods.GetObjectByAlias "digits")

    // Later expressions read it by name.
    let digits = declaredAlias "digits"
    Assert.Equal((box "12", "string"), evaluateWithAliases [ digits ] add [ 1; 2 ] "String.concat \"\" digits")

    // A declared type, and `let mutable`.
    Assert.Equal((box 5L, "int64"), executeWithAliases [] add [ 1; 2 ] "let mutable count: int64 = 5L")
    Assert.Equal(Some(true, "int64"), (let _, id, p = IntrinsicMethods.Created["count"] in FSharp.ExpressionEvaluator.FSharpTypes.Variable.tryDecode id p))

    // `let ... in` is an expression, not a declaration.
    Assert.Equal((box 4, "int"), executeWithAliases [] add [ 1; 2 ] "let z = x + y in z + 1")
    Assert.False(IntrinsicMethods.Created.ContainsKey "z")

    // An error in the value is the declaration's.
    match session.Value.CompileStatement(frameOf add, "let bad = undefinedName + 1", localsAsParameters = true) with
    | Error(d :: _) -> Assert.Equal(39, d.Number)
    | other -> failwithf "%A" other

[<Fact>]
let ``assignment to Immediate-window variables`` () =
    let add = methodOf fixtures "add"
    executeWithAliases [] add [ 1; 2 ] "let mutable total2 = 10" |> ignore
    executeWithAliases [] add [ 1; 2 ] "let fixed2 = 20" |> ignore
    let aliases = [ declaredAlias "total2"; declaredAlias "fixed2" ]
    Assert.True(aliases[0].IsMutable)

    // A mutable variable is assigned with `<-`, through its address.
    executeWithAliases aliases add [ 1; 2 ] "total2 <- total2 + x" |> ignore
    Assert.Equal(box 11, IntrinsicMethods.GetObjectByAlias "total2")

    // An immutable one isn't, as in F#; an edit of its row (an assignment) can change it.
    match session.Value.CompileStatement({ frameOf add with Aliases = aliases }, "fixed2 <- 1", localsAsParameters = true) with
    | Error(d :: _) -> Assert.Equal(27, d.Number)
    | other -> failwithf "%A" other

    let frame = { frameOf add with Aliases = aliases }

    match session.Value.CompileAssignment(frame, "fixed2", "y * 100", localsAsParameters = true) with
    | Ok compiled -> run (Ok compiled) [ 1; 2 ] "fixed2 <- y * 100" |> ignore
    | Error d -> failwithf "%A" d

    Assert.Equal(box 200, IntrinsicMethods.GetObjectByAlias "fixed2")

    // A variable's row can be edited: its result is not read-only.
    match session.Value.CompileExpression(frame, "fixed2", localsAsParameters = true) with
    | Ok compiled -> Assert.False(compiled.ReadOnlyResult)
    | Error d -> failwithf "%A" d

[<Fact>]
let ``a variable of a type its expression defines is declared as obj`` () =
    let add = methodOf fixtures "add"
    let message, ty = executeWithAliases [] add [ 1; 2 ] "let point3 = {| X = x; Y = y |}"
    Assert.Equal("string", ty)
    Assert.StartsWith("point3 is declared as obj: its type, {| X: int; Y: int |}, is defined by this expression", string message)
    let t, _, _ = IntrinsicMethods.Created["point3"]
    Assert.Equal(typeof<obj>, t)
    // It reads back as obj, and its members are still there through reflection.
    let point3 = declaredAlias "point3"
    Assert.Equal((box 1, "obj"), evaluateWithAliases [ point3 ] add [ 1; 2 ] "point3.GetType().GetProperty(\"X\").GetValue point3")

[<Fact>]
let ``an alias of a type the session can't find reads as obj`` () =
    IntrinsicMethods.Variables["$2"] <- box "x"

    let alias =
        {
            Name = "$2"
            Kind = AliasKind.ObjectId
            TypeName = "No.Such.Type, NoSuchAssembly"
            IsMutable = false
        }

    Assert.Equal((box "x", "obj"), evaluateWithAliases [ alias ] (methodOf fixtures "add") [ 1; 2 ] "$2")

[<Fact>]
let ``generic method frames`` () =
    let pairUp = methodOf fixtures "pairUp"
    let evaluate = evaluateGeneric [] [ typeof<string> ] pairUp [ "hi"; 2 ]
    Assert.Equal((box ("hi", 3), "'a * int"), evaluate "(x, n + 1)")
    Assert.Equal((box "String", "string"), evaluate "typeof<'a>.Name")

[<Fact>]
let ``generic class frames`` () =
    let boxType = typedefof<EvalFixtures.Box<_>>
    let get = methodOf boxType "Get"
    let evaluate = evaluateGeneric [ typeof<string> ] [] get [ EvalFixtures.Box "v"; 2 ]
    Assert.Equal((box ("v", 2), "'T * int"), evaluate "(value, n)")
    Assert.Equal((box "v!", "string"), evaluate "string this.Value + \"!\"")
    Assert.Equal((box [ "v"; "v" ], "'T list"), evaluate "[ 1..n ] |> List.map (fun _ -> value)")

[<Fact>]
let ``generic methods of generic classes`` () =
    let map = methodOf typedefof<EvalFixtures.Box<_>> "Map"
    let f = fun (s: string) -> s.Length

    Assert.Equal(
        (box (1, "v"), "'U * 'T"),
        evaluateGeneric [ typeof<string> ] [ typeof<int> ] map [ EvalFixtures.Box "v"; f ] "(f value, value)"
    )

/// The state machine of a `task` in `owner.name` (a generated struct), boxed, with fields set.
let private stateMachine (owner: Type) (name: string) (fields: (string * obj) list) =
    let t =
        owner.GetNestedTypes all
        |> Array.find (fun t -> t.IsValueType && t.Name.StartsWith(name + "@"))

    let machine = Activator.CreateInstance t

    for field, value in fields do
        t.GetField(field, all).SetValue(machine, value)

    t.GetMethod("MoveNext", all), machine

/// Default values for the frame's named locals, which follow the parameters with localsAsParameters.
let private localDefaults (frameMethod: MethodBase) =
    let types = frameMethod.GetMethodBody().LocalVariables

    (frameOf frameMethod).Locals
    |> List.map (fun l ->
        let ty = types[l.Slot].LocalType
        if ty.IsValueType then Activator.CreateInstance ty else null)

[<Fact>]
let ``hoisted variables of a task state machine`` () =
    let moveNext, machine =
        stateMachine fixtures "taskSum" [ "x", box 3; "doubled", box 6 ]

    // `label` is a local of MoveNext; `x` and `doubled` are fields of the state machine.
    Assert.Equal<string list>([ "label" ], (frameOf moveNext).Locals |> List.map _.Name)
    Assert.Equal((box 11, "int"), evaluate moveNext [ machine; "n6" ] "doubled + label.Length + x")

    // The state machine's plumbing is not visible.
    for plumbing in [ "ResumptionPoint"; "Data"; "this" ] do
        match compile moveNext plumbing with
        | Ok _ -> failwithf "%s should not be in scope" plumbing
        | Error _ -> ()

[<Fact>]
let ``a task in a class member sees the member's this and the class's fields`` () =
    let account = EvalFixtures.Account "ann"

    let moveNext, machine =
        stateMachine fixtures "DepositLater" [ "this", box account; "amount", box 5 ]

    let args = machine :: localDefaults moveNext

    Assert.Equal(
        (box "ann 105 ann", "string"),
        evaluate moveNext args "owner + \" \" + string (balance + amount) + \" \" + this.Owner"
    )

[<Fact>]
let ``variables of a seq state machine`` () =
    let generator =
        fixtures.GetNestedTypes all |> Array.find (fun t -> t.Name.StartsWith "countUp@")

    let machine = Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject generator
    generator.GetField("limit", all).SetValue(machine, 3)
    let generateNext = generator.GetMethod("GenerateNext", all)

    // GenerateNext(this, next), then its named locals
    let locals =
        (frameOf generateNext).Locals
        |> List.map (fun l ->
            match l.Name with
            | "i" -> box 2
            | "square" -> box 4
            | _ -> null)

    Assert.Equal((box 9, "int"), evaluate generateNext (machine :: null :: locals) "limit + i + square")

    for plumbing in [ "pc"; "current"; "redirectTo"; "this" ] do
        match compile generateNext plumbing with
        | Ok _ -> failwithf "%s should not be in scope" plumbing
        | Error _ -> ()


[<Fact>]
let ``the debugger's own format specifiers are split off, users' are F#`` () =
    let add = methodOf fixtures "add"

    let specifiers text =
        match compile add text with
        | Ok compiled -> compiled.ResultType, compiled.FormatSpecifiers
        | Error diagnostics -> failwithf "%s: %A" text diagnostics

    // The full names of Raw View, Results View and Dynamic View rows.
    Assert.Equal(("int", [ "raw" ]), specifiers "x, raw")
    Assert.Equal(("int", [ "results"; "raw" ]), specifiers "x + y , results,raw")
    Assert.Equal(("string", [ "raw" ]), specifiers "\"a, raw\", raw")
    Assert.Equal(("int list", [ "dynamic" ]), specifiers "[ x, y ] |> List.map fst, dynamic")
    // Not specifiers: a tuple, and a tuple in parentheses
    Assert.Equal(("int * int", []), specifiers "x, y")
    Assert.Equal(("int * int", []), specifiers "(x, y)")
    Assert.Equal((box (3, 4), "int * int"), evaluate add [ 3; 4 ] "x, y")

    // The C# debugger's other specifiers are not F#: `h` is a name here, and not defined.
    for text in [ "x, h"; "x, nq"; "x, nse"; "x, view(simple)" ] do
        match compile add text with
        | Ok compiled -> failwithf "%s compiled, with %A" text compiled.FormatSpecifiers
        | Error _ -> ()

[<Fact>]
let ``result properties`` () =
    let properties frameMethod text =
        match compile frameMethod text with
        | Ok c -> c.PotentialSideEffect, c.ReadOnlyResult, c.BoolResult
        | Error diagnostics -> failwithf "%s: %A" text diagnostics

    let add = methodOf fixtures "add"
    let increment = methodOf typeof<EvalFixtures.Counter> "Increment"

    // (side effects, read-only, bool)
    Assert.Equal((false, false, false), properties add "x")
    Assert.Equal((false, true, false), properties add "x + y")
    Assert.Equal((false, true, true), properties add "x > y && not (y = 0)")
    Assert.Equal((false, true, false), properties add "string x + string (moduleValue |> List.length)")
    Assert.Equal((false, true, false), properties add "fst (x, y)")
    Assert.Equal((false, true, false), properties increment "this.Start + by")
    Assert.Equal((true, true, false), properties add "greet \"you\"")
    Assert.Equal((true, true, false), properties add "moduleValue |> List.map (fun i -> i + x)")
    Assert.Equal((true, true, false), properties add "System.Text.StringBuilder()")
    Assert.Equal((true, true, false), properties add "\"abc\".ToUpper()")
    Assert.Equal((false, true, false), properties add "\"abc\".Length")

let private assign localsAsParameters (frameMethod: MethodBase) target value =
    match session.Value.CompileAssignment(frameOf frameMethod, target, value, localsAsParameters = localsAsParameters) with
    | Ok compiled -> compiled
    | Error diagnostics -> failwithf "%s <- %s: %A" target value diagnostics

let private queryMethod (compiled: CompiledExpression) =
    Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).GetMethod(compiled.MethodName, all)

[<Fact>]
let ``assignment to fields of this`` () =
    let deposit = methodOf typeof<EvalFixtures.Account> "Deposit"
    let account = EvalFixtures.Account "ann"
    let compiled = assign true deposit "balance" "amount * 7"
    Assert.True compiled.PotentialSideEffect
    Assert.Equal("unit", compiled.ResultType)
    (queryMethod compiled).Invoke(null, [| box account; box 6 |]) |> ignore
    Assert.Equal(42, account.Deposit 0)

[<Fact>]
let ``assignment to immutable fields, as the debugger edits values`` () =
    let withFields = methodOf fixtures "withFields"
    let point = { EvalFixtures.X = 1; EvalFixtures.Y = 2 }
    let pair = EvalFixtures.Pair 3
    let args = [| box point; box pair |]

    (queryMethod (assign true withFields "point.X" "10")).Invoke(null, args) |> ignore
    (queryMethod (assign true withFields "pair.First" "30")).Invoke(null, args) |> ignore
    Assert.Equal(10, point.X)
    Assert.Equal(30, pair.First)

    // Expressions still can't assign them, as in source.
    match compile withFields "point.X <- 5" with
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 5)
    | Ok _ -> failwith "'point.X <- 5' should not check"

[<Fact>]
let ``assignment to fields of struct records`` () =
    let frameMethod = methodOf fixtures "withStructRecords"
    let holder: EvalFixtures.Holder = { Inner = { SX = 1; SY = 2 } }
    let points: EvalFixtures.StructPoint[] = [| { SX = 3; SY = 4 } |]
    let args = [| box ({ SX = 5; SY = 6 }: EvalFixtures.StructPoint); box holder; box points |]

    (queryMethod (assign true frameMethod "points[0].SX" "20")).Invoke(null, args) |> ignore
    Assert.Equal(20, points[0].SX)
    Assert.Equal(4, points[0].SY)

    // The parameter: a store through its address (ldarga.s 0), not to a copy. Reflection passes a
    // copy of the struct, so the store is checked in the IL.
    let il = (queryMethod (assign true frameMethod "sp.SX" "30")).GetMethodBody().GetILAsByteArray()
    Assert.Equal<byte list>([ 0x0Fuy; 0x00uy ], il |> Array.take 2 |> List.ofArray)
    Assert.Contains(0x7Duy, il)

    // A struct in an immutable field has no address: F# would store to a copy. The edit fails with
    // FS0257 and doesn't lose the value without a word.
    match session.Value.CompileAssignment(frameOf frameMethod, "holder.Inner.SX", "10", localsAsParameters = true) with
    | Ok _ -> failwith "holder.Inner.SX should not compile"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 257)

[<Fact>]
let ``the result provider's full names of union case fields compile`` () =
    let withUnions = methodOf fixtures "withUnions"
    let args =
        [ box (EvalFixtures.Circle 2.0); box (EvalFixtures.Rect(1.0, 2.5)); box (Ok 7: Result<int, string>); box (Choice2Of2 "b": Choice<int, string>) ]
    let shape = "FSharp.ExpressionEvaluator.Tests.EvaluationTests.EvalFixtures.Shape"

    Assert.Equal((box 2.0, "float"), evaluate withUnions args $"(match shape with {shape}.Circle x -> x | _ -> failwith \"not Circle\")")
    Assert.Equal((box 2.5, "float"), evaluate withUnions args $"(match rect with {shape}.Rect (_, x) -> x | _ -> failwith \"not Rect\")")
    // FSharp.Core's cases, qualified by their F# type name.
    Assert.Equal((box 7, "int"), evaluate withUnions args "(match result with Result.Ok x -> x | _ -> failwith \"not Ok\")")
    Assert.Equal((box "b", "string"), evaluate withUnions args "(match choice with Choice.Choice2Of2 x -> x | _ -> failwith \"not Choice2Of2\")")

[<Fact>]
let ``the result provider's full names of other rows compile`` () =
    let withShapes = methodOf fixtures "withShapes"
    let point x : EvalFixtures.Point = { X = x; Y = 0 }

    // A curried function's tuple parameters are flattened (`tuple_0`, `tuple_1`); the tuples are
    // locals, after the parameters.
    let args =
        [ box 1
          box "a"
          yield! [ for i in 1..9 -> box i ]
          box (struct (1.5, 'c'))
          box {| Count = 3; Name = "anon" |}
          box [ 1; 2; 3 ]
          box [| 1.0; 2.5 |]
          box (Array2D.init 2 3 (fun i j -> i * 3 + j))
          box (Map.ofList [ "one", 1; "two", 2 ])
          box (Map.ofList [ point 2, "b"; point 1, "a" ])
          box (Set.ofList [ 3; 1; 2 ])
          box (EvalFixtures.Node(1, EvalFixtures.Node(2, EvalFixtures.Leaf)))
          box (EvalFixtures.Boom(404, "not found"))
          box (ref 7)
          box (EvalFixtures.Boom(500, "typed"))
          box (1, "a")
          box (1, 2, 3, 4, 5, 6, 7, 8, 9) ]

    let check (expected: obj) (fullName: string) = Assert.Equal(expected, fst (evaluate withShapes args fullName))
    // Tuples, the items past the seventh in `Rest`; struct tuples, which have no `Item1` in F#, by
    // position; anonymous records.
    check 1 "tuple.Item1"
    check "a" "tuple.Item2"
    check 8 "big.Rest.Item1"
    check 9 "big.Rest.Item2"
    check 1.5 "(let struct (x, _) = pair in x)"
    check 'c' "(let struct (_, x) = pair in x)"
    check 3 "anon.Count"
    // List items, array elements, and a two-dimensional array's (C# writes them `grid[1, 2]`).
    check 2 "xs[1]"
    check 2.5 "array[1]"
    check 5 "grid[1, 2]"
    // Map entries by a key that formats as a literal, others by position; Set items by position.
    check 2 "m[\"two\"]"
    check "b" "(Seq.item 1 points).Value"
    check 2 "Seq.item 1 s"
    // A generic union's case fields, by its path without the arity.
    let tree = "FSharp.ExpressionEvaluator.Tests.EvaluationTests.EvalFixtures.Tree"
    check 1 $"(match tree with {tree}.Node (x, _) -> x | _ -> failwith \"not Node\")"
    // An F# exception's fields, by its pattern, as the value is typed `exn`; a ref cell's contents.
    let boom = "FSharp.ExpressionEvaluator.Tests.EvaluationTests.EvalFixtures.Boom"
    // The pattern takes an `exn`: the value is upcast, whether it is typed `exn` or as the exception.
    check "not found" $"(match (error :> exn) with {boom} (_, x) -> x | _ -> failwith \"not Boom\")"
    check "typed" $"(match (boom :> exn) with {boom} (_, x) -> x | _ -> failwith \"not Boom\")"

    // Without the upcast, a value typed as the exception doesn't check (FS0001).
    match compile withShapes $"(match boom with {boom} (_, x) -> x | _ -> failwith \"not Boom\")" with
    | Error(d :: _) -> Assert.Equal(1, d.Number)
    | other -> failwithf "%A" other
    check 7 "cell.contents"

[<Fact>]
let ``names in double backticks`` () =
    let frameMethod = methodOf fixtures "backticks"
    let odd: EvalFixtures.Odd = { ``my field`` = 10; ``type`` = "t" }
    // The parameters, then the local `the sum`.
    let args = [ box 3; box "kw"; box odd; box (EvalFixtures.``My Case`` 7); box 13 ]

    // In expressions: parameters, a local, a record field and a union case.
    Assert.Equal((box 4, "int"), evaluate frameMethod args "``my value`` + 1")
    Assert.Equal((box "kw", "string"), evaluate frameMethod args "``type``")
    Assert.Equal((box 10, "int"), evaluate frameMethod args "odd.``my field``")
    Assert.Equal((box "t", "string"), evaluate frameMethod args "odd.``type``")

    let cases = "FSharp.ExpressionEvaluator.Tests.EvaluationTests.EvalFixtures.OddUnion"
    Assert.Equal((box 7, "int"), evaluate frameMethod args $"(match oddUnion with {cases}.``My Case`` x -> x | _ -> failwith \"not My Case\")")

    // The Locals rows' full names (Add Watch, edits) are F#: in backticks where F# needs them.
    match session.Value.CompileLocals(frameOf frameMethod, false) with
    | Ok compiled ->
        Assert.Equal<(string * string) list>(
            [ "my value", "``my value``"; "type", "``type``"; "odd", "odd"; "oddUnion", "oddUnion"; "the sum", "``the sum``" ],
            compiled.Locals |> List.map (fun l -> l.Name, l.FullName)
        )
    | Error diagnostics -> failwithf "%A" diagnostics

    // And they evaluate.
    Assert.Equal((box 4, "int"), evaluate frameMethod args "``my value`` + 1")

    // FCS's printer names the result types, in backticks where F# needs them.
    Assert.Equal("``Odd Box`` list", snd (evaluate frameMethod args "[ { Inside = 1 } ]"))

[<Fact>]
let ``assignment to a hoisted variable of a state machine`` () =
    let moveNext, machine =
        stateMachine fixtures "taskSum" [ "x", box 3; "doubled", box 6 ]

    let args = [| machine; box "n6" |]
    (queryMethod (assign true moveNext "doubled" "x + label.Length")).Invoke(null, args) |> ignore
    // The state machine is passed by reference: the boxed copy in args is updated.
    Assert.Equal(box 5, args[0].GetType().GetField("doubled", all).GetValue args[0])

[<Fact>]
let ``assignment to parameters and locals stores to the frame's slots`` () =
    let hasOpcodes (code: byte list) (compiled: CompiledExpression) =
        let il = (queryMethod compiled).GetMethodBody().GetILAsByteArray() |> List.ofArray
        il |> List.windowed code.Length |> List.contains code

    // starg.s 0: the parameter x
    Assert.True(hasOpcodes [ 0x10uy; 0x00uy ] (assign false (methodOf fixtures "add") "x" "y * 10"))

    // stloc to the slot of `doubled` in withLocals (stloc.0-3 or stloc.s)
    let withLocals = methodOf fixtures "withLocals"

    let slot =
        (frameOf withLocals).Locals |> List.find (fun l -> l.Name = "doubled") |> _.Slot

    let stloc =
        if slot <= 3 then [ 0x0Auy + byte slot ] else [ 0x13uy; byte slot ]

    Assert.True(hasOpcodes stloc (assign false withLocals "doubled" "x + 1"))

[<Fact>]
let ``frame values are not mutable in expressions`` () =
    match compile (methodOf fixtures "add") "x <- 1" with
    | Ok _ -> failwith "expected an error"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 27)

[<Fact>]
let ``diagnostics are positioned in the expression text`` () =
    let rangeOf (result: Result<CompiledExpression, EvaluationDiagnostic list>) =
        match result with
        | Ok _ -> failwith "expected an error"
        | Error diagnostics ->
            let d = diagnostics |> List.find (fun d -> d.Number = 39)
            let r = d.Range.Value
            (r.StartLine, r.StartColumn, r.EndLine, r.EndColumn)

    let add = methodOf fixtures "add"
    Assert.Equal((1, 4, 1, 18), rangeOf (compile add "x + undefinedThing"))
    Assert.Equal((2, 4, 2, 18), rangeOf (compile add "let a = 1\r\na + undefinedThing"))

    // After `$1`, which is quoted to ``$1`` before parsing
    let objectId =
        {
            Name = "$1"
            Kind = AliasKind.ObjectId
            TypeName = "System.Int32"
            IsMutable = false
        }

    let frame = { frameOf add with Aliases = [ objectId ] }
    Assert.Equal((1, 5, 1, 19), rangeOf (session.Value.CompileExpression(frame, "$1 + undefinedThing")))

[<Fact>]
let ``F# constraints of generic frames`` () =
    // 'T: comparison, which IL does not record
    let largest = methodOf fixtures "largest"

    Assert.Equal(
        (box "c", "'T"),
        evaluateGeneric [] [ typeof<string> ] largest [ [ "a"; "c"; "b" ] ] "List.max xs"
    )

    // 'T: equality on a class
    let has = methodOf typedefof<EvalFixtures.Bag<_>> "Has"

    Assert.Equal(
        (box true, "bool"),
        evaluateGeneric [ typeof<int> ] [] has [ EvalFixtures.Bag [ 1; 2 ]; 2 ] "List.contains x items && x = x"
    )

[<Fact>]
let ``anonymous record locals`` () =
    let frameMethod = methodOf fixtures "withAnonymousRecord"
    Assert.Equal((box 2, "int"), evaluate frameMethod [ 1; {| A = 1 |} ] "r.A + 1")

    let frameMethod = methodOf fixtures "withAnonymousRecords"
    let r = {| Name = "anon"; Count = 3 |}

    let args =
        [ box 3; box r; box [ r ]; box (Some r); box (struct {| A = 3; B = "b" |}); box {| Inner = r; Tag = 'n' |} ]

    let eval text = evaluate frameMethod args text

    Assert.Equal((box "anon", "string"), eval "r.Name")
    Assert.Equal((box 4, "int"), eval "r.Count + 1")
    Assert.Equal((box 3, "int"), eval "countOf r")
    // Copy and update: with no type to aim at, the copy is of the query's own anonymous record type
    // (as in any other assembly), otherwise of the frame's.
    let copy, copyType = eval "{| r with Count = 4 |}"
    Assert.Equal(("{| Count: int; Name: string |}", string {| Name = "anon"; Count = 4 |}), (copyType, string copy))
    Assert.Equal((box 4, "int"), eval "countOf {| r with Count = 4 |}")
    Assert.Equal((box 5, "int"), eval "countOf {| Name = r.Name; Count = 5 |}")
    Assert.Equal((box true, "bool"), eval "r = {| Name = \"anon\"; Count = 3 |}")
    Assert.Equal((box r, "{| Count: int; Name: string |}"), eval "r")

    // Inside generic types, struct anonymous records, anonymous records as field types
    Assert.Equal((box "anon", "string"), eval "inList.Head.Name")
    Assert.Equal((box 3, "int"), eval "inOption.Value.Count")
    Assert.Equal((box "b3", "string"), eval "s.B + string s.A")
    Assert.Equal((box "anon", "string"), eval "nested.Inner.Name")
    Assert.Equal((box 'n', "char"), eval "nested.Tag")
    Assert.Equal((box [ 3 ], "int list"), eval "inList |> List.map (fun a -> a.Count)")

    // An anonymous record the frame's assembly has no class for is generated in the query
    Assert.Equal((box "anon!", "string"), eval "{| Shout = r.Name + \"!\" |}.Shout")

[<Fact>]
let ``anonymous record parameters and captured values`` () =
    let frameMethod = methodOf fixtures "anonymousRecordParameter"
    let r = {| Name = "p"; Count = 2 |}
    Assert.Equal((box "p2", "string"), evaluate frameMethod [ r; [| {| Key = 7 |} |] ] "r.Name + string r.Count")
    Assert.Equal((box 7, "int"), evaluate frameMethod [ r; [| {| Key = 7 |} |] ] "pairs[0].Key")

    let closure = EvalFixtures.makeAnonymousRecordClosure ()
    let invoke = closure.GetType().GetMethod("Invoke", [| typeof<int> |])
    Assert.Equal((box "captured", "string"), evaluate invoke [ closure; 1 ] "captured.Name")
    Assert.Equal((box 6, "int"), evaluate invoke [ closure; 1 ] "captured.Count + x")

[<Fact>]
let ``assignment to fields of anonymous records`` () =
    let frameMethod = methodOf fixtures "anonymousRecordEdits"
    let r = {| Name = "p"; Count = 2 |}
    let outer = {| Inner = {| Key = 7 |}; Tag = 'a' |}
    let args = [| box r; box outer; box (struct {| A = 1 |}) |]

    let store target value =
        let compiled = assign true frameMethod target value
        Assert.Equal("unit", compiled.ResultType)
        Assert.True compiled.PotentialSideEffect
        (queryMethod compiled).Invoke(null, args) |> ignore

    // F# rejects these assignments (FS0799); the debugger stores to the fields.
    store "r.Count" "r.Count * 10"
    store "r.Name" "\"q\""
    store "outer.Inner.Key" "8"
    store "outer.Tag" "'b'"
    Assert.Equal(20, r.Count)
    Assert.Equal("q", r.Name)
    Assert.Equal(8, outer.Inner.Key)
    Assert.Equal('b', outer.Tag)

    // The value is typed as the field.
    match session.Value.CompileAssignment(frameOf frameMethod, "r.Count", "\"text\"", localsAsParameters = true) with
    | Ok _ -> failwith "a string should not be stored to an int field"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 1)

    // A struct anonymous record has no address here, as a struct record in an immutable field.
    match session.Value.CompileAssignment(frameOf frameMethod, "s.A", "5", localsAsParameters = true) with
    | Ok _ -> failwith "s.A should not compile"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 799)

    // Expressions still can't assign them, as in source.
    match compile frameMethod "r.Count <- 5" with
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 799)
    | Ok _ -> failwith "'r.Count <- 5' should not check"

[<Fact>]
let ``parameters typed by the frame's own assembly`` () =
    let frameMethod = methodOf fixtures "countersParameter"
    let counter = EvalFixtures.Counter 3
    Assert.Equal((box 3, "int"), evaluate frameMethod [ counter; [ counter ] ] "counter.Start")
    Assert.Equal((box 4, "int"), evaluate frameMethod [ counter; [ counter ] ] "counters.Head.Increment 1")

[<Fact>]
let ``list and array expressions don't use collector structs`` () =
    // The debugger's IL interpreter passes a struct local to a call by copy: a ListCollector filled
    // through `ldloca` would stay empty there.
    let add = methodOf fixtures "add"

    for text, expected in
        [
            "[ x .. y ]", box [ 1; 2; 3 ]
            "[| for i in 1 .. y -> i * x |]", box [| 1; 2; 3 |]
            "[ for i in x .. y -> [| x .. i |] ]", box [ [| 1 |]; [| 1; 2 |]; [| 1; 2; 3 |] ]
        ] do
        match compileWith false add text with
        | Error diagnostics -> failwithf "%A" diagnostics
        | Ok compiled ->
            let referencesCollector =
                use pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(compiled.Assembly))
                let md = pe.GetMetadataReader()

                md.TypeReferences
                |> Seq.exists (fun h -> (md.GetString (md.GetTypeReference h).Name).Contains "Collector")

            Assert.False(referencesCollector, text)
            Assert.Equal(expected, (queryMethod compiled).Invoke(null, [| box 1; box 3 |]))

[<Fact>]
let ``parameters have the F# types of the frame's function or member`` () =
    let typesOf frameMethod text =
        match compile frameMethod text with
        | Ok compiled -> compiled.ResultType, compiled.FSharpType
        | Error diagnostics -> failwithf "%s: %A" text diagnostics

    let speed = methodOf fixtures "speed"
    Assert.Equal(("float<m>", Some "float<m>"), typesOf speed "d")
    Assert.Equal(("float<m/s>", Some "float<m/s>"), typesOf speed "d / t")
    Assert.Equal(("Ids", Some "Ids"), typesOf speed "route")
    Assert.Equal((box 2.0, "float<m/s>"), evaluate speed [ 3.0; 1.5; [ 1 ] ] "d / t")

    // Units are checked, as in source.
    match compile speed "d + t" with
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 1)
    | Ok _ -> failwith "'d + t' should not check"

    // The Locals rows carry them.
    match session.Value.CompileLocals(frameOf speed, true) with
    | Ok compiled ->
        Assert.Equal<(string * string option) list>(
            [ "d", Some "float<m>"; "t", Some "float<s>"; "route", Some "Ids" ],
            compiled.Locals |> List.map (fun l -> l.Name, l.FSharpType)
        )
    | Error diagnostics -> failwithf "%A" diagnostics

    // Edits take a value with the unit or without it, as for a local; another unit doesn't check.
    Assert.Equal("unit", (assign true speed "d" "5.0<m>").ResultType)
    Assert.Equal("unit", (assign true speed "d" "5.0").ResultType)

    match session.Value.CompileAssignment(frameOf speed, "d", "5.0<s>", localsAsParameters = true) with
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 1)
    | Ok _ -> failwith "'d <- 5.0<s>' should not check"

    // A member, picked among its overloads by the parameters' IL types.
    let add count =
        typeof<EvalFixtures.Odometer>.GetMethods()
        |> Array.find (fun m -> m.Name = "Add" && m.GetParameters().Length = count)

    Assert.Equal(("float<m>", Some "float<m>"), typesOf (add 2) "d")
    Assert.Equal(("Ids", Some "Ids"), typesOf (add 2) "route")
    Assert.Equal(("int", None), typesOf (add 1) "n")

[<Fact>]
let ``call stack type names come from the F# signature where it says more`` () =
    let names (frameMethod: MethodBase) =
        session.Value.SignatureTypeNames(Assembly.GetExecutingAssembly().GetName().Name, frameMethod.MetadataToken)

    Assert.Equal<string option list * string option>(
        ([ Some "float<m>"; Some "float<s>"; Some "Ids" ], Some "float<m/s>"),
        names (methodOf fixtures "speed")
    )

    let add count =
        typeof<EvalFixtures.Odometer>.GetMethods()
        |> Array.find (fun m -> m.Name = "Add" && m.GetParameters().Length = count)

    Assert.Equal<string option list * string option>(([ Some "float<m>"; Some "Ids" ], Some "float<m>"), names (add 2))
    Assert.Equal<string option list * string option>(([ None ], None), names (add 1))
    // Nothing more to say, and type variables: the IL names stay.
    Assert.Equal<string option list * string option>(([ None; None ], None), names (methodOf fixtures "add"))
    Assert.Equal<string option list * string option>(([ None ], None), names (methodOf fixtures "largest"))
    // Not an F# value: a closure's Invoke.
    let invoke = (EvalFixtures.makeClosure ()).GetType().GetMethod("Invoke", [| typeof<int> |])
    Assert.Equal<string option list * string option>(([], None), names invoke)

/// The Locals window's variables of a frame, with their values read by running each query method.
let private localsOf (frame: FrameContext) (frameMethod: MethodBase) (args: obj list) argumentsOnly =
    match session.Value.CompileLocals(frame, argumentsOnly, localsAsParameters = true) with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        let queryType = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName)

        [
            for local in compiled.Locals ->
                let value =
                    queryType.GetMethod(local.MethodName, all).Invoke(null, Array.ofList args)

                local.Name, value, local.ResultType, local.ReadOnlyResult
        ]

[<Fact>]
let ``locals of a function: parameters, then locals`` () =
    let withLocals = methodOf fixtures "withLocals"

    Assert.Equal<(string * obj * string * bool) list>(
        [ "x", box 3, "int", false; "doubled", box 6, "int", false; "label", box "n6", "string", false ],
        localsOf (frameOf withLocals) withLocals [ 3; 6; "n6" ] false
    )

    // Only the parameters, for the call stack's argument values
    Assert.Equal<string list>([ "x" ], localsOf (frameOf withLocals) withLocals [ 3; 6; "n6" ] true |> List.map (fun (n, _, _, _) -> n))

[<Fact>]
let ``compiler temporaries are listed under one row`` () =
    let frameMethod = methodOf fixtures "withTemporaries"

    let frame = frameOf frameMethod
    // scale and _arg1 (parameters), then the local n
    let args = [ box 2; box (Some 3); box 3 ]

    // The temporaries are not rows of their own: one read-only row reads `null` and names them.
    Assert.Equal<(string * obj * string * bool) list>(
        [ "scale", box 2, "int", false; "n", box 3, "int", false; CompilerGeneratedRow, null, "obj", true ],
        localsOf frame frameMethod args false
    )

    match session.Value.CompileLocals(frame, false) with
    | Ok compiled ->
        Assert.Equal<(string * string list) list>(
            [ "scale", []; "n", []; CompilerGeneratedRow, [ "_arg1" ] ],
            compiled.Locals |> List.map (fun l -> l.Name, l.CompilerGenerated)
        )
    | Error diagnostics -> failwithf "%A" diagnostics

    // The result provider evaluates each name as an expression.
    Assert.Equal((box (Some 3), "int option"), evaluate frameMethod args "_arg1")

    // Not among the call stack's argument values.
    Assert.Equal<string list>([ "scale" ], localsOf frame frameMethod args true |> List.map (fun (n, _, _, _) -> n))

/// A Locals query of 42 variables. Each query method takes all of them as arguments while F# compiles
/// it, in one group of tupled arguments (docs/DESIGN.md §17, item 35).
[<Fact>]
let ``locals of a frame with many variables`` () =
    let frameMethod = methodOf fixtures "manyLocals"

    let locals =
        [
            "point"; "shape"; "rect"; "opt"; "none"; "someShape"; "result"; "tuple"; "structTuple"; "empty"
            "nested"; "longList"; "array"; "map"; "set"; "anon"; "cell"; "error"; "typedError"
            "boxed"; "add"; "created"; "pending"; "big"; "the sum"; "odd"; "oddUnion"; "oddBox"; "dict"
            "ratio"; "text"; "money"; "letter"; "count64"; "grid"; "tree"; "points"; "big9"
        ]

    match session.Value.CompileLocals(frameOf frameMethod, false) with
    | Ok compiled ->
        Assert.Equal(String.concat ", " ([ "xs"; "name (shadowed)"; "trip"; "name" ] @ locals), compiled.Locals |> List.map _.Name |> String.concat ", ")
        let queryType = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName)

        // Each query method takes the 3 parameters; the locals are the frame's slots.
        for local in compiled.Locals do
            Assert.Equal(3, queryType.GetMethod(local.MethodName, all).GetParameters().Length)
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``locals list shadowed variables, read-only and named in backticks`` () =
    let once = methodOf fixtures "shadowedOnce"

    Assert.Equal<(string * obj * string * bool) list>(
        [ "x (shadowed)", box 3, "int", true; "x", box 4, "int", false ],
        localsOf (frameOf once) once [ 3; 4 ] false
    )

    // At `x.Length` the PDB's innermost scope has slot 0 as `x (shadowed)` (the compiler's own
    // name for it) and slot 1 as `x`; slots 2 and 3 are temporaries.
    let twice = methodOf fixtures "shadowedTwice"

    let frame =
        { frameOf twice with
            Locals = [ { Name = "x (shadowed)"; Slot = 0; Start = 0 }; { Name = "x"; Slot = 1; Start = 0 } ]
        }

    Assert.Equal<(string * obj * string * bool) list>(
        [ "x (shadowed 1)", box 3, "int", true; "x (shadowed 2)", box 30, "int", true; "x", box "30", "string", false ],
        localsOf frame twice [ 3; 30; "30" ] false
    )

    match session.Value.CompileLocals(frame, false) with
    | Ok compiled ->
        Assert.Equal<string list>(
            [ "``x (shadowed 1)``"; "``x (shadowed 2)``"; "x" ],
            compiled.Locals |> List.map _.FullName
        )
    | Error diagnostics -> failwithf "%A" diagnostics

    // Expressions see the innermost `x`, as in source, and name the others by their full names.
    let evaluateIn text =
        run (session.Value.CompileExpression(frame, text, localsAsParameters = true)) [ 3; 30; "30" ] text

    Assert.Equal((box "30", "string"), evaluateIn "x")
    Assert.Equal((box 3, "int"), evaluateIn "``x (shadowed 1)``")
    Assert.Equal((box 31, "int"), evaluateIn "``x (shadowed 2)`` + 1")

[<Fact>]
let ``locals show a tuple parameter as the tuple`` () =
    let tupled = methodOf fixtures "tupled"
    let frame = frameOf tupled
    // pair_0, pair_1 (parameters), z, then the locals pair and total
    let names = localsOf frame tupled [ 1; "a"; 2; (1, "a"); 3 ] false |> List.map (fun (n, _, _, _) -> n)
    Assert.Equal<string list>([ "z"; "pair"; "total" ], names)

[<Fact>]
let ``locals of a member: this first, the class's fields under it`` () =
    let deposit = methodOf typeof<EvalFixtures.Account> "Deposit"
    let names = localsOf (frameOf deposit) deposit [ EvalFixtures.Account "ann"; 5 ] false |> List.map (fun (n, _, _, _) -> n)
    Assert.Equal<string list>([ "this"; "amount" ], names)

[<Fact>]
let ``locals of a closure and a state machine are flattened`` () =
    let closure = EvalFixtures.makeClosure ()
    let invoke = closure.GetType().GetMethod("Invoke", [| typeof<int> |])

    Assert.Equal<(string * obj * string * bool) list>(
        [ "x", box 1, "int", false; "captured", box 5, "int", false ],
        localsOf (frameOf invoke) invoke [ closure; 1 ] false
    )

    let moveNext, machine = stateMachine fixtures "taskSum" [ "x", box 3; "doubled", box 6 ]
    let names = localsOf (frameOf moveNext) moveNext [ machine; "n6" ] false |> List.map (fun (n, _, _, _) -> n)
    // The awaiter is the builder's variable.
    Assert.Equal<string list>([ "x"; "doubled"; "label"; CompilerGeneratedRow ], names)

    let moveNext, machine =
        stateMachine fixtures "DepositLater" [ "this", box (EvalFixtures.Account "ann"); "amount", box 5 ]

    let names =
        localsOf (frameOf moveNext) moveNext (machine :: localDefaults moveNext) false
        |> List.map (fun (n, _, _, _) -> n)

    Assert.Equal<string list>([ "this"; "amount" ], List.truncate 2 names)

[<Fact>]
let ``a captured mutable local reads and writes as its contents`` () =
    // In the closure: its field `count`
    let bump = EvalFixtures.makeCounter 10
    let invoke = bump.GetType().GetMethod("Invoke", [| typeof<int> |])
    Assert.Equal((box 11, "int"), evaluate invoke [ bump; 1 ] "count + by")
    // As a ref cell when it doesn't check as its contents
    Assert.Equal((box 10, "int"), evaluate invoke [ bump; 1 ] "count.Value")
    (queryMethod (assign true invoke "count" "by * 42")).Invoke(null, [| box bump; box 1 |]) |> ignore
    Assert.Equal(42, bump 0)

    Assert.Equal<(string * obj * string * bool) list>(
        [ "by", box 1, "int", false; "count", box 42, "int", false ],
        localsOf (frameOf invoke) invoke [ bump; 1 ] false
    )

    // In the function that declares it: its local `count`
    let makeCounter = methodOf fixtures "makeCounter"
    Assert.Equal<string list>([ "count"; "bump" ], (frameOf makeCounter).Locals |> List.map _.Name)
    let args = [ box 10; box (ref 7); null ]
    Assert.Equal((box 8, "int"), evaluate makeCounter args "count + 1")
    Assert.Equal((box (ref 7), "int ref"), evaluate makeCounter args "ref count")

    Assert.Equal<(string * obj * string * bool) list>(
        [ "start", box 10, "int", false; "count", box 7, "int", false ],
        localsOf (frameOf makeCounter) makeCounter args false |> List.truncate 2
    )

    let cell = ref 7
    (queryMethod (assign true makeCounter "count" "start + 1")).Invoke(null, [| box 10; box cell; null |]) |> ignore
    Assert.Equal(11, cell.Value)

[<Fact>]
let ``locals start with the debugger's aliases`` () =
    IntrinsicMethods.Exception <- InvalidOperationException "boom"
    let add = methodOf fixtures "add"

    let frame =
        { frameOf add with
            Aliases =
                [
                    {
                        Name = "$exception"
                        Kind = AliasKind.Exception
                        TypeName = typeof<InvalidOperationException>.AssemblyQualifiedName
                        IsMutable = false
                    }
                ]
        }

    let locals = localsOf frame add [ 1; 2 ] false
    Assert.Equal<string list>([ "$exception"; "x"; "y" ], locals |> List.map (fun (n, _, _, _) -> n))
    let _, value, ty, _ = List.head locals
    Assert.Equal("boom", (value :?> exn).Message)
    Assert.Equal("System.InvalidOperationException", ty)

[<Fact>]
let ``variables without a name are not listed`` () =
    let add = methodOf fixtures "add"

    let alias name =
        {
            Name = name
            Kind = AliasKind.ReturnValue
            TypeName = typeof<int>.AssemblyQualifiedName
            IsMutable = false
        }

    let frame =
        { frameOf add with
            Aliases = [ alias null; alias ""; alias "$ReturnValue1" ]
            Locals = [ { Name = ""; Slot = 0; Start = 0 } ]
        }

    for argumentsOnly in [ false; true ] do
        match session.Value.CompileLocals(frame, argumentsOnly) with
        | Ok compiled ->
            let expected = if argumentsOnly then [ "x"; "y" ] else [ "$ReturnValue1"; "x"; "y" ]
            Assert.Equal<string list>(expected, compiled.Locals |> List.map _.Name)
            Assert.All(compiled.Locals, fun l -> Assert.False(String.IsNullOrEmpty l.FullName))
        | Error diagnostics -> failwithf "%A" diagnostics

    match session.Value.CompileExpression(frame, "x + y") with
    | Ok compiled -> Assert.Equal("int", compiled.ResultType)
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``byref parameters read as the values they point to`` () =
    let withByrefs = methodOf fixtures "withByrefs"
    let slot: EvalFixtures.Slot = { Count = 3 }
    let cell: EvalFixtures.Cell = { Value = 4 }
    let args = [ box slot; box cell; box 2 ]

    Assert.Equal((box 3, "int"), evaluate withByrefs args "slot.Count")
    Assert.Equal((box 6, "int"), evaluate withByrefs args "cell.Value + n")
    Assert.Equal((box slot, "Slot"), evaluate withByrefs args "slot")

    Assert.Equal<(string * obj * string * bool) list>(
        [ "slot", box slot, "Slot", false; "cell", box cell, "Cell", false; "n", box 2, "int", false ],
        localsOf (frameOf withByrefs) withByrefs args false
    )

    // An assignment stores through the byref.
    let args = Array.ofList args
    (queryMethod (assign true withByrefs "slot" "{ Count = n + 10 }")).Invoke(null, args) |> ignore
    Assert.Equal(12, (args[0] :?> EvalFixtures.Slot).Count)
    (queryMethod (assign true withByrefs "cell.Value" "n + 20")).Invoke(null, args) |> ignore
    Assert.Equal(22, cell.Value)

[<Fact>]
let ``inref and outref parameters, and a byref parameter of a generic function`` () =
    let withInref = methodOf fixtures "withInref"
    let slot: EvalFixtures.Slot = { Count = 3 }
    Assert.Equal((box 5, "int"), evaluate withInref [ box slot; box 2 ] "slot.Count + n")

    // What an inref points to can't be changed.
    Assert.Equal<(string * obj * string * bool) list>(
        [ "slot", box slot, "Slot", true; "n", box 2, "int", false ],
        localsOf (frameOf withInref) withInref [ box slot; box 2 ] false
    )

    let withOutref = methodOf fixtures "withOutref"
    Assert.Equal((box 9, "int"), evaluate withOutref [ box 7; box 2 ] "result + n")

    Assert.Equal<string list>(
        [ "result"; "n" ],
        localsOf (frameOf withOutref) withOutref [ box 7; box 2 ] false |> List.map (fun (n, _, _, _) -> n)
    )

    let byrefGeneric = methodOf fixtures "byrefGeneric"

    match session.Value.CompileLocals(frameOf byrefGeneric, false) with
    | Ok compiled -> Assert.Equal<string list>([ "x"; "n" ], compiled.Locals |> List.map _.Name)
    | Error diagnostics -> failwithf "%A" diagnostics

    Assert.Equal((box "a", "string"), evaluateGeneric [] [ typeof<string> ] byrefGeneric [ box "a"; box 1 ] "string x")

[<Fact>]
let ``byref locals read as the values they point to`` () =
    let withByrefLocal = methodOf fixtures "withByrefLocal"
    let frame = frameOf withByrefLocal
    Assert.Equal<string list>([ "slot" ], frame.Locals |> List.map _.Name)
    let slot: EvalFixtures.Slot = { Count = 3 }
    let args = [ box [| slot |]; box 2; box slot ]

    Assert.Equal((box 5, "int"), evaluate withByrefLocal args "slot.Count + n")

    // A struct's `this` is a byref too.
    let times = methodOf typeof<EvalFixtures.Slot> "Times"
    Assert.Equal((box 5, "int"), evaluate times [ box slot; box 2 ] "this.Count + n")
    Assert.Equal<string list>([ "this"; "n" ], localsOf (frameOf times) times [ box slot; box 2 ] false |> List.map (fun (n, _, _, _) -> n))

    Assert.Equal<(string * obj * string * bool) list>(
        [ "slots", box [| slot |], "Slot array", false; "n", box 2, "int", false; "slot", box slot, "Slot", false ],
        localsOf frame withByrefLocal args false
    )

/// A frame with a variable that no query can read. No variable of the frame shapes tested fails
/// (``frame shapes``): a local whose name F# can't write, even in double backticks, stands for one.
let private withFailingVariable (frameMethod: MethodBase) =
    let frame = frameOf frameMethod

    { frame with
        Locals = frame.Locals @ [ { Name = "no``name"; Slot = 0; Start = 0 } ]
    }

[<Fact>]
let ``a variable the Locals query can't compile is left out, not the others`` () =
    let frame = withFailingVariable (methodOf fixtures "withLocals")

    match session.Value.CompileExpression(frame, "doubled") with
    | Ok compiled -> Assert.Equal("int", compiled.ResultType)
    | Error diagnostics -> failwithf "%A" diagnostics

    match session.Value.CompileLocals(frame, false) with
    | Ok compiled ->
        Assert.Equal<(string * string) list>(
            [ "x", "int"; "doubled", "int"; "label", "string" ],
            compiled.Locals |> List.map (fun l -> l.Name, l.ResultType)
        )
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``a failing open of the PDB costs one more compile, before the variables alone`` () =
    let s = session.Value

    // The variables (and [compiler generated]) each compile alone only after the query of all of
    // them failed with and without the opens.
    let compiles frame =
        let before = s.CompileCount

        let names =
            match s.CompileLocals(frame, false) with
            | Ok compiled -> compiled.Locals |> List.map _.Name
            | Error diagnostics -> failwithf "%A" diagnostics

        names, s.CompileCount - before

    let badOpen frame = { frame with Opens = [ "No.Such.Namespace" ] }
    let add = frameOf (methodOf fixtures "add")
    Assert.Equal((([ "x"; "y" ], 1)), compiles add)
    Assert.Equal((([ "x"; "y" ], 2)), compiles (badOpen add))

    // One variable fails: all four rows, each alone, then the three that compile.
    let failing = withFailingVariable (methodOf fixtures "withLocals")
    Assert.Equal((([ "x"; "doubled"; "label" ], 1 + 4 + 1)), compiles failing)
    Assert.Equal((([ "x"; "doubled"; "label" ], 2 + 4 + 1)), compiles (badOpen failing))


/// Timings for docs/DESIGN.md §6.9, written to the file FSHARP_EE_PERF names (nothing runs without
/// it). Cold numbers need the test to run alone, in a process of its own:
/// `dotnet test --filter "FullyQualifiedName~timings"`.
[<Fact>]
let ``the compiler warms up over the runtime's own assemblies`` () =
    let modules, compiled = EvaluationSession.WarmUpCompiler()
    Assert.True(modules > 2, $"{modules} modules")
    Assert.True(compiled)

[<Fact>]
let ``phase times are recorded on the recording thread only`` () =
    let value, text =
        Phases.record (fun () ->
            Phases.time "a" ignore
            Phases.time "b" (fun () -> Phases.time "a" ignore)
            // Another thread records nothing here. A thread of its own: a task can run inline on
            // the thread that waits for it, and then records there.
            let other = Threading.Thread(fun () -> Phases.time "c" ignore)
            other.Start()
            other.Join()
            42)

    Assert.Equal(42, value)
    Assert.Matches(@"^\d+ ms \(a \d+, b \d+\)$", text)
    // Without a recording, a phase only runs.
    Assert.Equal(1, Phases.time "d" (fun () -> 1))

/// The debugger compiles in two sessions at the same time: the debuggee's session warms up in the
/// frame while the compiler's warm-up compiles in its own session (docs/DESIGN.md §17, item 34).
/// Each session here has its own module set and compiles a mix of queries on a thread of its own,
/// at the same time as the other. Every result must be the same as in a session that compiled the
/// same queries alone, assembly bytes included.
[<Fact>]
let ``two sessions compile at the same time as each alone`` () =
    let all = debuggeeModules false
    let self = Path.GetFileName(Assembly.GetExecutingAssembly().Location)

    // As the compiler's warm-up: a frame in FSharp.Core, and a module set without this assembly.
    let others =
        all |> List.filter (fun m -> not (String.Equals(Path.GetFileName m.FileName, self, StringComparison.OrdinalIgnoreCase)))

    let stringLength =
        typeof<unit>.Assembly.GetType("Microsoft.FSharp.Core.StringModule").GetMethod("Length")

    let coreFrame = EvaluationSession.MethodFrame("FSharp.Core", stringLength.MetadataToken)
    let add = frameOf (methodOf fixtures "add")
    let withLocals = frameOf (methodOf fixtures "withLocals")

    let describe (result: Result<byte[] * string, EvaluationDiagnostic list>) =
        match result with
        | Ok(assembly, resultType) -> $"Ok {resultType} {Convert.ToBase64String assembly}"
        | Error diagnostics -> $"""Error {diagnostics |> List.map (fun d -> d.Number) |> List.map string |> String.concat ","}"""

    let expression (s: EvaluationSession) frame text =
        s.CompileExpression(frame, text) |> Result.map (fun c -> c.Assembly, c.ResultType)

    let locals (s: EvaluationSession) frame =
        s.CompileLocals(frame, false)
        |> Result.map (fun c -> c.Assembly, c.Locals |> List.map (fun l -> $"{l.Name}: {l.ResultType}") |> String.concat "; ")

    let debuggeeQueries (s: EvaluationSession) =
        [
            for i in 1..15 do
                expression s add $"x + y + {i}"
                expression s withLocals "[ x; doubled ] |> List.map (fun i -> i * 2) |> List.sum"
                locals s withLocals
                expression s add "undefinedName + x"
        ]
        |> List.map describe

    let warmUpQueries (s: EvaluationSession) =
        [
            for i in 1..15 do
                expression s coreFrame $"str.Length + {i}"
                expression s coreFrame "[ str; str ] |> List.map (fun s -> s.ToUpper()) |> String.concat \",\""
                locals s coreFrame
                expression s coreFrame "str + 1"
        ]
        |> List.map describe

    let alone (modules, queries) =
        use s = EvaluationSession.Create modules
        queries s

    let debuggeeAlone = alone (all, debuggeeQueries)
    let warmUpAlone = alone (others, warmUpQueries)

    // Fresh sessions, as the counters of compiler-generated names are per session.
    use debuggeeSession = EvaluationSession.Create all
    use warmUpSession = EvaluationSession.Create others
    use start = new Threading.Barrier(2)
    let clock = Diagnostics.Stopwatch.StartNew()

    let onThread (queries: EvaluationSession -> string list) (s: EvaluationSession) =
        let mutable results = Error(exn "not run")
        let mutable span = 0L, 0L

        let thread =
            Threading.Thread(fun () ->
                start.SignalAndWait()
                let started = clock.ElapsedTicks

                results <-
                    try
                        Ok(queries s)
                    with e ->
                        Error e

                span <- started, clock.ElapsedTicks)

        thread.Start()
        thread, (fun () -> results, span)

    let debuggeeThread, debuggeeResults = onThread debuggeeQueries debuggeeSession
    let warmUpThread, warmUpResults = onThread warmUpQueries warmUpSession
    debuggeeThread.Join()
    warmUpThread.Join()
    let debuggeeResults, (debuggeeStart, debuggeeEnd) = debuggeeResults ()
    let warmUpResults, (warmUpStart, warmUpEnd) = warmUpResults ()

    // The compiles overlapped: each thread started before the other ended.
    Assert.True(debuggeeStart < warmUpEnd && warmUpStart < debuggeeEnd, "the threads did not run at the same time")

    let check name (expected: string list) (actual: Result<string list, exn>) =
        match actual with
        | Error e -> failwithf "%s: %O" name e
        | Ok actual ->
            Assert.Equal(60, actual.Length)
            Assert.True(expected |> List.exists (fun r -> r.StartsWith "Ok"), $"{name}: no query compiled")
            Assert.True(expected |> List.exists (fun r -> r.StartsWith "Error"), $"{name}: no query failed")

            for i, (e, a) in List.indexed (List.zip expected actual) do
                Assert.True((e = a), $"{name}, query {i}: alone {e.Substring(0, min 80 e.Length)}, at the same time {a.Substring(0, min 80 a.Length)}")

    check "debuggee session" debuggeeAlone debuggeeResults
    check "warm-up session" warmUpAlone warmUpResults

[<Fact>]
let ``timings of the session and of queries`` () =
    match Environment.GetEnvironmentVariable "FSHARP_EE_PERF" with
    | null
    | "" -> ()
    | path ->
        let lines = ResizeArray<string>()

        let time name f =
            let sw = Diagnostics.Stopwatch.StartNew()
            let value = f ()
            lines.Add $"{name}: {sw.Elapsed.TotalMilliseconds:F1} ms"
            value

        let median name n f =
            let times =
                [
                    for _ in 1..n ->
                        let sw = Diagnostics.Stopwatch.StartNew()
                        f () |> ignore
                        sw.Elapsed.TotalMilliseconds
                ]
                |> List.sort

            lines.Add $"{name}: median {times[n / 2]:F1} ms of {n} (min {List.head times:F1}, max {List.last times:F1})"

        let ok name (r: Result<'T, EvaluationDiagnostic list>) =
            match r with
            | Ok _ -> ()
            | Error d -> failwithf "%s: %A" name d

        // As the debugger warms the compiler up when the debuggee loads FSharp.Core
        // (FSHARP_EE_PERF_COMPILER=0 skips it). Here it runs beside reading and `Create`.
        let compilerWarmUp =
            if Environment.GetEnvironmentVariable "FSHARP_EE_PERF_COMPILER" <> "0" then
                Some(
                    Threading.Tasks.Task.Run(fun () ->
                        let sw = Diagnostics.Stopwatch.StartNew()
                        EvaluationSession.WarmUpCompiler() |> ignore
                        sw.Elapsed.TotalMilliseconds)
                )
            else
                None

        let modules = time "read modules" (fun () -> debuggeeModules false)
        lines.Add $"modules: {modules.Length}"
        let s = time "EvaluationSession.Create (cold)" (fun () -> EvaluationSession.Create modules)

        compilerWarmUp
        |> Option.iter (fun t ->
            time "wait for WarmUpCompiler" (fun () -> t.Wait())
            lines.Add $"WarmUpCompiler (beside the above): {t.Result:F1} ms")
        let add = frameOf (methodOf fixtures "add")
        let withLocals = frameOf (methodOf fixtures "withLocals")

        // As the debugger's session is warmed up on the first break (FSHARP_EE_PERF_WARMUP=0 skips it).
        if Environment.GetEnvironmentVariable "FSHARP_EE_PERF_WARMUP" <> "0" then
            time "WarmUp" (fun () -> s.WarmUp withLocals) |> ignore

        time "CompileExpression 'x + y' (first)" (fun () -> s.CompileExpression(add, "x + y")) |> ok "x + y"

        time "CompileExpression 'List.sum moduleValue' (second)" (fun () -> s.CompileExpression(add, "List.sum moduleValue"))
        |> ok "List.sum"

        time "CompileLocals withLocals (first)" (fun () -> s.CompileLocals(withLocals, false)) |> ok "locals"
        median "CompileExpression 'x + y' (warm)" 20 (fun () -> s.CompileExpression(add, "x + y"))
        median "CompileExpression 'List.map (fun i -> i * 2) moduleValue' (warm)" 20 (fun () -> s.CompileExpression(add, "List.map (fun i -> i * 2) moduleValue"))
        median "CompileLocals withLocals (warm)" 20 (fun () -> s.CompileLocals(withLocals, false))
        let manyLocals = frameOf (methodOf fixtures "manyLocals")
        time "CompileLocals manyLocals (first)" (fun () -> s.CompileLocals(manyLocals, false)) |> ok "many locals"
        median "CompileLocals manyLocals (warm)" 20 (fun () -> s.CompileLocals(manyLocals, false))

        for _ in 1..3 do
            let _, phases = Phases.record (fun () -> s.CompileLocals(manyLocals, false))
            lines.Add $"CompileLocals manyLocals phases: {phases}"

        (s :> IDisposable).Dispose()
        let s2 = time "EvaluationSession.Create (again)" (fun () -> EvaluationSession.Create modules)
        time "CompileExpression 'x + y' (first, new session)" (fun () -> s2.CompileExpression(add, "x + y")) |> ok "x + y"
        (s2 :> IDisposable).Dispose()
        File.AppendAllLines(path, lines)

[<Fact>]
let ``locals of FSharp.Core types show F# names`` () =
    let frameMethod = methodOf fixtures "withFSharpTypes"
    let f = fun (xs: int list) -> Some(string xs.Length)

    let args =
        [ box [ 1 ]; box f; box (Some [ "a" ]); box (ValueSome [ 1 ]); box (ref 0); box [ () ]; box [ (1, Some 'c') ] ]

    Assert.Equal<(string * string) list>(
        [
            "xs", "int list"
            "f", "int list -> string option"
            "names", "string list option"
            "counts", "int list voption"
            // `let total = ref 0` reads as a captured mutable local would (docs/DESIGN.md §6.4)
            "total", "int"
            "units", "unit list"
            "pairs", "(int * char option) list"
        ],
        localsOf (frameOf frameMethod) frameMethod args false
        |> List.map (fun (name, _, ty, _) -> name, ty)
    )

[<Fact>]
let ``locals of anonymous record types`` () =
    let frameMethod = methodOf fixtures "withAnonymousRecords"
    let r = {| Name = "anon"; Count = 3 |}

    let args =
        [ box 3; box r; box [ r ]; box (Some r); box (struct {| A = 3; B = "b" |}); box {| Inner = r; Tag = 'n' |} ]

    Assert.Equal<(string * string) list>(
        [
            "x", "int"
            "r", "{| Count: int; Name: string |}"
            "inList", "{| Count: int; Name: string |} list"
            "inOption", "{| Count: int; Name: string |} option"
            "s", "struct {| A: int; B: string |}"
            "nested", "{| Inner: {| Count: int; Name: string |}; Tag: char |}"
        ],
        localsOf (frameOf frameMethod) frameMethod args false
        |> List.map (fun (name, _, ty, _) -> name, ty)
    )

/// The frame of a task fixture where it called `probe label`, as the debugger has it: the locals in
/// scope at its IL offset, and the IL of `MoveNext`.
let private probedFrame =
    let ran =
        lazy
            ((EvalFixtures.taskScopes 1 "n" [ 2 ]).Wait()
             (EvalFixtures.taskGeneric "g").Wait()
             (EvalFixtures.taskSiblings [ 2 ]).Wait()
             EvalFixtures.seqSiblings [ 2 ] |> Seq.iter ignore)

    fun label ->
        ran.Force()
        let moveNext, offset = lock EvalFixtures.probes (fun () -> EvalFixtures.probes[label])
        let pdbPath = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb")
        use provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead pdbPath)
        let pdb = provider.GetMetadataReader()

        let locals =
            [
                for h in pdb.GetLocalScopes(MetadataTokens.MethodDefinitionHandle(moveNext.MetadataToken &&& 0xFFFFFF)) do
                    let scope = pdb.GetLocalScope h

                    if scope.StartOffset <= offset && offset < scope.EndOffset then
                        for v in scope.GetLocalVariables() do
                            let local = pdb.GetLocalVariable v

                            {
                                Name = pdb.GetString local.Name
                                Slot = local.Index
                                Start = scope.StartOffset
                            }
            ]

        moveNext,
        { frameOf moveNext with
            Locals = locals
            ILOffset = offset
            MethodIL = moveNext.GetMethodBody().GetILAsByteArray()
        }

/// The Locals rows of a frame, and the variables under its `[compiler generated]` row.
let private rowsOf (frame: FrameContext) =
    match session.Value.CompileLocals(frame, false) with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        compiled.Locals |> List.map _.Name |> List.filter (fun name -> name <> CompilerGeneratedRow),
        compiled.Locals |> List.collect _.CompilerGenerated

[<Fact>]
let ``hoisted variables of a task are in scope from their binding to the end of its scope`` () =
    // Before any binding: the parameters of the function, which it stores in the state machine.
    let rows, generated = rowsOf (snd (probedFrame "start"))
    Assert.Equal<string list>([ "delay"; "name"; "items" ], rows)
    Assert.Empty generated

    // `name` shadows the parameter: its field is `name0`.
    let rows, _ = rowsOf (snd (probedFrame "shadowed"))
    Assert.Equal<string list>([ "delay"; "name (shadowed)"; "items"; "before"; "counter"; "name" ], rows)

    // In the loop: its variables, and the builder's under `[compiler generated]`.
    let rows, generated = rowsOf (snd (probedFrame "loop"))
    Assert.Equal<string list>([ "delay"; "name (shadowed)"; "items"; "before"; "counter"; "name"; "item"; "squared" ], rows)
    Assert.Contains("e", generated)
    Assert.Contains("resource", generated)
    Assert.All(generated, fun name -> Assert.Contains(name.TrimEnd([| '0' .. '9' |]), [ "awaiter"; "e"; "resource" ]))

    // After it they are gone, and `other` is one row: the local is a copy of the hoisted variable.
    let rows, generated = rowsOf (snd (probedFrame "end"))
    Assert.Equal<string list>([ "delay"; "name (shadowed)"; "items"; "before"; "counter"; "name"; "other" ], rows)
    Assert.DoesNotContain("e", generated)

    // Without the method's IL every hoisted variable is in scope.
    let _, frame = probedFrame "start"
    let rows, _ = rowsOf { frame with MethodIL = [||] }
    Assert.Contains("squared", rows)
    Assert.Contains("other", rows)

[<Fact>]
let ``a hoisted variable that shadows another reads and writes under its own name`` () =
    let _, frame = probedFrame "end"
    let stream = new MemoryStream()

    let machine =
        snd (stateMachine fixtures "taskScopes" [ "name", box "n"; "name0", box "N"; "delay", box 1; "other", box stream ])

    // The frame's locals follow the state machine: `other`, a null copy after the await.
    let args = [| machine; null |]

    let evaluate text =
        run (session.Value.CompileExpression(frame, text, localsAsParameters = true)) (List.ofArray args) text

    Assert.Equal((box "Nn1", "string"), evaluate "name + ``name (shadowed)`` + string delay")
    Assert.Equal((box stream, "System.IO.MemoryStream"), evaluate "other")
    // The builder's variables are not rows, but they are still variables: the loop's enumerator.
    match session.Value.CompileExpression(snd (probedFrame "loop"), "e", localsAsParameters = true) with
    | Ok compiled -> Assert.Contains("IEnumerator", compiled.ResultType)
    | Error diagnostics -> failwithf "%A" diagnostics

    // Out of scope here: the loop's variable.
    match session.Value.CompileExpression(frame, "squared", localsAsParameters = true) with
    | Ok _ -> failwith "squared should not be in scope"
    | Error diagnostics -> Assert.Contains(diagnostics, fun d -> d.Number = 39)

    match session.Value.CompileAssignment(frame, "name", "\"new\"", localsAsParameters = true) with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        (queryMethod compiled).Invoke(null, args) |> ignore
        Assert.Equal(box "new", args[0].GetType().GetField("name0", all).GetValue args[0])
        Assert.Equal(box "n", args[0].GetType().GetField("name", all).GetValue args[0])

[<Fact>]
let ``hoisted variables of a task in a generic function`` () =
    let moveNext, frame = probedFrame "generic"
    Assert.Equal<string list * string list>(([ "value"; "items" ], [ "awaiter" ]), rowsOf frame)

    let machineType = moveNext.DeclaringType.MakeGenericType(typeof<string>)
    let machine = Activator.CreateInstance machineType
    machineType.GetField("items", all).SetValue(machine, [ "a"; "b" ])

    match session.Value.CompileExpression(frame, "List.length items", localsAsParameters = true) with
    | Error diagnostics -> failwithf "%A" diagnostics
    | Ok compiled ->
        let queryType = Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).MakeGenericType(typeof<string>)
        Assert.Equal(box 2, queryType.GetMethod(compiled.MethodName, all).Invoke(null, [| machine |]))

// Frame shapes: a sweep of ordinary F# code (SweepFixtures.fs) through the Locals query and
// expressions.

let private sweep = typeof<SweepFixtures.SPoint>.DeclaringType

/// A method of a type, by a test on its name (overloads and compiled names differ).
let private methodWhere (t: Type) (test: string -> bool) =
    t.GetMethods all |> Array.find (fun m -> test m.Name) :> MethodBase

/// The frame where a generated sweep fixture called `probe label`: the locals in scope at its IL
/// offset, and its IL.
let private probedSweepFrame label =
    SweepFixtures.runGenerated.Force()
    let frameMethod, offset = lock SweepFixtures.probes (fun () -> SweepFixtures.probes[label])
    let pdbPath = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".pdb")
    use provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead pdbPath)
    let pdb = provider.GetMetadataReader()

    let locals =
        [
            for h in pdb.GetLocalScopes(MetadataTokens.MethodDefinitionHandle(frameMethod.MetadataToken &&& 0xFFFFFF)) do
                let scope = pdb.GetLocalScope h

                if scope.StartOffset <= offset && offset < scope.EndOffset then
                    for v in scope.GetLocalVariables() do
                        let local = pdb.GetLocalVariable v

                        {
                            Name = pdb.GetString local.Name
                            Slot = local.Index
                            Start = scope.StartOffset
                        }
        ]

    frameMethod,
    { frameOf frameMethod with
        Locals = locals
        ILOffset = offset
        MethodIL = frameMethod.GetMethodBody().GetILAsByteArray()
    }

let private plainFrame (frameMethod: MethodBase) = frameMethod, frameOf frameMethod


/// An instance of a generated class (a closure) with the given fields set, as the frame's `this`.
let private generatedInstance (t: Type) (fields: (string * obj) list) =
    let instance = Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject t

    for field, value in fields do
        t.GetField(field, all).SetValue(instance, value)

    instance

let private sweepClosure (test: string -> bool) =
    sweep.GetNestedTypes all |> Array.find (fun t -> test t.Name)

/// A query run in-process: the frame's `this`, parameters and locals, the type arguments of a
/// generic frame, and the value expected.
type private ShapeRun =
    {
        Args: obj list
        ClassArgs: Type list
        MethodArgs: Type list
        Expected: obj
    }

/// A frame shape: its frame, the Locals rows a user expects (name and F# type), and an expression
/// that uses the frame's variables, run when the harness can pass the frame's values.
type private ShapeCase =
    {
        Frame: unit -> MethodBase * FrameContext
        Rows: (string * string) list
        Expression: string
        Run: ShapeRun option
    }

let private runWith args expected =
    Some
        {
            Args = args
            ClassArgs = []
            MethodArgs = []
            Expected = expected
        }

let private shapeCases: (string * ShapeCase) list =
    let fn name = fun () -> plainFrame (methodOf sweep name)
    let on (t: Type) test = fun () -> plainFrame (methodWhere t test)
    let probed label = fun () -> probedSweepFrame label

    let case frame rows expression run =
        {
            Frame = frame
            Rows = rows
            Expression = expression
            Run = run
        }

    let generic classArgs methodArgs args (expected: obj) =
        Some
            {
                Args = args
                ClassArgs = classArgs
                MethodArgs = methodArgs
                Expected = expected
            }

    let settings () = box (SweepFixtures.Settings())

    [
        // Byref-like and pointer values. A byref-like value can't be boxed: these queries can't
        // run through reflection (``byref-like variables read and run``).
        "Span<int> parameter",
        case (fn "spanParameter") [ "span", "System.Span<int>"; "n", "int" ] "span[0] + n" None

        "ReadOnlySpan<char> parameter",
        case (fn "readOnlySpanParameter") [ "text", "System.ReadOnlySpan<char>"; "n", "int" ] "text.Length + n" None

        "ReadOnlySpan<char> local",
        case
            (fn "readOnlySpanLocal")
            [ "text", "string"; "chars", "System.ReadOnlySpan<char>"; "length", "int" ]
            "chars.Length + length"
            None

        "byref-like struct parameter",
        case (fn "byrefLikeParameter") [ "window", "Window"; "n", "int" ] "window.Start + n" None

        "byref-like struct member",
        case
            (fun () -> plainFrame (methodWhere (sweep.GetNestedType "Window") ((=) "End")))
            [ "this", "Window"; "extra", "int" ]
            "this.Start + this.Length + extra"
            None

        "nativeptr<int> parameter",
        case
            (fn "nativePointer")
            [ "p", "nativeptr<int>"; "n", "int" ]
            "Microsoft.FSharp.NativeInterop.NativePtr.read p + n"
            None

        "voidptr parameter", case (fn "voidPointer") [ "p", "voidptr"; "n", "int" ] "(p, n + 1)" None

        "nativeint parameter",
        case (fn "nativeInt") [ "p", "nativeint"; "n", "int" ] "int p + n" (runWith [ box 5n; box 2 ] 7)

        "outref<'T> parameter",
        case
            (fn "outrefGeneric")
            [ "result", "'T"; "value", "'T" ]
            "string value"
            (generic [] [ typeof<string> ] [ box "a"; box "b" ] "b")

        // Struct frames: `this` is a byref to the struct.
        "struct record member",
        case
            (on typeof<SweepFixtures.SPoint> ((=) "Sum"))
            [ "this", "SPoint"; "k", "int" ]
            "this.X + this.Y + k"
            (runWith [ box ({ X = 1; Y = 2 }: SweepFixtures.SPoint); box 3 ] 6)

        "struct union member",
        case
            (on typeof<SweepFixtures.SShape> ((=) "Area"))
            [ "this", "SShape"; "scale", "float"; "r", "float"; "s", "float" ]
            "(match this with SCircle x -> x | SSquare x -> -x) + scale"
            (runWith [ box (SweepFixtures.SCircle 1.0); box 2.0; box 0.0; box 0.0 ] 3.0)

        "struct class member that mutates this",
        case
            (on typeof<SweepFixtures.SCounter> ((=) "Bump"))
            [ "this", "SCounter"; "by", "int" ]
            "this.Count + by"
            (runWith [ box (SweepFixtures.SCounter 3); box 2 ] 5)

        "generic struct record member",
        case
            (on typedefof<SweepFixtures.SPair<_>> ((=) "Swap"))
            [ "this", "SPair<'T>"; "n", "int" ]
            "(this.B, n)"
            (generic [ typeof<string> ] [] [ box ({ A = "a"; B = "b" }: SweepFixtures.SPair<string>); box 1 ] ("b", 1))

        // A struct tuple pattern of a parameter: the parameter is a temporary, the pattern's
        // variables are locals.
        "struct tuple parameter",
        case
            (fn "structTuple")
            [ "n", "int"; "b", "string"; "a", "int" ]
            "a + b.Length + n"
            (runWith [ box (struct (1, "xy")); box 3; box "xy"; box 1 ] 6)

        // Members.
        // F# names the input of a pipeline for the debugger: `Pipe #1 input at line 85`.
        "generic member with its own constrained typar",
        case
            (on typedefof<SweepFixtures.Repo<_>> ((=) "Find"))
            [ "this", "Repo<'T>"; "key", "'K"; "pick", "'T -> 'K"; "Pipe #1 input at line 85", "'T list" ]
            "pick (List.head items) = key"
            (generic
                [ typeof<string> ]
                [ typeof<int> ]
                [ box (SweepFixtures.Repo [ "ab" ]); box 2; box (fun (s: string) -> s.Length); box [ "ab" ] ]
                true)

        "member of a class with a comparison typar",
        case
            (on typedefof<SweepFixtures.Repo<_>> ((=) "Largest"))
            [ "this", "Repo<'T>"; "extra", "'T" ]
            "List.max (extra :: items)"
            (generic [ typeof<string> ] [] [ box (SweepFixtures.Repo [ "a"; "c" ]); box "b" ] "c")

        "static member of a generic class",
        case
            (on typedefof<SweepFixtures.Repo<_>> ((=) "Create"))
            [ "xs", "'T list" ]
            "List.length xs"
            (generic [ typeof<int> ] [] [ box [ 1; 2 ] ] 2)

        "property getter",
        case (on typeof<SweepFixtures.Settings> ((=) "get_Level")) [ "this", "Settings" ] "this.Level + level" (runWith [ settings () ] 2)

        "property setter",
        case
            (on typeof<SweepFixtures.Settings> ((=) "set_Level"))
            [ "this", "Settings"; "v", "int" ]
            "level + v"
            (runWith [ settings (); box 5 ] 6)

        "indexer getter",
        case
            (on typeof<SweepFixtures.Settings> ((=) "get_Item"))
            [ "this", "Settings"; "i", "int" ]
            "this[i] + i"
            (runWith [ settings (); box 2 ] 5)

        "indexer setter",
        case
            (on typeof<SweepFixtures.Settings> ((=) "set_Item"))
            [ "this", "Settings"; "i", "int"; "v", "int" ]
            "level + i + v"
            (runWith [ settings (); box 1; box 2 ] 4)

        "static member",
        case (on typeof<SweepFixtures.Settings> ((=) "Scale")) [ "n", "int" ] "Settings.Scale n + n" (runWith [ box 3 ] 9)

        "static member reading a static let",
        case (on typeof<SweepFixtures.WithStatics> ((=) "Lookup")) [ "i", "int" ] "table.Length + i" (runWith [ box 1 ] 4)

        "static let",
        case (fun () -> plainFrame typeof<SweepFixtures.WithStatics>.TypeInitializer) [] "WithStatics.Table.Length" (runWith [] 3)

        "explicit interface implementation",
        case
            (on typeof<SweepFixtures.Square> (fun n -> n.EndsWith "Area"))
            [ "this", "Square"; "scale", "float" ]
            "side * scale"
            (runWith [ box (SweepFixtures.Square 2.0); box 3.0 ] 6.0)

        // An object expression has no self identifier: its captured values are fields.
        "object expression method",
        case
            (fun () -> plainFrame (methodWhere ((SweepFixtures.makeShape 2.0).GetType()) (fun n -> n.EndsWith "Area")))
            [ "scale", "float"; "side", "float" ]
            "side * scale"
            (runWith [ box (SweepFixtures.makeShape 2.0); box 3.0 ] 6.0)

        "intrinsic-style extension member",
        case
            (fun () -> plainFrame (methodWhere (sweep.GetNestedType "Extensions") (fun n -> n.Contains "Twice")))
            [ "this", "string"; "n", "int" ]
            "this.Length + n"
            (runWith [ box "ab"; box 1 ] 3)

        "[<Extension>] member",
        case
            (on typeof<SweepFixtures.ListExtensions> ((=) "Total"))
            [ "xs", "int list"; "n", "int" ]
            "List.sum xs + n"
            (runWith [ box [ 1; 2 ]; box 3 ] 6)

        // A class's `let` fields are under `this`; the `do` block's locals are the frame's.
        "primary constructor with let and do",
        case
            (fun () -> plainFrame (typeof<SweepFixtures.Animal>.GetConstructor [| typeof<string> |]))
            [ "this", "Animal"; "name", "string"; "shout", "string" ]
            "name + shout"
            (runWith [ box (SweepFixtures.Animal "a"); box "a"; box "A" ] "aA")

        "secondary constructor",
        case
            (fun () -> plainFrame (typeof<SweepFixtures.Animal>.GetConstructor [||]))
            [ "this", "Animal" ]
            "this.Length"
            (runWith [ box (SweepFixtures.Animal "abc") ] 3)

        "constructor with as self",
        case
            (fun () -> plainFrame (typeof<SweepFixtures.Initialized>.GetConstructor [||]))
            [ "this", "Initialized"; "self", "Initialized" ]
            "ready"
            (runWith [ box (SweepFixtures.Initialized()); box (ref (SweepFixtures.Initialized())) ] true)

        "abstract member's default",
        case
            (on typeof<SweepFixtures.Animal> ((=) "Speak"))
            [ "this", "Animal"; "times", "int" ]
            "this.Length + times"
            (runWith [ box (SweepFixtures.Animal "ab"); box 2 ] 4)

        "override",
        case
            (on typeof<SweepFixtures.Dog> ((=) "Speak"))
            [ "this", "Dog"; "times", "int" ]
            "name + string times"
            (runWith [ box (SweepFixtures.Dog "rex"); box 1 ] "rex1")

        "operator member",
        case
            (on typeof<SweepFixtures.Vector> ((=) "op_Addition"))
            [ "a", "Vector"; "b", "Vector" ]
            "a.DX + b.DY"
            (runWith [ box ({ DX = 1.0; DY = 2.0 }: SweepFixtures.Vector); box ({ DX = 3.0; DY = 4.0 }: SweepFixtures.Vector) ] 5.0)

        "optional parameters",
        case
            (on typeof<SweepFixtures.Options> ((=) "Get"))
            [ "count", "int option"; "label", "string option" ]
            "defaultArg count 0"
            (runWith [ box (Some 3); null ] 3)

        "ParamArray parameter",
        case (on typeof<SweepFixtures.Options> ((=) "Sum")) [ "values", "int array" ] "Array.sum values" (runWith [ box [| 1; 2 |] ] 3)

        // The PDB has the self identifier as a local, a copy of `this`.
        "member with a self identifier other than this",
        case
            (on typeof<SweepFixtures.Named> ((=) "Plus"))
            [ "this", "Named"; "n", "int"; "x", "Named" ]
            "x.Plus n + start"
            (runWith [ box (SweepFixtures.Named 1); box 2; box (SweepFixtures.Named 1) ] 4)

        "member with curried parameters",
        case
            (on typeof<SweepFixtures.Named> ((=) "Curried"))
            [ "this", "Named"; "a", "int"; "b", "int" ]
            "start + a + b"
            (runWith [ box (SweepFixtures.Named 1); box 2; box 3 ] 6)

        "union member",
        case
            (on typeof<SweepFixtures.Token> ((=) "Describe"))
            [ "this", "Token"; "prefix", "string"; "w", "string"; "n", "int" ]
            "prefix + string n"
            (runWith [ box (SweepFixtures.Word "x"); box "p"; box "w"; box 3 ] "p3")

        "record member",
        case
            (on typeof<SweepFixtures.Range> ((=) "Contains"))
            [ "this", "Range"; "n", "int" ]
            "this.Low <= n && n <= this.High"
            (runWith [ box ({ Low = 1; High = 3 }: SweepFixtures.Range); box 2 ] true)

        "member of a class with an event",
        case (on typeof<SweepFixtures.Ticker> ((=) "Tick")) [ "this", "Ticker"; "n", "int" ] "(this.Ticked, n + 1)" None

        // Functions.
        "inner function that captures nothing",
        case
            (fun () -> plainFrame (methodWhere (sweepClosure (fun n -> n.StartsWith "helper@")) ((=) "Invoke")))
            [ "x", "int" ]
            "x + 1"
            (runWith [ generatedInstance (sweepClosure (fun n -> n.StartsWith "helper@")) []; box 2 ] 3)

        // A generic closure is a type function, whose specialization is the closure.
        "generic inner function",
        case
            (fun () ->
                plainFrame (methodWhere (sweepClosure (fun n -> n.StartsWith "generic@" && n.EndsWith "T")) ((=) "Invoke")))
            [ "x", "'a" ]
            "[ x; x ]"
            (let closure =
                (sweepClosure (fun n -> n.StartsWith "generic@" && n.EndsWith "T")).MakeGenericType typeof<int>

             generic [ typeof<int> ] [] [ generatedInstance closure []; box 5 ] [ 5; 5 ])

        "let rec inner function that captures",
        case
            (fun () -> plainFrame (methodWhere (sweepClosure (fun n -> n.StartsWith "go@")) ((=) "Invoke")))
            [ "i", "int"; "acc", "int"; "limit", "int" ]
            "i + acc + limit"
            (runWith [ generatedInstance (sweepClosure (fun n -> n.StartsWith "go@")) [ "limit", box 3 ]; box 1; box 2 ] 6)

        "let rec outer of an inner function",
        case (fn "withRecInner") [ "limit", "int"; "go", "int -> int -> int" ] "go 0 limit" None

        "mutually recursive functions", case (fn "isEven") [ "n", "int" ] "isOdd n" (runWith [ box 3 ] true)

        "caller of an inline function",
        case (fn "callsInline") [ "n", "int"; "doubled", "int" ] "twice n + doubled" (runWith [ box 2; box 4 ] 8)

        "active pattern", case (on sweep ((=) "|Even|Odd|")) [ "n", "int" ] "n % 2" (runWith [ box 3 ] 1)

        "partial active pattern",
        case (on sweep ((=) "|Positive|_|")) [ "n", "int" ] "(|Positive|_|) n" (runWith [ box 2 ] (Some 2))

        "unit-of-measure generic",
        case (fn "measured") [ "x", "float<'u>"; "factor", "float" ] "x * factor" (runWith [ box 2.0; box 3.0 ] 6.0)

        "unit-of-measure and type generic",
        case
            (fn "measuredAndGeneric")
            [ "x", "float<'u>"; "tag", "'T" ]
            "(x * 2.0, tag)"
            (generic [] [ typeof<string> ] [ box 2.0; box "t" ] (4.0, "t"))

        "member of a class generic over a unit of measure and a type",
        case
            (on typedefof<SweepFixtures.Quantity<1, _>> ((=) "Scaled"))
            [ "this", "Quantity<'u,'T>"; "k", "float" ]
            "value * k"
            (generic [ typeof<string> ] [] [ box (SweepFixtures.Quantity(2.0, "t")); box 3.0 ] 6.0)

        "member of a class generic over a unit of measure and a type, typed by the type",
        case
            (on typedefof<SweepFixtures.Quantity<1, _>> ((=) "Tagged"))
            [ "this", "Quantity<'u,'T>"; "extra", "'T" ]
            "(tag, extra)"
            (generic [ typeof<string> ] [] [ box (SweepFixtures.Quantity(2.0, "t")); box "e" ] ("t", "e"))

        "first-class functions, tupled and curried",
        case
            (fn "applyFunctions")
            [ "f", "int * int -> int"; "g", "int -> int -> int"; "n", "int" ]
            "f (n, n) + g n n"
            (runWith [ box (fun (a: int, b: int) -> a + b); box (fun (a: int) (b: int) -> a * b); box 2 ] 8)

        // All of the method's locals: `frameOf` lists every scope.
        "pattern-bound variables",
        case
            (fn "matchArms")
            [
                "shape", "Shape"
                "xs", "int list"
                "p", "Point"
                "pair", "int * string"
                "b", "string"
                "a", "int"
                "fromTuple", "int"
                "radius", "float"
                "width", "float"
                "height", "float"
                "fromUnion", "float"
                "tail", "int list"
                "head", "int"
                "fromList", "int"
                "whole", "Point"
                "py", "int"
                "px", "int"
                "fromRecord", "int"
            ]
            "a + head + px + whole.PY"
            None

        "loop variables",
        case
            (fn "loops")
            [ "n", "int"; "xs", "int list"; "total", "int"; "i", "int"; "x", "int"; "k", "int" ]
            "total + i + x + k + n"
            (runWith [ box 1; box [ 2 ]; box 3; box 4; box 5; box 6 ] 19)

        "use binding",
        case
            (fn "withUse")
            [ "n", "int"; "stream", "System.IO.MemoryStream"; "length", "int" ]
            "int stream.Length + length + n"
            (runWith [ box 1; box (new MemoryStream(Array.zeroCreate<byte> 2)); box 3 ] 6)

        "try ... with handler",
        case
            (fn "withHandler")
            [ "n", "int"; "e", "exn"; "message", "string" ]
            "e.Message + message"
            (runWith [ box 1; box (exn "x"); box "y" ] "xy")

        "fixed pointer",
        // `p` is a nativeptr<int> in source. IL types the local `native int`, and a local has no F#
        // type to say otherwise (``a fixed pointer local reads as a nativeptr``, skipped).
        case (fn "fixedPointer") [ "values", "int array"; "p", "nativeint"; "first", "int" ] "values.Length + first" None

        // Types of variables.
        "variables of many types",
        case
            (fn "variableTypes")
            [
                "color", "Color"
                "maybe", "System.Nullable<int>"
                "text", "string | null"
                "anon", "{| Name: string; Tags: string list |} list"
                "vo", "int voption"
                "result", "Result<int,string>"
                "jagged", "int array array"
                "grid", "int array2d"
                "lazyValue", "System.Lazy<int>"
                "choice", "Choice<int,string,bool>"
                "quote", "Quotations.Expr<int>"
                "expr", "Expression"
                "transform", "Transform"
                "handler", "System.EventHandler"
                "big", "int * int * int * int * int * int * int * int"
                "total", "int"
            ]
            "int color + maybe.Value + jagged.Length + grid.Length + transform 1 + (match expr with Add _ -> 1 | Literal n -> n)"
            None

        // Generated frames.
        "closure three deep", case (probed "nested3") [ "d", "int"; "a", "int"; "b", "int"; "c", "int" ] "a + b + c + d" None

        "closure in a generic method of a generic class",
        case (probed "genericClosure") [ "this", "Holder<'T>"; "i", "int"; "other", "'U" ] "(value, other, i)" None

        // An `async`'s closures capture only what they use.
        "async: for in try/finally", case (probed "asyncFor") [ "x", "int"; "squared", "int" ] "x + squared" None

        "async: finally", case (probed "asyncFinally") [] "1" None

        "task: for in try/finally",
        case
            (probed "taskFor")
            [ "n", "int"; "xs", "int list"; "first", "int"; "resource", "System.IO.MemoryStream"; "x", "int"; "squared", "int" ]
            "first + x + squared + n + int resource.Length"
            None

        // The `finally` of a `task` around a loop with an await is a closure.
        "task: finally", case (probed "taskFinally") [] "1" None

        "seq with use and yield!",
        case (probed "seqUse") [ "n", "int"; "stream", "System.IO.MemoryStream"; "size", "int" ] "size + n" None

        "backgroundTask", case (probed "backgroundTask") [ "n", "int"; "doubled", "int" ] "doubled + n" None

        "lazy body", case (probed "lazy") [ "n", "int"; "doubled", "int" ] "doubled + n" None

        "custom builder's lambda", case (probed "builder") [ "a", "int"; "b", "int" ] "a + b" None

        // `static let` values in generated frames of a class's members. The class of a closure or
        // state machine is nested in the module's class: only its hoisted `this` tells which class it
        // belongs to (``static let values are not in scope in a closure without the class's this``).
        "lambda of an instance member that captures this, in a class in a module",
        case
            (probed "registryLambda")
            [ "this", "Registry"; "x", "int" ]
            "x * multiplier + name.Length + calls - calls"
            (runWith
                [ generatedInstance (sweepClosure (fun n -> n.StartsWith "ScaleAll@")) [ "this", box (SweepFixtures.Registry "reg") ]; box 2 ]
                9)

        "task of an instance member, in a class in a module",
        case (probed "registryTask") [ "this", "Registry"; "n", "int" ] "n * multiplier + calls" None

        "async of an instance member, in a class in a module",
        case (probed "registryAsync") [ "this", "Registry"; "n", "int" ] "n * multiplier + calls" None

        "seq of an instance member, in a class in a module",
        case (probed "registrySeq") [ "this", "Registry"; "n", "int" ] "n * multiplier + calls" None
    ]

/// The names of the frame shapes, for the theory.
let frameShapes: obj[] seq = shapeCases |> Seq.map (fun (name, _) -> [| box name |])

[<Theory; MemberData(nameof frameShapes)>]
let ``frame shapes`` (shape: string) =
    let case = shapeCases |> List.find (fun (name, _) -> name = shape) |> snd
    let frameMethod, frame = case.Frame()
    let s = session.Value

    // Every variable is listed, with its F# type, from one compiled query: no variable failed.
    let before = s.CompileCount

    let compiled =
        match s.CompileLocals(frame, false, localsAsParameters = true) with
        | Ok compiled -> compiled
        | Error diagnostics -> failwithf "%s: Locals: %A" shape diagnostics

    Assert.Equal<(string * string) list>(
        case.Rows,
        compiled.Locals
        |> List.filter (fun l -> l.Name <> CompilerGeneratedRow)
        |> List.map (fun l -> l.Name, l.ResultType)
    )

    Assert.Equal(1, s.CompileCount - before)

    // Each variable is an expression by its full name, of the same type.
    for local in compiled.Locals do
        if local.Name <> CompilerGeneratedRow then
            match s.CompileExpression(frame, local.FullName, localsAsParameters = true) with
            | Ok compiled -> Assert.Equal(local.ResultType, compiled.ResultType)
            | Error diagnostics -> failwithf "%s: '%s': %A" shape local.FullName diagnostics

    match s.CompileExpression(frame, case.Expression, localsAsParameters = true) with
    | Error diagnostics -> failwithf "%s: '%s': %A" shape case.Expression diagnostics
    | Ok _ ->
        match case.Run with
        | Some run ->
            let value, _ = evaluateGeneric run.ClassArgs run.MethodArgs frameMethod run.Args case.Expression
            Assert.Equal(run.Expected, value)
        | None -> ()

/// Query methods called through delegates: a byref-like value can't be passed to a method or
/// returned from it through reflection.
type private SpanRead = delegate of int[] * int * Span<int> * int -> Span<int>

type private SpanQuery = delegate of int[] * int * Span<int> * int -> int

type private WindowQuery = delegate of SweepFixtures.Window * int -> int

[<Fact>]
let ``byref-like variables read and run`` () =
    let withSpan = methodOf fixtures "withSpan"
    let frame = frameOf withSpan
    let values = [| 3; 4 |]

    // The Locals row returns the span, as the frame has it (values, n, then the locals span and total).
    match session.Value.CompileLocals(frame, false, localsAsParameters = true) with
    | Ok compiled ->
        let local = compiled.Locals |> List.find (fun l -> l.Name = "span")
        Assert.Equal("System.Span<int>", local.ResultType)

        let read =
            Assembly.Load(compiled.Assembly).GetType(compiled.TypeName).GetMethod(local.MethodName, all).CreateDelegate<SpanRead>()

        Assert.Equal<int[]>(values, read.Invoke(values, 1, Span<int>(values), 0).ToArray())
    | Error diagnostics -> failwithf "%A" diagnostics

    match session.Value.CompileExpression(frame, "span[1] + n", localsAsParameters = true) with
    | Ok compiled -> Assert.Equal(6, (queryMethod compiled).CreateDelegate<SpanQuery>().Invoke(values, 2, Span<int>(values), 0))
    | Error diagnostics -> failwithf "%A" diagnostics

    // An edit of its row stores to the frame's local.
    match session.Value.CompileAssignment(frame, "span", "System.Span<int>(values, 1, 1)", localsAsParameters = true) with
    | Ok compiled -> Assert.Equal("unit", compiled.ResultType)
    | Error diagnostics -> failwithf "%A" diagnostics

    // A lambda can't capture it, as in source.
    match session.Value.CompileExpression(frame, "[ 0 ] |> List.map (fun i -> span[i])") with
    | Ok _ -> failwith "a lambda captured span"
    | Error diagnostics -> Assert.Equal(406, diagnostics.Head.Number)

    // A struct that is byref-like.
    let byrefLike = methodOf sweep "byrefLikeParameter"

    match session.Value.CompileExpression(frameOf byrefLike, "window.Start + window.Length + n", localsAsParameters = true) with
    | Ok compiled ->
        Assert.Equal(6, (queryMethod compiled).CreateDelegate<WindowQuery>().Invoke(SweepFixtures.Window(1, 2), 3))
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``static let values read and write as variables of the type's members`` () =
    let lookup = methodOf typeof<SweepFixtures.WithStatics> "Lookup"
    let before = SweepFixtures.WithStatics.Table

    match session.Value.CompileAssignment(frameOf lookup, "table", "Array.copy table", localsAsParameters = true) with
    | Ok compiled -> (queryMethod compiled).Invoke(null, [| box 0 |]) |> ignore
    | Error diagnostics -> failwithf "%A" diagnostics

    Assert.NotSame(before, SweepFixtures.WithStatics.Table)
    Assert.Equal<int[]>(before, SweepFixtures.WithStatics.Table)

[<Fact(Skip =
    "`use p = fixed values` gives `p: nativeptr<int>` in source, but IL types the local `native int`, and nothing records "
    + "the F# types of locals: `p` reads as nativeint, and `NativePtr.read p` gives FS0001 (`NativePtr.ofNativeInt p` works). "
    + "Options: F# types of locals from the compiler (docs/DESIGN.md §9), or a `native int` local next to a pinned `T&` "
    + "local read as nativeptr<T>, which is a guess.")>]
let ``a fixed pointer local reads as a nativeptr`` () =
    match session.Value.CompileExpression(frameOf (methodOf sweep "fixedPointer"), "Microsoft.FSharp.NativeInterop.NativePtr.read p") with
    | Ok compiled -> Assert.Equal("int", compiled.ResultType)
    | Error diagnostics -> failwithf "%A" diagnostics

[<Fact>]
let ``static let values are not in scope in a closure without the class's this`` () =
    // Nothing in the metadata names the class of these closures: they have no `this`, and their
    // classes are nested in the module's class, or at namespace level in the file's startup class.
    SweepNamespace.Counter.Run() |> ignore

    for label, text in
        [
            "registryStaticLambda", "x * multiplier"
            "registryPlainLambda", "x * multiplier"
            "namespaceStaticLambda", "x * step"
        ] do
        let frameMethod, frame = probedSweepFrame label
        Assert.DoesNotContain(frameMethod.DeclaringType.GetFields all, fun f -> f.Name = "this")

        match session.Value.CompileLocals(frame, false) with
        | Ok compiled -> Assert.Equal<string list>([ "x" ], compiled.Locals |> List.map _.Name)
        | Error diagnostics -> failwithf "%s: %A" label diagnostics

        match session.Value.CompileExpression(frame, text) with
        | Ok _ -> failwithf "%s: '%s' compiled" label text
        | Error diagnostics -> Assert.Equal(39, diagnostics.Head.Number)

[<Fact>]
let ``hoisted variables of the same name in sibling scopes read their own fields`` () =
    // The second loop's `squared` is the field `squared0`. The field of the mutable `total` is a
    // ref cell, which reads as its contents (docs/DESIGN.md §17, item 15).
    let machine () =
        snd (stateMachine fixtures "taskSiblings" [ "squared", box 4; "squared0", box 8; "total", box (ref 1) ])

    for label, expected, field in [ "first loop", 4, "squared"; "second loop", 8, "squared0" ] do
        let _, frame = probedFrame label
        let rows, _ = rowsOf frame
        Assert.Equal<string list>([ "items"; "total"; "item"; "squared" ], rows)

        // The frame's local `item` follows the state machine.
        let args = [| machine (); box 2 |]

        let evaluate text =
            run (session.Value.CompileExpression(frame, text, localsAsParameters = true)) (List.ofArray args) text

        Assert.Equal((box (expected + 1), "int"), evaluate "squared + total")

        match session.Value.CompileAssignment(frame, "squared", "100", localsAsParameters = true) with
        | Error diagnostics -> failwithf "%A" diagnostics
        | Ok compiled ->
            (queryMethod compiled).Invoke(null, args) |> ignore
            Assert.Equal(box 100, args[0].GetType().GetField(field, all).GetValue args[0])

[<Fact>]
let ``hoisted variables of the same name in sibling scopes of a seq read their own fields`` () =
    let generator =
        fixtures.GetNestedTypes all |> Array.find (fun t -> t.Name.StartsWith "seqSiblings@")

    for label, expected, field in [ "first seq loop", 4, "squared"; "second seq loop", 8, "squared0" ] do
        let _, frame = probedFrame label
        // The loops' enumerators (`enum`, `enum0`) are the builder's, and only one `squared` is in scope.
        let rows, generated = rowsOf frame
        Assert.Equal<string list>([ "items"; "item"; "squared" ], rows)
        Assert.Empty generated

        let machine = Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject generator
        generator.GetField("squared", all).SetValue(machine, 4)
        generator.GetField("squared0", all).SetValue(machine, 8)
        // GenerateNext(this, next), then its local `item`
        let args = [| machine; null; box 2 |]

        let evaluate text =
            run (session.Value.CompileExpression(frame, text, localsAsParameters = true)) (List.ofArray args) text

        Assert.Equal((box (expected + 2), "int"), evaluate "squared + item")

        match session.Value.CompileAssignment(frame, "squared", "100", localsAsParameters = true) with
        | Error diagnostics -> failwithf "%A" diagnostics
        | Ok compiled ->
            (queryMethod compiled).Invoke(null, args) |> ignore
            Assert.Equal(box 100, generator.GetField(field, all).GetValue machine)
