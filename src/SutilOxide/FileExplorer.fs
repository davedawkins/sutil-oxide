module SutilOxide.FileExplorer

//
// Copyright (c) 2022 David Dawkins
//

open System

open Browser.Dom
open Browser.Types
open Thoth.Json
open FileSystem
open Sutil
open Sutil.Core
open Sutil.CoreElements
open Sutil.Styling

open type Feliz.length
open PromiseResult
open SutilOxide.JsHelpers

type UI =
    static member divc (cls:string) (items : seq<SutilElement>) =
        Html.div [ Attr.className cls ; yield! items ]

let private norm (s : string) = s.Trim('/')

/// True if a change at `path` could affect the listing shown for `cwd` -- i.e. `path`'s parent
/// directory is `cwd`. norm also maps the root to "", which the ancestor tests below rely on.
let private cwdMatches (cwd : string) (path : string) =
    norm (Path.getFolderName path) = norm cwd

/// True if `path` IS `cwd`, or is an ancestor directory of it (including `cwd`'s immediate
/// parent) -- e.g. the folder the user is browsing, or any directory above it, gets renamed or
/// removed out from under them. `cwdMatches` alone never catches this: it compares against the
/// *parent* of the changed entry, which only ever equals a direct child relationship, not an
/// ancestor several levels up (#563 redteam finding; a rename cascades no descendant
/// notification -- `KeyedStorageFileSystemAsync.renameFile` emits exactly one event for the
/// renamed entry itself, unlike `removeDeep`, which does cascade -- so this has to be checked by
/// path prefix, not by waiting for a per-descendant event). Segment-bounded (`npath + "/"`) so
/// "docs" never falsely matches an unrelated "docsother".
let private isCwdUnderPath (cwd : string) (path : string) =
    let ncwd = norm cwd
    let npath = norm path
    ncwd = npath || npath = "" || ncwd.StartsWith(npath + "/")

/// True if `cwd` is `path` itself or an ancestor of it -- the mirror check to `isCwdUnderPath`,
/// needed for `Created`. `setFileContent`/`createFolderRecursive` auto-create every missing
/// intermediate folder along a nested write with notification suppressed (`notify=false`); only
/// the leaf entry's own event fires (#563 redteam finding, confirmed against
/// KeyedStorageFileSystemAsync.fs). So writing "docs/newsub/readme.md" when "newsub" doesn't yet
/// exist silently creates "newsub" as a new child of "docs" with no event of its own -- `cwd`
/// must refresh on the leaf's Created event too, not just on a direct child. This can trigger one
/// extra coalesced refresh for a write nested arbitrarily deep under an already-fully-existing
/// subtree; the leading+trailing debounce still bounds the total dispatch count per burst, so
/// that cost is acceptable against the alternative of a silently-stale listing.
let private cwdIsAncestorOf (cwd : string) (path : string) =
    let ncwd = norm cwd
    let npath = norm path
    ncwd = "" || npath = ncwd || npath.StartsWith(ncwd + "/")

/// Whether a filesystem-change event can change a names-only listing rooted at `cwd`.
/// `Updated` (content changed, name unchanged) never can -- the explorer only renders the
/// Files/Folders name arrays (#563). If a future feature reads file content here (a size
/// column, a preview), this becomes wrong -- update it then.
let shouldRefreshListing (cwd : string) (ev : FileSystemEvent) : bool =
    match ev.event with
    | FileSystemEventType.Updated -> false
    | FileSystemEventType.Created -> cwdIsAncestorOf cwd ev.path
    | FileSystemEventType.Removed -> cwdMatches cwd ev.path || isCwdUnderPath cwd ev.path
    | FileSystemEventType.Renamed newPath ->
        cwdMatches cwd ev.path || cwdMatches cwd newPath
        || isCwdUnderPath cwd ev.path || isCwdUnderPath cwd newPath

type Msg =
    | DropFiles of FileList
    | SelectPath of string
    | SetSelected of string
    | DeleteSelected
    | NewFile
    | SetError of Exception
    | ClearError
    | SetRenaming of bool
    | Created of string
    | RenameTo of string
    | Edit of string
    | Refresh
    | FetchListing
//    | TestIsFolder of string
    | SetCwdForce of string
    // | SetCwd of string
    | SetListing of (string * string[] * string[])

type SessionState = {
    Cwd : string
    Selected : string
    Editing : string
}

type Model = {
    RefreshId : int // Change this to force a redraw
    Cwd : string
    Fs : IFsAsync
    Selected : string
    Renaming : bool
    Error : Exception option
    Editing : string
    Files : string[]
    Folders : string[]
    /// The folder `Files` and `Folders` were listed from. `Cwd` changes at once, the listing later, so
    /// the view builds its paths from this one.
    Listed : string
}

// let saveSessionState (m : Model) =
//     window.localStorage.setItem("file-explorer-session", Encode.Auto.toString { Cwd = m.Cwd; Selected = m.Selected; Editing = m.Editing})

// let loadSessionState() =
//     match (window.localStorage.getItem("file-explorer-session")) with
//     | null -> None
//     | s -> 
//         match Decode.Auto.fromString<SessionState>(s) with
//         | Ok r -> r |> Some
//         | Error _ -> None

let defaultSessionState() = {
    Cwd = "/"
    Selected = ""
    Editing = ""
}

let init (fs : IFsAsync, s : SessionState) =
    {
        RefreshId = 0
        Fs = fs
        Cwd = s.Cwd
        Selected = s.Selected
        Files = Array.empty
        Folders = Array.empty
        Listed = s.Cwd
        Error = None
        Renaming = false
        Editing = s.Editing
    }, 
        Cmd.batch [
            Cmd.ofMsg FetchListing
            if s.Editing <> "" then Cmd.ofMsg (Edit s.Editing) else Cmd.none
        ]

let fetchListing (fs : IFsAsync) (path : string) : Promise<string[]*string[]> =
    promise {
        let! exists =
            fs.IsFolder path
        if not exists then failwith ("Not a folder: " + path)
        let! files = fs.Files path
        let! folders = fs.Folders path
        return files, folders
    }

let update edit drop msg (model : Model) =
//    Fable.Core.JS.console.log(sprintf "FileExplorer: %A" msg)
    match msg with

    | DropFiles fileList ->
        model, Cmd.OfFunc.perform ((drop()) fileList model.Fs) model.Listed (fun _ -> Refresh)

    // A listing for a folder Cwd has since left is stale; the newer fetch, or its error, decides.
    | SetListing (listed, _, _) when listed <> model.Cwd ->
        model, Cmd.none

    | SetListing (listed, files, folders) ->
        let selected = 
            if model.Selected = "" then
                ""
            else
                let name = Path.getFileName model.Selected
                // Same name in another folder is not the same entry: Delete would remove a file off screen.
                if FileSystem.Internal.canonical (Path.getFolderName model.Selected) = FileSystem.Internal.canonical listed && (files |> Array.contains name || folders |> Array.contains name) then
                    model.Selected
                else 
                    ""

        { model with Listed = listed; Files = files; Folders = folders; Error = None }, 
            Cmd.batch [
                Cmd.ofMsg Refresh
                Cmd.ofMsg (SetSelected selected)
            ]

    | FetchListing ->
        let cwd = model.Cwd
        model, Cmd.OfPromise.either (fetchListing model.Fs) cwd (fun (files, folders) -> SetListing (cwd, files, folders)) SetError

    | Refresh -> { model with RefreshId = model.RefreshId + 1 }, Cmd.none

    | SetCwdForce d ->
        { model with Cwd = d }, Cmd.ofMsg FetchListing

    // | SetCwd d ->
    //     model, Cmd.OfPromise.either (model.Fs.IsFolder) d (fun isFolder -> if isFolder then SetCwdForce d else (SetError (System.Exception ("Not a folder: " + d)))) (SetError)

    | Edit name ->
        if (name <> "") then
            edit (Path.combine model.Listed name)
        { model with Editing = name }, Cmd.none

    | RenameTo name ->
        let tryRename () =
            promise {
                if name.Contains("/") then failwithf "Invalid file name: %s" name
                if (model.Selected <> "") then
                    do! model.Fs.RenameFile( model.Selected, Path.combine model.Listed name )
            }
        { model with Renaming = false }, Cmd.OfPromise.either tryRename () (fun _ -> SetSelected model.Selected) SetError

    | SetRenaming z ->
        { model with Renaming = z }, Cmd.none

    | ClearError ->
        { model with Error = None }, Cmd.none

    | SetError x ->
        { model with Error = Some x }, Cmd.none

    | SetSelected (s : string) ->
        // canonical, not stripped: rows compare Selected against Path.combine output, rooted since fsimgo#998
        { model with Selected = (if s = "" then "" else FileSystem.Internal.canonical s) ; Renaming = false}, Cmd.none

    | SelectPath path ->
        let folder = Path.getFolderName(path)
        if folder = model.Cwd && folder = model.Listed then
            model, Cmd.ofMsg (SetSelected path)
        else
            model, 
                Cmd.batch [
                    Cmd.ofMsg (SetSelected path)
                    Cmd.ofMsg (SetCwdForce (Path.getFolderName path))
                ]

    | DeleteSelected ->
        let tryDelete() =
            let fs = model.Fs

            promise {
                if model.Selected = "" then return ()

                let path = model.Selected
                let! isFile = fs.IsFile path  

                if isFile  then
                    do! fs.RemoveFile path
                else
                    let! isFolder = fs.IsFolder path  
                    if isFolder then
                        let! files = fs.Files path  
                        let! isEmpty = fs.Files path |> Promise.map (fun a -> a.Length = 0)

                        if isEmpty then
                            do! model.Fs.RemoveFile path
                        else
                            failwith ("Folder is not empty")
                    else
                        failwith ("Not a file: " + path)
            }

        model, Cmd.OfPromise.either tryDelete () (fun _ -> ClearError) SetError

    | Created name ->
        model, Cmd.batch [ Cmd.ofMsg (SetSelected name); Cmd.ofMsg (SetRenaming true) ]

    | NewFile ->

        let tryCreate() =
            promise {
                let name = "NewFile.md"
                do! model.Fs.SetFileContent( Path.combine (model.Listed) name, "" )
                return Path.combine model.Listed  name
            }

        model, Cmd.OfPromise.either tryCreate () Created SetError

let updateWithSaveSession edit drop msg model =
    let result = update edit drop msg model
    //saveSessionState (fst result)
    result

let css = [
    rule ".file-explorer" [
        Css.displayFlex
        Css.flexDirectionColumn
        Css.gap (rem 0.5)
        Css.userSelectNone
        Css.height (percent 100)
    ]

    rule ".file-explorer-buttons" [
        Css.displayFlex
        Css.flexDirectionRow
        Css.gap (rem 0.15)
    ]

    rule ".file-explorer-entries" [
        Css.displayFlex
        Css.flexDirectionColumn
        Css.gap (rem 0.2)
        // Css.fontSize (px 12)
    ]

    rule ".fx-entry" [
        Css.cursorPointer
        Css.padding (px 2)
        Css.paddingLeft (rem 0.5)
        Css.displayFlex
        Css.alignItemsCenter
        Css.gap (rem 0.25)
    ]

    // rule ".file-explorer-entries .selected" [
    //     Css.backgroundColor "#DDDDDD"
    // ]

    rule ".fx-entry.selected" [
        Css.backgroundColor "var(--xfs-button-active)"
    ]

    rule ".file-explorer i" [
        Css.displayInlineBlock
        Css.width (rem 1.2)
//        Css.color ("#888888")
    ]

    rule ".file-explorer .dragging" [
        Css.opacity 0.5
    ]

]
let buttons m dispatch=
    UI.divc "file-explorer-buttons" [
        Html.button [
            text "Up"
            Ev.onClick (fun _ -> ())
        ]
        Html.button [
            text "New File"
            Ev.onClick (fun _ -> dispatch NewFile)
        ]
        Html.button [
            text "New Folder"
            Ev.onClick (fun _ -> ())
        ]
        Html.button [
            text "Rename"
            Ev.onClick (fun _ -> dispatch (SetRenaming true))
        ]
        Html.button [
            text "Edit"
            Ev.onClick (fun _ -> dispatch (Edit m.Selected))
        ]
        Html.button [
            text "Delete"
            Ev.onClick (fun _ -> dispatch DeleteSelected)
        ]
    ]

let isRoot f = f = "/" || f = ""

/// Leading-plus-trailing coalescing: the first qualifying call after a quiet period runs `f`
/// immediately (so a single user action -- New File, Rename, Delete -- refreshes with no added
/// latency, matching pre-#563 behaviour); further calls within `delayMs` are absorbed and, if any
/// arrived, `f` runs once more when the burst goes quiet (so a bulk create/extract/checkout still
/// converges on the final state instead of missing entries created after the leading refresh).
/// Trailing-only would leave every single action (delayMs) slower than before #563 -- a redteam
/// finding on this issue.
let private leadingAndTrailing (schedule : TimeoutFn) (delayMs : int) (f : unit -> unit) : unit -> unit =
    let mutable inCooldown = false
    let mutable pendingTrailing = false
    fun () ->
        if inCooldown then
            pendingTrailing <- true
        else
            inCooldown <- true
            f()
            schedule delayMs (fun () ->
                inCooldown <- false
                if pendingTrailing then
                    pendingTrailing <- false
                    f())

/// Wires filesystem-change events to `dispatch FetchListing`, filtered by `shouldRefreshListing`
/// and coalesced via `leadingAndTrailing` so a burst of relevant events (bulk create/extract/
/// checkout) produces at most two refreshes -- immediate + one final -- instead of one per event,
/// while a single event still refreshes immediately (#563).
let wireFsEvents (schedule : TimeoutFn) (getCwd : unit -> string) (dispatch : Msg -> unit) : FileSystemEvent -> unit =
    let refresh = leadingAndTrailing schedule 500 (fun () -> dispatch FetchListing)
    fun ev ->
        if shouldRefreshListing (getCwd()) ev then
            refresh()

let fileExplorer (classifier : string -> string) iconselector dispatch (m : Model) =

    let handleDragOver dispatch (e : Browser.Types.DragEvent) =
        // Fable.Core.JS.console.log( e.dataTransfer.types )
        let types : string[] = unbox e.dataTransfer.types
        let contains (s : string) (a : string[]) = a |> Array.contains s
        if (types |> contains("Files")) || (types |> contains("application/x-moz-file")) then
            e.preventDefault()

    let handleDrop dispatch (e : Browser.Types.DragEvent) =
        e.preventDefault();
        let files = e.dataTransfer.files;
        dispatch (DropFiles files)

    let cwd = m.Listed
    let fs = m.Fs

    let icon path def =
        match iconselector path with
        | "" -> def
        | s -> s
        |> UI.Icon.makeFa
        
    UI.divc "file-explorer" [
        Ev.onDragOver (handleDragOver dispatch)
        Ev.onDrop (handleDrop dispatch)

        //buttons m dispatch
        UI.divc "file-explorer-entries" [

            if (not (isRoot cwd)) then
                let parent = Path.getFolderName(cwd)
                UI.divc ("fx-entry fx-folder " + classifier "[parent]") [
                    Html.ic (icon "[parent]" "fa-arrow-up") []
                    text "[parent]"
                    Ev.onMouseDown( fun e ->
                        e.stopPropagation()
                        e.preventDefault()
                    )
                    Ev.onMouseUp( fun e ->
                        DomHelpers.rafu (fun _ -> parent |> SetSelected |> dispatch)
                    )
                    Ev.onDblClick (fun e ->
                        e.preventDefault(); 
                        dispatch (SetCwdForce parent)
                    )
                    if m.Selected = parent then
                        Attr.className "selected"
                ]

            m.Folders
                |> Array.sortBy (fun s -> s.ToLower())
                |> Array.map (fun name ->
                    let path = Path.combine cwd name
                    UI.divc ("fx-entry fx-folder " + classifier path) [
                        Html.ic (icon path "fa-folder") []
                        text name
                        Ev.onMouseDown( fun e ->
                            e.stopPropagation()
                            e.preventDefault()
                        )
                        Ev.onMouseUp( fun e ->
                            DomHelpers.rafu (fun _ -> path |> SetSelected |> dispatch)
                        )
                        Ev.onDblClick (fun e ->
                            e.preventDefault(); 
                            dispatch (SetCwdForce (Path.combine cwd name))
                        )
                        if m.Selected = path then
                            Attr.className "selected"
                    ])
                |> fragment

            m.Files
                |> Array.sortBy (fun s -> s.ToLower())
                |> Array.map (fun name ->
                    let path = Path.combine cwd name
                    if m.Selected = path && m.Renaming then
                        Html.input [
                            autofocus
                            Attr.value name
                            Ev.onKeyDown (fun e ->
                                let value = (e.target :?> HTMLInputElement).value
                                match e.key with
                                | "Enter" ->
                                    if value <> "" && value <> name then
                                        (dispatch (RenameTo value))
                                    else
                                        dispatch (SetRenaming false)
                                | "Escape" ->
                                    dispatch (SetRenaming false)
                                | _ -> ()
                            )
                        ]
                    else
                        UI.divc ("fx-entry fx-file " + classifier path) [
                            Attr.draggable true

                            Html.ic (icon path "fa-file-o") []
                            Html.spanc "file-name" [ text name ]
                            // Html.spanc "file-created" 
                            //     [ Bind.promise(
                            //         fs.GetCreatedAt(path), (fun dt -> text (dt.ToString())), text "", fun s -> text (s.ToString())
                            //     ) ]

                            // Html.spanc "file-modified" [ text (fs.GetCreatedAt(path).ToString())  ]

                            Ev.onClick (fun e ->
                                DomHelpers.timeout (fun _ -> path |> SetSelected |> dispatch) 10
                                    |> ignore
                            )

                            Ev.onDblClick (fun e ->
                                name |> Edit |> dispatch
                            )



                            // Ev.onDragStart (fun e ->
                            //     (e.target :?> HTMLElement).classList.add "dragging"
                            // )

                            // Ev.onDragEnd( fun e ->
                            //     (e.target :?> HTMLElement).classList.remove "dragging"
                            // )

                            if m.Selected = path then
                                Attr.className "selected"
                ])
                |> fragment
        ]
        UI.divc "file-explorer-error" [
            text (m.Error |> Option.map (fun e -> e.Message) |> Option.defaultValue "")
        ]
    ] |> withStyle css


///
/// Show files and folders, with ability to create, rename, remove
/// 
type FileExplorer( fs : IFsAsync ) =

    let mutable onEdit : string -> unit = ignore
    let mutable onDrop : FileList -> IFsAsync -> string -> bool = fun _ _ _ -> false

    let create fs =
        (fs,defaultSessionState()) |> Sutil.Store.makeElmish init (updateWithSaveSession (fun f -> onEdit f) (fun _ -> onDrop)) ignore

    let model, dispatch = create fs

    let currentFolderSignal = 
        model .> _.Cwd |> SutilOxide.Reactive.Signal.fromObservable (model.Value.Cwd)

    let view  classifier iconselector =
        Bind.el( model, fileExplorer classifier iconselector dispatch )

    let exists (items : string[]) (path : string) =
        items |> Array.exists (fun f -> path = Path.combine (model.Value.Listed) f)

    // Released by Dispose: an explorer that outlives what it shows otherwise handles every later change to the store. Until the
    // release lands a change can still arrive, and the disposed model has no folder to read.
    let mutable disposed = false
    let changes = fs.OnChanged( wireFsEvents (createTimeout()) (fun () -> if disposed then "" else model.Value.Cwd) dispatch )

    with
        member _.View( classifier : string -> string, iconselector : string -> string ) = view classifier iconselector 
        member _.OnEdit( h : string -> unit) = onEdit <- h
        member _.OnDrop( h : FileList -> IFsAsync -> string -> bool ) = onDrop <- h
        member _.Dispatch = dispatch
        member _.Selected = model.Value.Selected
        member _.SelectedSignal = model .> _.Selected |> SutilOxide.Reactive.Signal.fromObservable ""
        
        member _.CurrentFolder = model.Value.Cwd
        member _.CurrentFolderSignal = currentFolderSignal

        member __.SelectPath( path : string ) =
            dispatch (SelectPath path)

        member _.Files = model.Value.Files
        member _.Folders = model.Value.Folders
        member __.ExistsInCwd( path : string ) = 
            exists (__.Files) path || exists (__.Folders) path
        member __.IsFileInCwd( path : string ) =
            exists (__.Files) path

        interface System.IDisposable with
            member _.Dispose() =
                disposed <- true
                changes |> Promise.iter (fun stop -> stop.Dispose())
                // The model too: a store left undisposed keeps its subscriptions, and the handlers they reach
                model.Dispose()
        // member __.IsFolderInCwd( path : string ) = 
            // Fable.Core.JS.console.log("IsFolder: ", path, __.Folders)
            // path = "/" || exists (__.Folders) path

