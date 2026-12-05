module PhgPlatformReader

open System
open System.Collections.Generic
open System.IO
open System.Text
open ClefArena.SyntaxKinds
open ClefCompilerService.CompilerTypes
open ClefCompilerService.FidprojLoader
open ClefCompilerService.ProjectService

[<Struct>]
type NodeRef =
    val FileIndex: int
    val LocalId: int
    new(fileIndex: int, localId: int) = { FileIndex = fileIndex; LocalId = localId }

type BindingInfo = {
    FileIndex: int
    FilePath: string
    LocalId: int
    GlobalId: int
    ModulePath: string
    ShortName: string
    QualifiedName: string
    IsMutable: bool
    RhsLocalId: int
    RetTypeLocalId: int
    RetTypeShortName: string option
    AttrsLocalId: int
    ExternAttr: (string * string) option
    HasQuoteRhs: bool
}

type RecordTypeInfo = {
    FileIndex: int
    Name: string
    QualifiedName: string
    FieldNames: string list
}

type CheckedProject = {
    Project: ProjectCheckResult
    SourceTexts: Map<string, string>
    Bindings: BindingInfo list
    BindingsByGlobal: Dictionary<int, BindingInfo>
    BindingsByQualified: Dictionary<string, BindingInfo>
    BindingsByShort: Dictionary<string, BindingInfo list>
    RecordTypes: Dictionary<string, RecordTypeInfo>
    FileOpens: string list[]
}

let private tokText (a: ParseArena) (tokIdx: int) : string =
    if tokIdx >= 0 && tokIdx < a.TokenCount then
        let s = Encoding.UTF8.GetString(a.TokenSpan(tokIdx))
        if s.Length >= 4 && s.StartsWith("``", StringComparison.Ordinal) && s.EndsWith("``", StringComparison.Ordinal) then
            s.Substring(2, s.Length - 4)
        else s
    else ""

let private readLongIdent (a: ParseArena) (nodeId: int) : string option =
    if nodeId < 0 || nodeId >= a.NodeCount then None
    else
        let n = a.Nodes.[nodeId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprIdent ->
            let s = tokText a n.Token
            if s.Length > 0 then Some s else None
        | NodeKind.ExprLongIdent when n.Right >= 1 ->
            let parts =
                [| for j in 0 .. n.Right - 1 -> tokText a a.Extra.[n.Left + j] |]
                |> Array.filter (fun s -> s.Length > 0)
            if parts.Length > 0 then Some (String.concat "." parts) else None
        | NodeKind.TypeLongIdent when n.Right >= 1 ->
            let parts =
                [| for j in 0 .. n.Right - 1 -> tokText a a.Extra.[n.Left + j] |]
                |> Array.filter (fun s -> s.Length > 0)
            if parts.Length > 0 then Some (String.concat "." parts) else None
        | _ -> None

let private readLongIdentTail (a: ParseArena) (nodeId: int) : string option =
    match readLongIdent a nodeId with
    | None -> None
    | Some s ->
        let dot = s.LastIndexOf '.'
        if dot >= 0 then Some (s.Substring(dot + 1)) else Some s

let private unescapeStringLiteral (raw: string) : string option =
    if raw.Length >= 6 && raw.StartsWith("\"\"\"") && raw.EndsWith("\"\"\"") then
        Some (raw.Substring(3, raw.Length - 6))
    elif raw.Length >= 3 && raw.StartsWith("@\"") && raw.EndsWith("\"") then
        Some (raw.Substring(2, raw.Length - 3).Replace("\"\"", "\""))
    elif raw.Length >= 2 && raw.[0] = '"' && raw.[raw.Length - 1] = '"' then
        let sb = StringBuilder(raw.Length - 2)
        let mutable i = 1
        let last = raw.Length - 1
        while i < last do
            let c = raw.[i]
            if c = '\\' && i + 1 < last then
                match raw.[i + 1] with
                | 'n' -> sb.Append('\n') |> ignore; i <- i + 2
                | 'r' -> sb.Append('\r') |> ignore; i <- i + 2
                | 't' -> sb.Append('\t') |> ignore; i <- i + 2
                | '\\' -> sb.Append('\\') |> ignore; i <- i + 2
                | '"' -> sb.Append('"') |> ignore; i <- i + 2
                | '\'' -> sb.Append('\'') |> ignore; i <- i + 2
                | other -> sb.Append(other) |> ignore; i <- i + 2
            else
                sb.Append(c) |> ignore
                i <- i + 1
        Some (sb.ToString())
    else None

let private parseIntLiteral (raw: string) : int64 option =
    let mutable s = raw.Replace("_", "")
    while s.Length > 0 && (let c = s.[s.Length - 1] in c = 'L' || c = 'l' || c = 'u' || c = 'U' || c = 'y' || c = 's' || c = 'n' || c = 'I') do
        s <- s.Substring(0, s.Length - 1)
    if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
        try Some (Convert.ToInt64(s.Substring(2), 16)) with _ -> None
    elif s.StartsWith("0b", StringComparison.OrdinalIgnoreCase) then
        try Some (Convert.ToInt64(s.Substring(2), 2)) with _ -> None
    elif s.StartsWith("0o", StringComparison.OrdinalIgnoreCase) then
        try Some (Convert.ToInt64(s.Substring(2), 8)) with _ -> None
    else
        match Int64.TryParse(s) with
        | true, v -> Some v
        | _ -> None

let private extractBindingName (a: ParseArena) (headPat: int) : string option =
    let rec go patId depth =
        if patId < 0 || patId >= a.NodeCount || depth > 16 then None
        else
            let n = a.Nodes.[patId]
            match byte (n.Header &&& 0xFF) with
            | NodeKind.PatNamed | NodeKind.PatOptionalVal ->
                let s = tokText a n.Token
                if s.Length > 0 then Some s else None
            | NodeKind.PatParen | NodeKind.PatTyped ->
                go n.Left (depth + 1)
            | NodeKind.PatAttrib ->
                go n.Right (depth + 1)
            | NodeKind.PatLongIdent ->
                let fl = byte ((n.Header >>> 8) &&& 0xFF)
                if fl = 0uy then
                    let s =
                        if n.Right >= 1 then tokText a a.Extra.[n.Left + n.Right - 1]
                        else tokText a n.Token
                    if s.Length > 0 then Some s else None
                elif (fl = 1uy || fl = 2uy) && n.Right >= 1 then
                    go a.Extra.[n.Left] (depth + 1)
                else None
            | _ -> None
    go headPat 0

let private extractTypeShortName (a: ParseArena) (tyId: int) : string option =
    let rec go id depth =
        if id < 0 || id >= a.NodeCount || depth > 16 then None
        else
            let n = a.Nodes.[id]
            match byte (n.Header &&& 0xFF) with
            | NodeKind.TypeLongIdent -> readLongIdentTail a id
            | NodeKind.TypeParen -> go n.Left (depth + 1)
            | NodeKind.TypeApp | NodeKind.TypeLongIdentApp ->
                match readLongIdentTail a n.Left with
                | Some "Expr" when n.Right >= 1 ->
                    let inner =
                        if byte (n.Header &&& 0xFF) = NodeKind.TypeLongIdentApp then a.Extra.[n.Left + 1]
                        else n.Right
                    go inner (depth + 1)
                | Some nm -> Some nm
                | None -> go n.Left (depth + 1)
            | _ -> None
    go tyId 0

let private tryExtractFidelityExtern (a: ParseArena) (attrsNodeId: int) : (string * string) option =
    let rec readStrLit id =
        if id < 0 || id >= a.NodeCount then None
        else
            let n = a.Nodes.[id]
            match byte (n.Header &&& 0xFF) with
            | NodeKind.ExprParen -> readStrLit n.Left
            | NodeKind.ExprConst -> unescapeStringLiteral (tokText a n.Token)
            | _ -> None
    let checkAttr attrId =
        if attrId < 0 || attrId >= a.NodeCount then None
        else
            let nd = a.Nodes.[attrId]
            let attrName =
                if nd.Left >= 0 && nd.Left < a.NodeCount then readLongIdentTail a nd.Left
                else Some (tokText a nd.Token)
            match attrName with
            | Some "FidelityExtern" | Some "FidelityExternAttribute" when nd.Right >= 0 && nd.Right < a.NodeCount ->
                let mutable arg = nd.Right
                while arg >= 0 && arg < a.NodeCount && byte (a.Nodes.[arg].Header &&& 0xFF) = NodeKind.ExprParen do
                    arg <- a.Nodes.[arg].Left
                let an = a.Nodes.[arg]
                if byte (an.Header &&& 0xFF) = NodeKind.ExprTuple && an.Right >= 2 then
                    match readStrLit a.Extra.[an.Left], readStrLit a.Extra.[an.Left + 1] with
                    | Some lib, Some sym -> Some (lib, sym)
                    | _ -> None
                elif byte (an.Header &&& 0xFF) = NodeKind.ExprConst then
                    match readStrLit arg with
                    | Some sym -> Some ("", sym)
                    | None -> None
                else None
            | _ -> None
    let rec walk id =
        if id < 0 || id >= a.NodeCount then None
        else
            let n = a.Nodes.[id]
            match byte (n.Header &&& 0xFF) with
            | NodeKind.Attribute -> checkAttr id
            | NodeKind.AttributeList ->
                let mutable res = None
                for j = 0 to n.Right - 1 do
                    if res.IsNone then res <- walk a.Extra.[n.Left + j]
                res
            | _ -> None
    walk attrsNodeId

let private buildCheckedProject (project: ProjectCheckResult) (sourceTexts: Map<string, string>) : CheckedProject =
    let rev = project.Check.Revision
    let arenas = project.Check.FileArenas
    let fileNames = project.Check.FileNames
    let bindings = ResizeArray<BindingInfo>()
    let byGlobal = Dictionary<int, BindingInfo>()
    let byQual = Dictionary<string, BindingInfo>(StringComparer.Ordinal)
    let byShort = Dictionary<string, ResizeArray<BindingInfo>>(StringComparer.Ordinal)
    let recordTypes = Dictionary<string, RecordTypeInfo>(StringComparer.Ordinal)
    let fileOpens = Array.init arenas.Length (fun _ -> ResizeArray<string>())

    let addShort (k: string) (b: BindingInfo) =
        match byShort.TryGetValue(k) with
        | true, list -> list.Add(b)
        | false, _ ->
            let list = ResizeArray<BindingInfo>()
            list.Add(b)
            byShort.[k] <- list

    for fi = 0 to arenas.Length - 1 do
        let a = arenas.[fi]
        let fPath = Path.GetFullPath fileNames.[fi]
        let baseId = rev.FileNodeBases.[fi]
        let rec walk (nid: int) (modPath: string) (pendingAttrs: int) =
            if nid < 0 || nid >= a.NodeCount then ()
            else
                let n = a.Nodes.[nid]
                let k = byte (n.Header &&& 0xFF)
                match k with
                | NodeKind.File ->
                    for j = 0 to n.Right - 1 do
                        walk a.Extra.[n.Left + j] modPath -1
                | NodeKind.Module | NodeKind.Namespace ->
                    let flags = byte ((n.Header >>> 8) &&& 0xFF)
                    if flags = 2uy then
                        for j = 0 to n.Right - 1 do
                            walk a.Extra.[n.Left + j] modPath -1
                    else
                        let nameOpt = if n.Right >= 1 then readLongIdent a a.Extra.[n.Left] else None
                        let nextMod =
                            match nameOpt with
                            | Some nm -> if modPath.Length = 0 then nm else modPath + "." + nm
                            | None -> modPath
                        for j = 1 to n.Right - 1 do
                            walk a.Extra.[n.Left + j] nextMod -1
                | NodeKind.NestedModule ->
                    let nameTok = n.Header >>> 16
                    let nm = tokText a nameTok
                    let nextMod = if modPath.Length = 0 then nm elif nm.Length > 0 then modPath + "." + nm else modPath
                    for j = 0 to n.Right - 1 do
                        walk a.Extra.[n.Left + j] nextMod -1
                | NodeKind.Open ->
                    match readLongIdent a n.Left with
                    | Some opened -> fileOpens.[fi].Add(opened)
                    | None -> ()
                | NodeKind.AttributesDecl ->
                    // AttributesDecl wraps (attrs, decl)
                    if n.Right >= 0 && n.Right < a.NodeCount then
                        walk n.Right modPath n.Left
                | NodeKind.LetDecl ->
                    for j = 0 to n.Right - 1 do
                        walk a.Extra.[n.Left + j] modPath pendingAttrs
                | NodeKind.Binding ->
                    if n.Right >= 2 then
                        let headPat = a.Extra.[n.Left]
                        let rhs = a.Extra.[n.Left + 1]
                        let retTy = if n.Right >= 3 then a.Extra.[n.Left + 2] else -1
                        let bAttrs = if n.Right >= 4 && a.Extra.[n.Left + 3] >= 0 then a.Extra.[n.Left + 3] else pendingAttrs
                        let flags = byte ((n.Header >>> 8) &&& 0xFF)
                        let isMut = (flags &&& 2uy) <> 0uy
                        match extractBindingName a headPat with
                        | Some shortName ->
                            let qualName = if modPath.Length = 0 then shortName else modPath + "." + shortName
                            let extAttr =
                                match tryExtractFidelityExtern a bAttrs with
                                | Some x -> Some x
                                | None -> tryExtractFidelityExtern a headPat
                            let hasQuote =
                                let mutable cur = rhs
                                let mutable guard = 0
                                while cur >= 0 && cur < a.NodeCount && guard < 8 &&
                                      (let ck = byte (a.Nodes.[cur].Header &&& 0xFF) in ck = NodeKind.ExprParen || ck = NodeKind.ExprTyped) do
                                    cur <- a.Nodes.[cur].Left
                                    guard <- guard + 1
                                cur >= 0 && cur < a.NodeCount && byte (a.Nodes.[cur].Header &&& 0xFF) = NodeKind.ExprQuote
                            let info = {
                                FileIndex = fi
                                FilePath = fPath
                                LocalId = nid
                                GlobalId = baseId + nid
                                ModulePath = modPath
                                ShortName = shortName
                                QualifiedName = qualName
                                IsMutable = isMut
                                RhsLocalId = rhs
                                RetTypeLocalId = retTy
                                RetTypeShortName = extractTypeShortName a retTy
                                AttrsLocalId = bAttrs
                                ExternAttr = extAttr
                                HasQuoteRhs = hasQuote
                            }
                            bindings.Add(info)
                            byGlobal.[info.GlobalId] <- info
                            byQual.[qualName] <- info
                            addShort shortName info
                        | None -> ()
                | NodeKind.TypesDecl ->
                    for j = 0 to n.Right - 1 do
                        walk a.Extra.[n.Left + j] modPath -1
                | NodeKind.TypeDefn ->
                    if n.Right >= 2 then
                        let nameOpt = readLongIdentTail a a.Extra.[n.Left]
                        let reprId = a.Extra.[n.Left + 1]
                        if reprId >= 0 && reprId < a.NodeCount && byte (a.Nodes.[reprId].Header &&& 0xFF) = NodeKind.ReprRecord then
                            let rn = a.Nodes.[reprId]
                            let fNames = ResizeArray<string>()
                            for j = 0 to rn.Right - 1 do
                                let fldId = a.Extra.[rn.Left + j]
                                if fldId >= 0 && fldId < a.NodeCount && byte (a.Nodes.[fldId].Header &&& 0xFF) = NodeKind.RecordField then
                                    let fn = a.Nodes.[fldId]
                                    let nm = tokText a fn.Token
                                    if nm.Length > 0 then fNames.Add(nm)
                            match nameOpt with
                            | Some nm ->
                                let qn = if modPath.Length = 0 then nm else modPath + "." + nm
                                let rti = { FileIndex = fi; Name = nm; QualifiedName = qn; FieldNames = Seq.toList fNames }
                                recordTypes.[nm] <- rti
                                recordTypes.[qn] <- rti
                            | None -> ()
                | _ -> ()
        if a.Root >= 0 && a.Root < a.NodeCount then
            walk a.Root "" -1

    let byShortDict = Dictionary<string, BindingInfo list>(StringComparer.Ordinal)
    for kv in byShort do
        byShortDict.[kv.Key] <- Seq.toList kv.Value

    {
        Project = project
        SourceTexts = sourceTexts
        Bindings = Seq.toList bindings
        BindingsByGlobal = byGlobal
        BindingsByQualified = byQual
        BindingsByShort = byShortDict
        RecordTypes = recordTypes
        FileOpens = fileOpens |> Array.map Seq.toList
    }

let checkProjectWithVolatile (fidprojPath: string) (overrides: Map<string, string>) : Result<CheckedProject, string> =
    match resolveProjectInputs fidprojPath with
    | Error e -> Error e
    | Ok resolved ->
        let normalizedOverrides =
            overrides
            |> Map.toList
            |> List.map (fun (k, v) -> Path.GetFullPath k, v)
            |> Map.ofList
        let mutable texts = Map.empty<string, string>
        let units =
            resolved.SourceUnits
            |> Array.map (fun u ->
                let full = Path.GetFullPath u.FileName
                match Map.tryFind full normalizedOverrides with
                | Some text ->
                    texts <- Map.add full text texts
                    SourceUnit(full, Encoding.UTF8.GetBytes text, u.IsSignature, u.Ownership)
                | None ->
                    texts <- Map.add full (Encoding.UTF8.GetString u.Bytes) texts
                    SourceUnit(full, u.Bytes, u.IsSignature, u.Ownership))
        let checkedProj = checkResolvedInputs { resolved with SourceUnits = units }
        Ok (buildCheckedProject checkedProj texts)

let checkProject (fidprojPath: string) : Result<CheckedProject, string> =
    checkProjectWithVolatile fidprojPath Map.empty

let checkSingleSource (filePath: string) (source: string) : CheckedProject =
    let full = Path.GetFullPath filePath
    let check = parseAndCheckString source full
    let manifest : FidprojManifest = {
        ProjectPath = full
        ProjectDirectory = match Path.GetDirectoryName full with null -> "." | d -> d
        Name = Path.GetFileNameWithoutExtension full
        Version = "0.1.0"
        Target = TargetSubstrate.Cpu
        OutputName = Path.GetFileNameWithoutExtension full
        OutputKind = "library"
        SourceFiles = [ full ]
        DependencyPaths = []
        PlatformPath = None
        AlloyPath = None
        RegisterBits = 64
        PointerBits = 64
        TargetTriple = None
        PlatformOS = None
        RuntimeModel = None
        MemoryModel = None
        LinkedLibraries = []
        LinkedArchives = Map.empty
        LinkerScript = None
        ExtraSections = Map.empty
    }
    let proj : ProjectCheckResult = {
        Manifest = manifest
        Platform = PlatformProfile.Default64
        ManifestPaths = []
        SourcePaths = [ full ]
        LinkedLibraries = []
        LinkedArchives = Map.empty
        Check = check
    }
    buildCheckedProject proj (Map.ofList [ full, source ])

let hasErrors (cp: CheckedProject) : bool =
    cp.Project.Check.HasErrors

let getErrorMessages (cp: CheckedProject) : string list =
    let chk = cp.Project.Check
    [ for i = 0 to chk.DiagCount - 1 do
          if chk.Diagnostics.[i].Severity = CompilerSeverity.Error then
              yield chk.FormatDiag(i) ]

let private tryResolveBinding (cp: CheckedProject) (ref: NodeRef) : BindingInfo option =
    let rev = cp.Project.Check.Revision
    let a = cp.Project.Check.FileArenas.[ref.FileIndex]
    let gId = rev.FileNodeBases.[ref.FileIndex] + ref.LocalId
    let refTarget = if gId >= 0 && gId < rev.RefTarget.Length then rev.RefTarget.[gId] else -1
    match (if refTarget >= 0 then (match cp.BindingsByGlobal.TryGetValue(refTarget) with true, b -> Some b | _ -> None) else None) with
    | Some b -> Some b
    | None ->
        // Fallback: resolve by identifier / long-ident / dot-get name across open modules
        let rec readDotted (nid: int) : string option =
            if nid < 0 || nid >= a.NodeCount then None
            else
                let n = a.Nodes.[nid]
                match byte (n.Header &&& 0xFF) with
                | NodeKind.ExprIdent ->
                    let s = tokText a n.Token
                    if s.Length > 0 then Some s else None
                | NodeKind.ExprLongIdent -> readLongIdent a nid
                | NodeKind.ExprDotGet ->
                    match readDotted n.Left, readDotted n.Right with
                    | Some l, Some r -> Some (l + "." + r)
                    | _ -> None
                | NodeKind.ExprParen -> readDotted n.Left
                | _ -> None
        match readDotted ref.LocalId with
        | None -> None
        | Some rawName ->
            match cp.BindingsByQualified.TryGetValue(rawName) with
            | true, b -> Some b
            | false, _ ->
                // Try with each opened module prefix in the current file
                let opens = cp.FileOpens.[ref.FileIndex]
                let openedMatch =
                    opens
                    |> List.tryPick (fun op ->
                        match cp.BindingsByQualified.TryGetValue(op + "." + rawName) with
                        | true, b -> Some b
                        | false, _ -> None)
                match openedMatch with
                | Some b -> Some b
                | None ->
                    // Try suffix match for qualified names like `Framing.Delimited` or `Console.READLINE_CAPACITY`
                    if rawName.Contains('.') then
                        let suffix = "." + rawName
                        cp.Bindings
                        |> List.tryFind (fun b -> b.QualifiedName.EndsWith(suffix, StringComparison.Ordinal))
                    else
                        match cp.BindingsByShort.TryGetValue(rawName) with
                        | true, [ single ] -> Some single
                        | true, many ->
                            many
                            |> List.tryFind (fun b -> b.FileIndex = ref.FileIndex)
                            |> Option.orElse (List.tryLast many)
                        | _ -> None

/// Dereference parens, type annotations, quotes, and immutable identifier references down to the concrete value node.
let resolveValue (cp: CheckedProject) (startRef: NodeRef) : (NodeRef * bool) option =
    let rec go (cur: NodeRef) (sawQuote: bool) (depth: int) =
        if depth > 32 || cur.FileIndex < 0 || cur.FileIndex >= cp.Project.Check.FileArenas.Length then None
        else
            let a = cp.Project.Check.FileArenas.[cur.FileIndex]
            if cur.LocalId < 0 || cur.LocalId >= a.NodeCount then None
            else
                let n = a.Nodes.[cur.LocalId]
                match byte (n.Header &&& 0xFF) with
                | NodeKind.ExprParen | NodeKind.ExprTyped ->
                    go (NodeRef(cur.FileIndex, n.Left)) sawQuote (depth + 1)
                | NodeKind.ExprQuote ->
                    go (NodeRef(cur.FileIndex, n.Left)) true (depth + 1)
                | NodeKind.ExprIdent | NodeKind.ExprLongIdent | NodeKind.ExprDotGet ->
                    match tryResolveBinding cp cur with
                    | Some b when not b.IsMutable ->
                        go (NodeRef(b.FileIndex, b.RhsLocalId)) (sawQuote || b.HasQuoteRhs) (depth + 1)
                    | _ ->
                        // Unresolved identifier — could be a DU constructor (`None`, `CDecl`, `CallerOwns`, `Value`, ...)
                        Some (cur, sawQuote)
                | _ -> Some (cur, sawQuote)
    go startRef false 0

let rec tryReadString (cp: CheckedProject) (ref: NodeRef) : string option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprConst -> unescapeStringLiteral (tokText a n.Token)
        | NodeKind.ExprInfix when tokText a n.Token = "+" ->
            match tryReadString cp (NodeRef(vRef.FileIndex, n.Left)), tryReadString cp (NodeRef(vRef.FileIndex, n.Right)) with
            | Some l, Some r -> Some (l + r)
            | _ -> None
        | _ -> None

let rec tryReadInt64 (cp: CheckedProject) (ref: NodeRef) : int64 option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprConst -> parseIntLiteral (tokText a n.Token)
        | NodeKind.ExprPrefix when tokText a n.Token = "-" ->
            tryReadInt64 cp (NodeRef(vRef.FileIndex, n.Left)) |> Option.map (~-)
        | NodeKind.ExprApp ->
            let fnN = a.Nodes.[n.Left]
            let fnTok = tokText a fnN.Token
            if byte (fnN.Header &&& 0xFF) = NodeKind.ExprIdent && (fnTok = "-" || fnTok = "~-") then
                tryReadInt64 cp (NodeRef(vRef.FileIndex, n.Right)) |> Option.map (~-)
            else None
        | NodeKind.ExprInfix ->
            let op = tokText a n.Token
            match tryReadInt64 cp (NodeRef(vRef.FileIndex, n.Left)), tryReadInt64 cp (NodeRef(vRef.FileIndex, n.Right)) with
            | Some l, Some r ->
                match op with
                | "+" -> Some (l + r)
                | "-" -> Some (l - r)
                | "*" -> Some (l * r)
                | "/" when r <> 0L -> Some (l / r)
                | _ -> None
            | _ -> None
        | _ -> None

let tryReadBool (cp: CheckedProject) (ref: NodeRef) : bool option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprBool | NodeKind.ExprConst ->
            let tk = a.Tokens.[n.Token].Kind
            if tk = TokKind.KwTrue then Some true
            elif tk = TokKind.KwFalse then Some false
            else None
        | _ -> None

let rec tryReadRecordFields (cp: CheckedProject) (ref: NodeRef) : Map<string, NodeRef> option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        if byte (n.Header &&& 0xFF) <> NodeKind.ExprRecord then None
        else
            let hasCopy = (byte ((n.Header >>> 8) &&& 0xFF) &&& 1uy) <> 0uy
            let mutable fields =
                if hasCopy && n.Right >= 1 then
                    tryReadRecordFields cp (NodeRef(vRef.FileIndex, a.Extra.[n.Left]))
                    |> Option.defaultValue Map.empty
                else Map.empty
            let startIdx = if hasCopy then 1 else 0
            for j = startIdx to n.Right - 1 do
                let fldId = a.Extra.[n.Left + j]
                if fldId >= 0 && fldId < a.NodeCount && byte (a.Nodes.[fldId].Header &&& 0xFF) = NodeKind.ExprRecordField then
                    let fn = a.Nodes.[fldId]
                    match readLongIdentTail a fn.Left with
                    | Some fName -> fields <- Map.add fName (NodeRef(vRef.FileIndex, fn.Right)) fields
                    | None -> ()
            Some fields

let rec tryReadElements (cp: CheckedProject) (ref: NodeRef) : NodeRef list option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprArray | NodeKind.ExprList ->
            Some [ for j in 0 .. n.Right - 1 -> NodeRef(vRef.FileIndex, a.Extra.[n.Left + j]) ]
        | _ -> None

let tryReadOption (cp: CheckedProject) (ref: NodeRef) : NodeRef option option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprIdent when tokText a n.Token = "None" -> Some None
        | NodeKind.ExprLongIdent when readLongIdentTail a vRef.LocalId = Some "None" -> Some None
        | NodeKind.ExprApp ->
            let fnName = readLongIdentTail a n.Left
            if fnName = Some "Some" then Some (Some (NodeRef(vRef.FileIndex, n.Right)))
            else None
        | _ -> None

let tryReadUnionCaseName (cp: CheckedProject) (ref: NodeRef) : string option =
    match resolveValue cp ref with
    | None -> None
    | Some (vRef, _) ->
        let a = cp.Project.Check.FileArenas.[vRef.FileIndex]
        let n = a.Nodes.[vRef.LocalId]
        match byte (n.Header &&& 0xFF) with
        | NodeKind.ExprIdent ->
            let s = tokText a n.Token
            if s.Length > 0 then Some s else None
        | NodeKind.ExprLongIdent -> readLongIdentTail a vRef.LocalId
        | NodeKind.ExprDotGet -> readLongIdentTail a n.Right
        | NodeKind.ExprApp ->
            let rec headOf id depth =
                if id < 0 || id >= a.NodeCount || depth > 8 then None
                else
                    let hn = a.Nodes.[id]
                    match byte (hn.Header &&& 0xFF) with
                    | NodeKind.ExprApp -> headOf hn.Left (depth + 1)
                    | NodeKind.ExprParen -> headOf hn.Left (depth + 1)
                    | NodeKind.ExprDotGet -> readLongIdentTail a hn.Right
                    | _ -> readLongIdentTail a id
            headOf n.Left 0
        | _ -> None

/// Source span (1-based line, 0-based start/end columns) for an integer literal token.
type SourceSpan = {
    File: string
    Line: int
    StartCol: int
    EndCol: int
}

let tryLiteralSpan (cp: CheckedProject) (ref: NodeRef) : SourceSpan option =
    let a = cp.Project.Check.FileArenas.[ref.FileIndex]
    if ref.LocalId < 0 || ref.LocalId >= a.NodeCount then None
    else
        let n = a.Nodes.[ref.LocalId]
        if n.Token >= 0 && n.Token < a.TokenCount then
            let tok = a.Tokens.[n.Token]
            let struct (ln, col) = a.LineCol(tok.Start)
            Some {
                File = Path.GetFullPath cp.Project.Check.FileNames.[ref.FileIndex]
                Line = ln
                StartCol = col
                EndCol = col + tok.Length
            }
        else None

/// Find all records in the project whose `ExprRecord` fields match a predicate (e.g. matching a type's field set).
let findAllRecordNodes (cp: CheckedProject) : (NodeRef * Map<string, NodeRef>) list =
    let results = ResizeArray<NodeRef * Map<string, NodeRef>>()
    for fi = 0 to cp.Project.Check.FileArenas.Length - 1 do
        let a = cp.Project.Check.FileArenas.[fi]
        for nid = 0 to a.NodeCount - 1 do
            if byte (a.Nodes.[nid].Header &&& 0xFF) = NodeKind.ExprRecord then
                let nr = NodeRef(fi, nid)
                match tryReadRecordFields cp nr with
                | Some fields -> results.Add(nr, fields)
                | None -> ()
    Seq.toList results

type StructLayoutRow = {
    Name: string
    Size: int option
    Alignment: int option
    FieldCount: int
    RecordType: RecordTypeInfo option
}

/// Extract all `StructDescriptor` records from bindings or inline expressions in `cp`.
let readStructLayouts (cp: CheckedProject) : StructLayoutRow list =
    let seen = HashSet<string>(StringComparer.Ordinal)
    let results = ResizeArray<StructLayoutRow>()
    let tryAdd (fields: Map<string, NodeRef>) =
        if fields.ContainsKey "Name" && fields.ContainsKey "Layout" && fields.ContainsKey "MayAlias" then
            match tryReadString cp fields.["Name"], tryReadRecordFields cp fields.["Layout"] with
            | Some nm, Some layoutFields when seen.Add(nm) ->
                let sz = Map.tryFind "Size" layoutFields |> Option.bind (tryReadInt64 cp) |> Option.map int
                let al = Map.tryFind "Alignment" layoutFields |> Option.bind (tryReadInt64 cp) |> Option.map int
                let fc = Map.tryFind "Fields" layoutFields |> Option.bind (tryReadElements cp) |> Option.map List.length |> Option.defaultValue 0
                let recTy = match cp.RecordTypes.TryGetValue(nm) with true, r -> Some r | _ -> None
                results.Add({ Name = nm; Size = sz; Alignment = al; FieldCount = fc; RecordType = recTy })
            | _ -> ()
    // Prefer top-level `Descriptor` / `StructDescriptor` bindings first
    for b in cp.Bindings do
        if b.RetTypeShortName = Some "StructDescriptor" || b.ShortName = "Descriptor" then
            match tryReadRecordFields cp (NodeRef(b.FileIndex, b.RhsLocalId)) with
            | Some fields -> tryAdd fields
            | None -> ()
    for (_, fields) in findAllRecordNodes cp do
        tryAdd fields
    Seq.toList results
