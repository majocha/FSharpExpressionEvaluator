namespace FSharp.ExpressionEvaluator

open System
open System.Collections.Generic
open System.ComponentModel.Composition
open System.Diagnostics
open EnvDTE
open Microsoft.VisualStudio.Shell
open Microsoft.VisualStudio.Text
open Microsoft.VisualStudio.Text.Classification
open Microsoft.VisualStudio.Text.Editor
open Microsoft.VisualStudio.Utilities

/// Whether the debugger's current frame is an F# frame. A read through DTE for each typed character
/// is too slow, so the answer is kept until the debugger changes its frame or its mode.
type internal CurrentFrame(services: IServiceProvider) =

    let dte = services.GetService typeof<DTE> :?> DTE
    // This object raises the events only while something holds it.
    let events = dte.Events.DebuggerEvents
    let mutable isFSharp: bool voption = ValueNone

    do
        events.add_OnContextChanged (fun _ _ _ _ -> isFSharp <- ValueNone)
        events.add_OnEnterBreakMode (fun _ _ -> isFSharp <- ValueNone)
        events.add_OnEnterRunMode (fun _ -> isFSharp <- ValueNone)
        events.add_OnEnterDesignMode (fun _ -> isFSharp <- ValueNone)

    member _.IsFSharp =
        match isFSharp with
        | ValueSome value -> value
        | ValueNone ->
            let value =
                match dte.Debugger.CurrentStackFrame with
                | null -> false
                | frame -> frame.Language = "F#"

            isFSharp <- ValueSome value
            value

/// Colors the input lines of the Immediate window that were typed in an F# frame.
///
/// The window has input and output in one buffer, without a mark between them. But the debugger
/// writes output only above the last line, and input is always typed on the last line. So an edit
/// that puts text on the last line makes an input line, and `inputs` keeps the start of each one.
type internal ImmediateClassifier(buffer: ITextBuffer, types: IClassificationTypeRegistryService, isFSharpFrame: unit -> bool) as this =

    let classificationChanged = Event<EventHandler<ClassificationChangedEventArgs>, ClassificationChangedEventArgs>()
    // Positive: output that the debugger writes before a line in work moves the start of that line.
    let inputs = List<ITrackingPoint>()

    let isBlank (line: ITextSnapshotLine) = String.IsNullOrWhiteSpace(line.GetText())

    let isInput (line: ITextSnapshotLine) =
        inputs.Exists(fun start -> start.GetPosition line.Snapshot = line.Start.Position)

    let linesBetween (first: ITextSnapshotLine) (last: ITextSnapshotLine) =
        [ for number in first.LineNumber .. last.LineNumber -> first.Snapshot.GetLineFromLineNumber number ]

    let onChanged (e: TextContentChangedEventArgs) =
        try
            let snapshot = e.After
            let last = snapshot.GetLineFromLineNumber(snapshot.LineCount - 1)

            let typed =
                e.Changes
                |> Seq.filter (fun c -> c.NewEnd > last.Start.Position || c.NewPosition >= last.Start.Position)
                |> Seq.toList

            if not typed.IsEmpty then
                // A paste can add more than one line.
                let first =
                    snapshot.GetLineFromPosition(typed |> List.map _.NewPosition |> List.min)

                let edited = SnapshotSpan(first.Start, last.End)

                inputs.RemoveAll(fun start ->
                    let position = start.GetPosition snapshot
                    position >= edited.Start.Position && position <= edited.End.Position)
                |> ignore

                if not (isBlank last) && Settings.enabled () && isFSharpFrame () then
                    for line in linesBetween first last do
                        inputs.Add(snapshot.CreateTrackingPoint(line.Start.Position, PointTrackingMode.Positive))

                classificationChanged.Trigger(this, ClassificationChangedEventArgs edited)
        with e ->
            Log.exn "IW" "a change of the Immediate window" e

    do buffer.Changed.Add onChanged

    interface IClassifier with
        [<CLIEvent>]
        member _.ClassificationChanged = classificationChanged.Publish

        member _.GetClassificationSpans span =
            let spans = List<ClassificationSpan>()

            try
                if span.Length > 0 && inputs.Count > 0 then
                    for line in linesBetween (span.Start.GetContainingLine()) (span.End.GetContainingLine()) do
                        if isInput line then
                            let time = Stopwatch.StartNew()
                            let colors = InputColors.ofLine (line.GetText())

                            Log.verbose "IW" (fun () ->
                                let names = colors |> List.map (fun struct (_, _, name) -> name) |> String.concat " "
                                $"'{line.GetText()}': {names} ({time.ElapsedMilliseconds} ms)")

                            for struct (start, length, name) in colors do
                                match types.GetClassificationType name with
                                | null -> ()
                                | color -> spans.Add(ClassificationSpan(SnapshotSpan(line.Start + start, length), color))
            with e ->
                Log.exn "IW" "the colors of the Immediate window" e

            spans

/// The Immediate window's content type is "Command", which the Command Window has too. A C# frame
/// changes it to "CSharp", and the next F# frame changes it back. The classifier stays with the
/// buffer, so the F# lines get their colors again.
[<Export(typeof<IClassifierProvider>)>]
[<ContentType "Command">]
type internal ImmediateClassifierProvider
    [<ImportingConstructor>]
    ([<Import(typeof<SVsServiceProvider>)>] services: IServiceProvider, types: IClassificationTypeRegistryService) =

    // The first edit makes it, because DTE is not necessary before.
    let frame = lazy CurrentFrame services

    interface IClassifierProvider with
        member _.GetClassifier buffer =
            buffer.Properties.GetOrCreateSingletonProperty(fun () ->
                ImmediateClassifier(buffer, types, (fun () -> frame.Value.IsFSharp)))
            :> IClassifier

/// Gives the Immediate window the text editor's colors. The window has its own category in Fonts and
/// Colors, without colors for code. The editor then uses the default colors, which are for a light
/// background. Only the foregrounds are copied, so the window keeps its own font and background.
/// Changes to a format map stay in memory: the user's settings do not change.
[<Export(typeof<IWpfTextViewCreationListener>)>]
[<ContentType "Command">]
[<TextViewRole "COMMANDVIEW">]
type internal ImmediateColorsFromEditor
    [<ImportingConstructor>]
    (maps: IClassificationFormatMapService, types: IClassificationTypeRegistryService) =

    let copy (editor: IClassificationFormatMap) (window: IClassificationFormatMap) =
        window.BeginBatchUpdate()

        try
            for name in InputColors.classifications do
                match types.GetClassificationType name with
                | null -> ()
                | color ->
                    let foreground = editor.GetTextProperties(color).ForegroundBrush
                    let properties = window.GetExplicitTextProperties color
                    window.SetExplicitTextProperties(color, properties.SetForegroundBrush foreground)
        finally
            window.EndBatchUpdate()

    interface IWpfTextViewCreationListener with
        member _.TextViewCreated view =
            let editor = maps.GetClassificationFormatMap "text"
            let window = maps.GetClassificationFormatMap(view :> ITextView)
            // The copy changes the window's map, which raises the event again.
            let copying = ref false

            let update () =
                if not copying.Value then
                    copying.Value <- true

                    try
                        try
                            copy editor window
                        with e ->
                            Log.exn "IW" "the copy of the editor's colors" e
                    finally
                        copying.Value <- false

            update ()

            // A new theme or a change in Fonts and Colors resets the maps.
            let subscriptions =
                [ editor.ClassificationFormatMappingChanged.Subscribe(fun _ -> update ())
                  window.ClassificationFormatMappingChanged.Subscribe(fun _ -> update ()) ]

            view.Closed.Add(fun _ -> subscriptions |> List.iter _.Dispose())
