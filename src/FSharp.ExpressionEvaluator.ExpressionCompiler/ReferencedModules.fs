/// The assemblies that the debuggee's loaded modules reference but that are not loaded themselves,
/// as modules of an evaluation session (docs/DESIGN.md §6.2). No dependency on Concord.
module internal FSharp.ExpressionEvaluator.ReferencedModules

#nowarn "9"

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open Microsoft.FSharp.NativeInterop
open FSharp.ExpressionEvaluator.Evaluation

/// Reads an image's metadata: `read` must not keep the reader or values that refer to it.
let private readMetadata (image: DebuggeeImage) (read: MetadataReader -> 'T) =
    match image with
    | DebuggeeImage.Metadata(metadata, _) ->
        use ptr = fixed metadata
        read (MetadataReader(ptr, metadata.Length))
    | DebuggeeImage.PE image ->
        use pe = new PEReader(new MemoryStream(image, false))
        read (pe.GetMetadataReader())

/// The module version ID: two builds of an assembly have different ones.
let private mvid (md: MetadataReader) =
    md.GetGuid(md.GetModuleDefinition().Mvid)

/// The directories of modules, by the modules' paths. A module without a full path has none.
let directoriesOf (paths: string list) =
    paths
    |> List.choose (fun path ->
        try
            if Path.IsPathRooted path then
                Path.GetDirectoryName path |> Option.ofObj
            else
                None
        with :? ArgumentException ->
            None)
    |> List.distinctBy _.ToUpperInvariant()

/// The file of a not-loaded assembly in one of the directories, when it is the very assembly the
/// debugger found: the module version IDs must be equal. So a file of the same name on this machine
/// can't stand in for the one of a remote debuggee.
let private tryReadFile (directories: string list) (fileName: string) (found: DebuggeeImage) =
    let expected = readMetadata found mvid

    directories
    |> List.tryPick (fun directory ->
        try
            let path = Path.Combine(directory, fileName)

            if File.Exists path then
                let image = DebuggeeImage.PE(File.ReadAllBytes path)
                if readMetadata image mvid = expected then Some image else None
            else
                None
        with e ->
            Log.exn "EE" $"{fileName} in a directory of the debuggee's modules" e
            None)

let private fsharpCore = "FSharp.Core"

/// The modules for what the `loaded` modules reference but that is not loaded. A loaded module comes
/// with its assembly's simple name and references. `metadataOf` gives the metadata of an assembly
/// that is not loaded, as the debugger finds it.
///
/// The debugger gives no F# resources of such an assembly. The session can do without most of these
/// assemblies, but not without FSharp.Core, which is only referenced until the program first uses
/// it. Its resources then come from its file, beside the loaded modules.
///
/// The compiler opens FSharp.Core's namespaces only when it finds the types that they use, so the
/// assemblies of these types are added. Until `netstandard` is loaded, no loaded module names them.
let modules (metadataOf: AssemblyName -> byte[] option) (loaded: (DebuggeeModule * string * AssemblyName list) list) =
    let loadedImages = loaded |> List.map (fun (m, name, _) -> name, m.Image) |> Map.ofList
    let notLoadedImages = Dictionary<string, DebuggeeImage option>()

    /// The image of a not-loaded assembly; the debugger is asked once for each.
    let notLoadedImage (reference: AssemblyName) =
        match notLoadedImages.TryGetValue reference.Name with
        | true, image -> image
        | _ ->
            let image = metadataOf reference |> Option.map (fun metadata -> DebuggeeImage.Metadata(metadata, []))
            notLoadedImages[reference.Name] <- image
            image

    let imageOf (reference: AssemblyName) =
        loadedImages.TryFind reference.Name |> Option.orElseWith (fun () -> notLoadedImage reference)

    let referenced =
        loaded
        |> List.collect (fun (_, _, references) -> references)
        |> List.distinctBy _.Name

    let fsharpCoreTypes =
        match referenced |> List.tryFind (fun r -> r.Name = fsharpCore) |> Option.bind imageOf with
        | Some image ->
            let forwarders = Dictionary<string, Map<string * string, AssemblyName> option>()

            let forwardersOf (assembly: AssemblyName) =
                match forwarders.TryGetValue assembly.Name with
                | true, known -> known
                | _ ->
                    let known = imageOf assembly |> Option.map (fun image -> readMetadata image MetadataTypes.typeForwarders)
                    forwarders[assembly.Name] <- known
                    known

            readMetadata image (MetadataTypes.assembliesOfReferencedTypes forwardersOf)
        | None -> []

    let fsharpCoreFile image =
        let directories = directoriesOf [ for m, _, _ in loaded -> m.FileName ]
        let file = tryReadFile directories (fsharpCore + ".dll") image

        if file.IsSome then
            Log.write "EE" "FSharp.Core is not loaded yet: read from its file"

        file

    referenced @ fsharpCoreTypes
    |> List.distinctBy _.Name
    |> List.filter (fun r -> not (loadedImages.ContainsKey r.Name))
    |> List.choose (fun r -> notLoadedImage r |> Option.map (fun image -> r, image))
    |> List.map (fun (reference, image) ->
        let file = if reference.Name = fsharpCore then fsharpCoreFile image else None

        {
            // A path that names it but doesn't exist: the compiler reads nothing from disk.
            FileName = Path.Combine(Path.GetTempPath(), "FSharpExpressionEvaluator", "not-loaded", reference.Name + ".dll")
            Image = file |> Option.defaultValue image
            IsOptional = file.IsNone
        })
