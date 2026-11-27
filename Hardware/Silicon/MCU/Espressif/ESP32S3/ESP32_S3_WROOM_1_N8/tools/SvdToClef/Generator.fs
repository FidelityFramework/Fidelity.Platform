module Fidelity.Platform.Tools.SvdToClef.Generator

open System
open System.Globalization
open System.Xml.Linq
open BAREWire.Platform
open Fidelity.Platform.Contracts

type PeripheralSelection = {
    Peripheral: string
    RegionName: string
    Registers: string list
}

type SvdRegister = {
    Name: string
    Offset: int
    Access: Access
}

type SvdPeripheral = {
    Name: string
    BaseAddress: int64
    Registers: Map<string, SvdRegister>
}

type EmittedPeripheral = {
    PeripheralName: string
    RegionName: string
    BaseAddress: int64
    Region: DeviceRegion
    Registers: DeviceRegister list
}

type SvdError =
    | InvalidXml of string
    | MissingElement of context: string * element: string
    | InvalidInteger of context: string * raw: string
    | UnsupportedRegisterSize of peripheral: string * register: string * bits: int
    | CyclicDerivedFrom of peripheral: string * chain: string list
    | MissingDerivedFrom of peripheral: string * target: string
    | UnsupportedAccess of peripheral: string * register: string * raw: string
    | MissingSelections of string list

let formatError = function
    | InvalidXml msg -> sprintf "Invalid SVD XML: %s" msg
    | MissingElement (ctx, el) -> sprintf "%s: missing required XML element <%s>" ctx el
    | InvalidInteger (ctx, raw) -> sprintf "%s: invalid integer '%s'" ctx raw
    | UnsupportedRegisterSize (p, r, bits) -> sprintf "%s.%s: unexpected %d-bit register (expected 32)" p r bits
    | CyclicDerivedFrom (p, chain) -> sprintf "%s: cyclic derivedFrom chain (%s)" p (String.concat " -> " chain)
    | MissingDerivedFrom (p, target) -> sprintf "%s: derivedFrom target '%s' not found in SVD" p target
    | UnsupportedAccess (p, r, raw) -> sprintf "%s.%s: unsupported SVD access value '%s'" p r raw
    | MissingSelections items -> "NOT FOUND IN SVD: " + String.concat ", " items

let defaultSourceMetadata =
    "espressif/svd@main svd/esp32s3.svd; ESP32-S3 TRM v1.8; ESP32-S3 Datasheet v2.2"

let defaultGeneratorLabel = "tools/SvdToClef"

[<Literal>]
let private MaxDimCount = 65536

/// Peripheral -> region name, and the registers this ESP32-S3 bring-up view permits.
/// "NAME[i]" selects one element of an SVD <dim> array (NAME%s with dimIncrement).
let esp32S3Selection: PeripheralSelection list = [
    { Peripheral = "RTC_CNTL"
      RegionName = "rtcCntl"
      Registers = [ "WDTCONFIG0"; "WDTWPROTECT"; "SWD_CONF"; "SWD_WPROTECT"; "CLK_CONF" ] }
    { Peripheral = "TIMG0"
      RegionName = "timg0"
      Registers = [ "WDTCONFIG0"; "WDTWPROTECT" ] }
    { Peripheral = "TIMG1"
      RegionName = "timg1"
      Registers = [ "WDTCONFIG0"; "WDTWPROTECT" ] }
    { Peripheral = "SYSTEM"
      RegionName = "system"
      Registers = [ "PERIP_CLK_EN0"; "PERIP_CLK_EN1"; "PERIP_RST_EN0"; "PERIP_RST_EN1"; "SYSCLK_CONF"; "CPU_PER_CONF" ] }
    { Peripheral = "IO_MUX"
      RegionName = "ioMux"
      Registers = [
          "PIN_CTRL"
          "GPIO[4]"; "GPIO[5]"; "GPIO[6]"; "GPIO[7]"; "GPIO[9]"; "GPIO[10]"
          "GPIO[11]"; "GPIO[12]"; "GPIO[1]"; "GPIO[2]"; "GPIO[43]"; "GPIO[44]"
      ] }
    { Peripheral = "GPIO"
      RegionName = "gpio"
      Registers = [
          "OUT"; "OUT_W1TS"; "OUT_W1TC"; "OUT1"; "OUT1_W1TS"; "OUT1_W1TC"
          "ENABLE"; "ENABLE_W1TS"; "ENABLE_W1TC"
          "ENABLE1"; "ENABLE1_W1TS"; "ENABLE1_W1TC"
          "IN"; "IN1"; "STRAP"
          "FUNC[4]_OUT_SEL_CFG"; "FUNC[5]_OUT_SEL_CFG"
      ] }
    { Peripheral = "SPI2"
      RegionName = "spi2"
      Registers = [
          "CMD"; "CTRL"; "CLOCK"; "USER"; "USER1"; "USER2"; "MS_DLEN"; "MISC"
          "DMA_CONF"; "SLAVE"; "CLK_GATE"
          "W0"; "W1"; "W2"; "W3"; "W4"; "W5"; "W6"; "W7"
          "W8"; "W9"; "W10"; "W11"; "W12"; "W13"; "W14"; "W15"
      ] }
    { Peripheral = "LEDC"
      RegionName = "ledc"
      Registers = [ "CONF"; "TIMER[0]_CONF"; "CH[0]_CONF0"; "CH[0]_CONF1" ] }
    { Peripheral = "RMT"
      RegionName = "rmt"
      Registers = [
          "SYS_CONF"; "REF_CNT_RST"; "TX_SIM"; "INT_ENA"; "INT_RAW"; "INT_CLR"
          "CH[0]DATA"; "CH[0]_TX_CONF0"; "CH[0]_TX_STATUS"; "CH[0]_TX_LIM"; "CH[0]CARRIER_DUTY"
      ] }
    { Peripheral = "SYSTIMER"
      RegionName = "systimer"
      Registers = [
          "CONF"; "UNIT0_OP"; "UNIT0_LOAD_HI"; "UNIT0_LOAD_LO"; "UNIT0_LOAD"
          "UNIT0_VALUE_HI"; "UNIT0_VALUE_LO"
          "TARGET0_HI"; "TARGET0_LO"; "TARGET0_CONF"; "COMP0_LOAD"
          "INT_ENA"; "INT_RAW"; "INT_CLR"; "INT_ST"
      ] }
    { Peripheral = "USB_DEVICE"
      RegionName = "usbSerialJtag"
      Registers = [ "EP1"; "EP1_CONF"; "CONF0"; "INT_RAW"; "INT_ST"; "INT_ENA"; "INT_CLR"; "JFIFO_ST" ] }
    { Peripheral = "INTERRUPT_CORE0"
      RegionName = "interruptCore0"
      Registers = [
          "SPI2_DMA_INT_MAP"; "LEDC_INT_MAP"; "RMT_INTR_MAP"
          "SYSTIMER_TARGET0_INT_MAP"; "USB_DEVICE_INT_MAP"; "GPIO_INTERRUPT_PRO_MAP"
      ] }
]

/// Parse a non-negative hexadecimal SVD integer (matching retired svd_to_clef.py int(s, 16)
/// semantics: accepts optional 0x/0X prefix, rejects negative values and overflow).
let parseSvdHex64 (context: string) (raw: string) : Result<int64, SvdError> =
    let s = if isNull raw then "" else raw.Trim()
    if String.IsNullOrEmpty s || s.StartsWith("-", StringComparison.Ordinal) || s.StartsWith("+", StringComparison.Ordinal) then
        Error (InvalidInteger (context, s))
    else
        let digits =
            if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then s.Substring(2)
            else s
        if String.IsNullOrEmpty digits then
            Error (InvalidInteger (context, s))
        else
            match UInt64.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) with
            | true, v when v <= uint64 Int64.MaxValue -> Ok (int64 v)
            | _ -> Error (InvalidInteger (context, s))

let parseSvdHexInt (context: string) (raw: string) : Result<int, SvdError> =
    parseSvdHex64 context raw
    |> Result.bind (fun v ->
        if v < 0L || v > int64 Int32.MaxValue then
            Error (InvalidInteger (context, raw))
        else
            Ok (int v))

/// Parse a non-negative SVD dimension count (decimal or 0x-prefixed hex, bounded).
let parseSvdDim (context: string) (raw: string) : Result<int, SvdError> =
    let s = if isNull raw then "" else raw.Trim()
    if String.IsNullOrEmpty s || s.StartsWith("-", StringComparison.Ordinal) || s.StartsWith("+", StringComparison.Ordinal) then
        Error (InvalidInteger (context, s))
    else
        let parsed =
            if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
                UInt64.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            else
                UInt64.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture)
        match parsed with
        | true, v when v > 0UL && v <= uint64 MaxDimCount -> Ok (int v)
        | _ -> Error (InvalidInteger (context, s))

/// Map SVD <access> onto BAREWire.Platform.Access matching retired svd_to_clef.py
/// ("read-only" -> "r", "write-only" -> "w", unset/read-write/read-writeOnce/writeOnce -> "rw"),
/// while failing closed on unrecognized strings.
let mapAccess (peripheral: string) (register: string) (rawOpt: string option) : Result<Access, SvdError> =
    match rawOpt |> Option.map (fun s -> s.Trim()) with
    | None
    | Some ""
    | Some "read-write"
    | Some "read-writeOnce"
    | Some "writeOnce" -> Ok Access.ReadWrite
    | Some "read-only" -> Ok Access.ReadOnly
    | Some "write-only" -> Ok Access.WriteOnly
    | Some other -> Error (UnsupportedAccess (peripheral, register, other))

let clefName (regionName: string) (register: string) : string =
    let tail = register.Replace("[", "").Replace("]", "").Replace("%s", "")
    let parts =
        tail.Split('_', StringSplitOptions.RemoveEmptyEntries)
        |> Array.mapi (fun i part ->
            let lower = part.ToLowerInvariant()
            if i = 0 then lower
            else string (Char.ToUpperInvariant lower.[0]) + lower.Substring(1))
    let camel = String.Concat(parts)
    if String.IsNullOrEmpty camel then regionName
    else regionName + string (Char.ToUpperInvariant camel.[0]) + camel.Substring(1)

let private elemText (parent: XElement) (name: string) : string option =
    match parent.Element(XName.Get name) with
    | null -> None
    | el -> Some el.Value

let private requireElemText (context: string) (parent: XElement) (name: string) : Result<string, SvdError> =
    match elemText parent name with
    | Some text when not (String.IsNullOrWhiteSpace text) -> Ok (text.Trim())
    | _ -> Error (MissingElement (context, name))

let private bindList (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
    let rec loop acc remaining =
        match remaining with
        | [] -> Ok (List.rev acc)
        | x :: rest ->
            match f x with
            | Error e -> Error e
            | Ok y -> loop (y :: acc) rest
    loop [] xs

let loadSvd (xmlText: string) : Result<Map<string, SvdPeripheral>, SvdError> =
    let docResult =
        try Ok (XDocument.Parse(xmlText))
        with ex -> Error (InvalidXml ex.Message)

    docResult
    |> Result.bind (fun doc ->
        let rawElements =
            doc.Descendants(XName.Get "peripheral")
            |> Seq.toList

        rawElements
        |> bindList (fun pEl ->
            requireElemText "peripheral" pEl "name"
            |> Result.map (fun name -> name, pEl))
        |> Result.bind (fun named ->
            let rawByName = Map.ofList named

            let rec resolveRegisters (seen: string list) (pName: string) (pEl: XElement) : Result<Map<string, SvdRegister>, SvdError> =
                let derivedAttr =
                    match pEl.Attribute(XName.Get "derivedFrom") with
                    | null -> None
                    | a when String.IsNullOrWhiteSpace a.Value -> None
                    | a -> Some (a.Value.Trim())

                let baseRegsResult =
                    match derivedAttr with
                    | None -> Ok Map.empty
                    | Some target ->
                        if List.contains target (pName :: seen) then
                            Error (CyclicDerivedFrom (pName, List.rev (target :: pName :: seen)))
                        else
                            match Map.tryFind target rawByName with
                            | None -> Error (MissingDerivedFrom (pName, target))
                            | Some targetEl -> resolveRegisters (pName :: seen) target targetEl

                baseRegsResult
                |> Result.bind (fun inherited ->
                    let regElements = pEl.Descendants(XName.Get "register") |> Seq.toList
                    let rec foldRegs (acc: Map<string, SvdRegister>) (remaining: XElement list) =
                        match remaining with
                        | [] -> Ok acc
                        | regEl :: rest ->
                            let regResult =
                                requireElemText pName regEl "name"
                                |> Result.bind (fun rName ->
                                    let ctx = pName + "." + rName
                                    requireElemText ctx regEl "addressOffset"
                                    |> Result.bind (parseSvdHexInt (ctx + ".addressOffset"))
                                    |> Result.bind (fun offset ->
                                        let sizeRaw = elemText regEl "size" |> Option.defaultValue "0x20"
                                        parseSvdHexInt (ctx + ".size") sizeRaw
                                        |> Result.bind (fun bits ->
                                            if bits <> 32 then
                                                Error (UnsupportedRegisterSize (pName, rName, bits))
                                            else
                                                mapAccess pName rName (elemText regEl "access")
                                                |> Result.bind (fun access ->
                                                    match elemText regEl "dim" with
                                                    | Some dimRaw when not (String.IsNullOrWhiteSpace dimRaw) ->
                                                        parseSvdDim (ctx + ".dim") dimRaw
                                                        |> Result.bind (fun dim ->
                                                            requireElemText ctx regEl "dimIncrement"
                                                            |> Result.bind (parseSvdHexInt (ctx + ".dimIncrement"))
                                                            |> Result.bind (fun step ->
                                                                let maxOff = int64 offset + int64 (dim - 1) * int64 step
                                                                if maxOff > int64 Int32.MaxValue then
                                                                    Error (InvalidInteger (ctx + ".dimIncrement", sprintf "%d + (%d-1)*%d" offset dim step))
                                                                else
                                                                    let stem = rName.Replace("%s", "")
                                                                    Ok [ for i in 0 .. dim - 1 do
                                                                             let off = offset + i * step
                                                                             let stemKey = sprintf "%s[%d]" stem i
                                                                             yield stemKey, { Name = stemKey; Offset = off; Access = access }
                                                                             if rName.Contains("%s") then
                                                                                 let indexedKey = rName.Replace("%s", sprintf "[%d]" i)
                                                                                 yield indexedKey, { Name = indexedKey; Offset = off; Access = access } ]))
                                                    | _ ->
                                                        Ok [ rName, { Name = rName; Offset = offset; Access = access } ]))))
                            match regResult with
                            | Error e -> Error e
                            | Ok entries ->
                                let updated = entries |> List.fold (fun m (k, v) -> Map.add k v m) acc
                                foldRegs updated rest
                    foldRegs inherited regElements)

            named
            |> bindList (fun (pName, pEl) ->
                requireElemText pName pEl "baseAddress"
                |> Result.bind (parseSvdHex64 (pName + ".baseAddress"))
                |> Result.bind (fun baseAddr ->
                    resolveRegisters [] pName pEl
                    |> Result.map (fun regs ->
                        pName, { Name = pName; BaseAddress = baseAddr; Registers = regs })))
            |> Result.map Map.ofList))

let projectRegisters
    (sourceMetadata: string)
    (selection: PeripheralSelection list)
    (peripherals: Map<string, SvdPeripheral>)
    : Result<EmittedPeripheral list, SvdError> =
    let missing = ResizeArray<string>()
    let emitted = ResizeArray<EmittedPeripheral>()

    for sel in selection do
        match Map.tryFind sel.Peripheral peripherals with
        | None -> missing.Add(sel.Peripheral)
        | Some svdPeripheral ->
            // Reference placeholder MemorySpace carrying the SVD-parsed base address;
            // emitted Clef binds directly to Description.<region> declared in Description.clef.
            let space: MemorySpace = {
                Name = sel.RegionName
                Kind = MemoryKind.Peripheral
                Base = Some svdPeripheral.BaseAddress
                Capacity = 0L
                Alignment = 0
                Granularity = 0
                Growth = Growth.Fixed
                Access = Access.ReadWrite
                Notes = sel.Peripheral
                MapKind = ""
                Since = ""
                Until = ""
            }
            let region: DeviceRegion = {
                Space = space
                AddressSpace = "cpu-physical"
                Source = sourceMetadata
            }
            let regs = ResizeArray<DeviceRegister>()
            for regKey in sel.Registers do
                match Map.tryFind regKey svdPeripheral.Registers with
                | None -> missing.Add(sprintf "%s.%s" sel.Peripheral regKey)
                | Some svdReg ->
                    let regName = clefName sel.RegionName regKey
                    regs.Add {
                        Name = regName
                        Region = region
                        Offset = svdReg.Offset
                        TransactionBits = 32
                        Access = svdReg.Access
                        ByteOrder = "little"
                        Ordering = "volatile"
                    }
            emitted.Add {
                PeripheralName = sel.Peripheral
                RegionName = sel.RegionName
                BaseAddress = svdPeripheral.BaseAddress
                Region = region
                Registers = List.ofSeq regs
            }

    if missing.Count > 0 then
        Error (MissingSelections (List.ofSeq missing))
    else
        Ok (List.ofSeq emitted)

let renderClefModule
    (generatorLabel: string)
    (sourceMetadata: string)
    (emitted: EmittedPeripheral list)
    : string =
    let lines = ResizeArray<string>()
    lines.Add("module Fidelity.Platform.Hardware.Silicon.MCU.Espressif.ESP32S3.ESP32_S3_WROOM_1_N8.Registers")
    lines.Add("")
    lines.Add("open Fidelity.Platform.Contracts")
    lines.Add("")
    lines.Add(sprintf "// GENERATED by %s from docs/svd/esp32s3.svd. Do not edit by hand;" generatorLabel)
    lines.Add("// change the SELECTION list in the generator and regenerate.")
    lines.Add("//")
    lines.Add("// Every ESP32-S3 peripheral register is 32 bits and word-addressed, so every")
    lines.Add("// transaction below is 32-bit. Inventory permits a transaction; it does not grant")
    lines.Add("// access -- the workload's DeviceAccessPlan does that. The SVD leaves register-level")
    lines.Add("// access unset for nearly every register, so \"rw\" here is a transcription default")
    lines.Add("// and not a checked hardware permission.")
    lines.Add("")
    lines.Add(sprintf "let source = \"%s\"" sourceMetadata)
    lines.Add("")

    for item in emitted do
        let dashCount = max 1 (44 - item.PeripheralName.Length)
        lines.Add(sprintf "// --- %s @ 0x%08X %s" item.PeripheralName item.BaseAddress (String('-', dashCount)))
        lines.Add(
            sprintf "let %sRegion: DeviceRegion = { Space = Description.%s; AddressSpace = \"%s\"; Source = source }"
                item.RegionName item.RegionName item.Region.AddressSpace)
        for reg in item.Registers do
            lines.Add(
                sprintf "let %s: DeviceRegister = { Name = \"%s\"; Region = %sRegion; Offset = 0x%X; TransactionBits = %d; Access = \"%s\"; ByteOrder = \"%s\"; Ordering = \"%s\" }"
                    reg.Name reg.Name item.RegionName reg.Offset reg.TransactionBits reg.Access reg.ByteOrder reg.Ordering)
        lines.Add("")

    (String.concat "\n" lines).TrimEnd() + "\n"

let generate
    (generatorLabel: string)
    (sourceMetadata: string)
    (selection: PeripheralSelection list)
    (xmlText: string)
    : Result<EmittedPeripheral list * string, SvdError> =
    loadSvd xmlText
    |> Result.bind (projectRegisters sourceMetadata selection)
    |> Result.map (fun emitted -> emitted, renderClefModule generatorLabel sourceMetadata emitted)
