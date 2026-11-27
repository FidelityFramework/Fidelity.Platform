module SvdToClefTests

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open Expecto
open BAREWire.Platform
open Fidelity.Platform.Tools.SvdToClef.Generator

let private repoRoot =
    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private checkedInRegistersPath =
    Path.Combine(repoRoot, "Hardware/Silicon/MCU/Espressif/ESP32S3/ESP32_S3_WROOM_1_N8/Registers.clef")

let private svdToolDll =
    Path.Combine(AppContext.BaseDirectory, "SvdToClef.dll")

let private esp32DescriptionPath =
    Path.Combine(repoRoot, "Hardware/Silicon/MCU/Espressif/ESP32S3/ESP32_S3_WROOM_1_N8/Description.clef")

/// Complete CMSIS-SVD test fixture covering all 12 ESP32-S3 peripherals and all 116
/// selected registers, exercising derivedFrom (TIMG1 -> TIMG0) and <dim>/<dimIncrement>/%s
/// arrays (IO_MUX GPIO%s, GPIO FUNC%s_OUT_SEL_CFG, LEDC TIMER%s_CONF / CH%s_CONF0 / CH%s_CONF1,
/// RMT CH%sDATA / CH%s_TX_CONF0 / CH%s_TX_STATUS / CH%s_TX_LIM / CH%sCARRIER_DUTY).
let private esp32S3FixtureXml (gpioOutOffsetHex: string) =
    sprintf """<?xml version="1.0" encoding="utf-8"?>
<device schemaVersion="1.1">
  <peripherals>
    <peripheral>
      <name>RTC_CNTL</name>
      <baseAddress>0x60008000</baseAddress>
      <registers>
        <register><name>WDTCONFIG0</name><addressOffset>0x98</addressOffset><size>0x20</size></register>
        <register><name>WDTWPROTECT</name><addressOffset>0xB0</addressOffset><size>0x20</size></register>
        <register><name>SWD_CONF</name><addressOffset>0xB4</addressOffset><size>0x20</size></register>
        <register><name>SWD_WPROTECT</name><addressOffset>0xB8</addressOffset><size>0x20</size></register>
        <register><name>CLK_CONF</name><addressOffset>0x74</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>TIMG0</name>
      <baseAddress>0x6001F000</baseAddress>
      <registers>
        <register><name>WDTCONFIG0</name><addressOffset>0x48</addressOffset><size>0x20</size></register>
        <register><name>WDTWPROTECT</name><addressOffset>0x64</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral derivedFrom="TIMG0">
      <name>TIMG1</name>
      <baseAddress>0x60020000</baseAddress>
    </peripheral>
    <peripheral>
      <name>SYSTEM</name>
      <baseAddress>0x600C0000</baseAddress>
      <registers>
        <register><name>PERIP_CLK_EN0</name><addressOffset>0x18</addressOffset><size>0x20</size></register>
        <register><name>PERIP_CLK_EN1</name><addressOffset>0x1C</addressOffset><size>0x20</size></register>
        <register><name>PERIP_RST_EN0</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
        <register><name>PERIP_RST_EN1</name><addressOffset>0x24</addressOffset><size>0x20</size></register>
        <register><name>SYSCLK_CONF</name><addressOffset>0x60</addressOffset><size>0x20</size></register>
        <register><name>CPU_PER_CONF</name><addressOffset>0x10</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>IO_MUX</name>
      <baseAddress>0x60009000</baseAddress>
      <registers>
        <register><name>PIN_CTRL</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><dim>45</dim><dimIncrement>0x4</dimIncrement><name>GPIO%%s</name><addressOffset>0x4</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>GPIO</name>
      <baseAddress>0x60004000</baseAddress>
      <registers>
        <register><name>OUT</name><addressOffset>%s</addressOffset><size>0x20</size></register>
        <register><name>OUT_W1TS</name><addressOffset>0x8</addressOffset><size>0x20</size></register>
        <register><name>OUT_W1TC</name><addressOffset>0xC</addressOffset><size>0x20</size></register>
        <register><name>OUT1</name><addressOffset>0x10</addressOffset><size>0x20</size></register>
        <register><name>OUT1_W1TS</name><addressOffset>0x14</addressOffset><size>0x20</size></register>
        <register><name>OUT1_W1TC</name><addressOffset>0x18</addressOffset><size>0x20</size></register>
        <register><name>ENABLE</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
        <register><name>ENABLE_W1TS</name><addressOffset>0x24</addressOffset><size>0x20</size></register>
        <register><name>ENABLE_W1TC</name><addressOffset>0x28</addressOffset><size>0x20</size></register>
        <register><name>ENABLE1</name><addressOffset>0x2C</addressOffset><size>0x20</size></register>
        <register><name>ENABLE1_W1TS</name><addressOffset>0x30</addressOffset><size>0x20</size></register>
        <register><name>ENABLE1_W1TC</name><addressOffset>0x34</addressOffset><size>0x20</size></register>
        <register><name>IN</name><addressOffset>0x3C</addressOffset><size>0x20</size></register>
        <register><name>IN1</name><addressOffset>0x40</addressOffset><size>0x20</size></register>
        <register><name>STRAP</name><addressOffset>0x38</addressOffset><size>0x20</size></register>
        <register><dim>16</dim><dimIncrement>0x4</dimIncrement><name>FUNC%%s_OUT_SEL_CFG</name><addressOffset>0x554</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>SPI2</name>
      <baseAddress>0x60024000</baseAddress>
      <registers>
        <register><name>CMD</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><name>CTRL</name><addressOffset>0x8</addressOffset><size>0x20</size></register>
        <register><name>CLOCK</name><addressOffset>0xC</addressOffset><size>0x20</size></register>
        <register><name>USER</name><addressOffset>0x10</addressOffset><size>0x20</size></register>
        <register><name>USER1</name><addressOffset>0x14</addressOffset><size>0x20</size></register>
        <register><name>USER2</name><addressOffset>0x18</addressOffset><size>0x20</size></register>
        <register><name>MS_DLEN</name><addressOffset>0x1C</addressOffset><size>0x20</size></register>
        <register><name>MISC</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
        <register><name>DMA_CONF</name><addressOffset>0x30</addressOffset><size>0x20</size></register>
        <register><name>SLAVE</name><addressOffset>0xE0</addressOffset><size>0x20</size></register>
        <register><name>CLK_GATE</name><addressOffset>0xE8</addressOffset><size>0x20</size></register>
        <register><name>W0</name><addressOffset>0x98</addressOffset><size>0x20</size></register>
        <register><name>W1</name><addressOffset>0x9C</addressOffset><size>0x20</size></register>
        <register><name>W2</name><addressOffset>0xA0</addressOffset><size>0x20</size></register>
        <register><name>W3</name><addressOffset>0xA4</addressOffset><size>0x20</size></register>
        <register><name>W4</name><addressOffset>0xA8</addressOffset><size>0x20</size></register>
        <register><name>W5</name><addressOffset>0xAC</addressOffset><size>0x20</size></register>
        <register><name>W6</name><addressOffset>0xB0</addressOffset><size>0x20</size></register>
        <register><name>W7</name><addressOffset>0xB4</addressOffset><size>0x20</size></register>
        <register><name>W8</name><addressOffset>0xB8</addressOffset><size>0x20</size></register>
        <register><name>W9</name><addressOffset>0xBC</addressOffset><size>0x20</size></register>
        <register><name>W10</name><addressOffset>0xC0</addressOffset><size>0x20</size></register>
        <register><name>W11</name><addressOffset>0xC4</addressOffset><size>0x20</size></register>
        <register><name>W12</name><addressOffset>0xC8</addressOffset><size>0x20</size></register>
        <register><name>W13</name><addressOffset>0xCC</addressOffset><size>0x20</size></register>
        <register><name>W14</name><addressOffset>0xD0</addressOffset><size>0x20</size></register>
        <register><name>W15</name><addressOffset>0xD4</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>LEDC</name>
      <baseAddress>0x60019000</baseAddress>
      <registers>
        <register><name>CONF</name><addressOffset>0xD0</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x8</dimIncrement><name>TIMER%%s_CONF</name><addressOffset>0xA0</addressOffset><size>0x20</size></register>
        <register><dim>8</dim><dimIncrement>0x14</dimIncrement><name>CH%%s_CONF0</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><dim>8</dim><dimIncrement>0x14</dimIncrement><name>CH%%s_CONF1</name><addressOffset>0xC</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>RMT</name>
      <baseAddress>0x60016000</baseAddress>
      <registers>
        <register><name>SYS_CONF</name><addressOffset>0xC0</addressOffset><size>0x20</size></register>
        <register><name>REF_CNT_RST</name><addressOffset>0xC8</addressOffset><size>0x20</size></register>
        <register><name>TX_SIM</name><addressOffset>0xC4</addressOffset><size>0x20</size></register>
        <register><name>INT_ENA</name><addressOffset>0x78</addressOffset><size>0x20</size></register>
        <register><name>INT_RAW</name><addressOffset>0x70</addressOffset><size>0x20</size></register>
        <register><name>INT_CLR</name><addressOffset>0x7C</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x4</dimIncrement><name>CH%%sDATA</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x4</dimIncrement><name>CH%%s_TX_CONF0</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x4</dimIncrement><name>CH%%s_TX_STATUS</name><addressOffset>0x50</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x4</dimIncrement><name>CH%%s_TX_LIM</name><addressOffset>0xA0</addressOffset><size>0x20</size></register>
        <register><dim>4</dim><dimIncrement>0x4</dimIncrement><name>CH%%sCARRIER_DUTY</name><addressOffset>0x80</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>SYSTIMER</name>
      <baseAddress>0x60023000</baseAddress>
      <registers>
        <register><name>CONF</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_OP</name><addressOffset>0x4</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_LOAD_HI</name><addressOffset>0xC</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_LOAD_LO</name><addressOffset>0x10</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_LOAD</name><addressOffset>0x5C</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_VALUE_HI</name><addressOffset>0x40</addressOffset><size>0x20</size></register>
        <register><name>UNIT0_VALUE_LO</name><addressOffset>0x44</addressOffset><size>0x20</size></register>
        <register><name>TARGET0_HI</name><addressOffset>0x1C</addressOffset><size>0x20</size></register>
        <register><name>TARGET0_LO</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
        <register><name>TARGET0_CONF</name><addressOffset>0x34</addressOffset><size>0x20</size></register>
        <register><name>COMP0_LOAD</name><addressOffset>0x50</addressOffset><size>0x20</size></register>
        <register><name>INT_ENA</name><addressOffset>0x64</addressOffset><size>0x20</size></register>
        <register><name>INT_RAW</name><addressOffset>0x68</addressOffset><size>0x20</size></register>
        <register><name>INT_CLR</name><addressOffset>0x6C</addressOffset><size>0x20</size></register>
        <register><name>INT_ST</name><addressOffset>0x70</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>USB_DEVICE</name>
      <baseAddress>0x60038000</baseAddress>
      <registers>
        <register><name>EP1</name><addressOffset>0x0</addressOffset><size>0x20</size></register>
        <register><name>EP1_CONF</name><addressOffset>0x4</addressOffset><size>0x20</size></register>
        <register><name>CONF0</name><addressOffset>0x18</addressOffset><size>0x20</size></register>
        <register><name>INT_RAW</name><addressOffset>0x8</addressOffset><size>0x20</size></register>
        <register><name>INT_ST</name><addressOffset>0xC</addressOffset><size>0x20</size></register>
        <register><name>INT_ENA</name><addressOffset>0x10</addressOffset><size>0x20</size></register>
        <register><name>INT_CLR</name><addressOffset>0x14</addressOffset><size>0x20</size></register>
        <register><name>JFIFO_ST</name><addressOffset>0x20</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
    <peripheral>
      <name>INTERRUPT_CORE0</name>
      <baseAddress>0x600C2000</baseAddress>
      <registers>
        <register><name>SPI2_DMA_INT_MAP</name><addressOffset>0xB0</addressOffset><size>0x20</size></register>
        <register><name>LEDC_INT_MAP</name><addressOffset>0x8C</addressOffset><size>0x20</size></register>
        <register><name>RMT_INTR_MAP</name><addressOffset>0xA0</addressOffset><size>0x20</size></register>
        <register><name>SYSTIMER_TARGET0_INT_MAP</name><addressOffset>0xE4</addressOffset><size>0x20</size></register>
        <register><name>USB_DEVICE_INT_MAP</name><addressOffset>0x180</addressOffset><size>0x20</size></register>
        <register><name>GPIO_INTERRUPT_PRO_MAP</name><addressOffset>0x40</addressOffset><size>0x20</size></register>
      </registers>
    </peripheral>
  </peripherals>
</device>""" gpioOutOffsetHex

let private runSvdCli (args: string list) =
    let psi = ProcessStartInfo("dotnet", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)
    psi.ArgumentList.Add(svdToolDll)
    for a in args do psi.ArgumentList.Add(a)
    use proc = Process.Start(psi)
    let outTask = proc.StandardOutput.ReadToEndAsync()
    let errTask = proc.StandardError.ReadToEndAsync()
    if not (proc.WaitForExit(30000)) then
        if not proc.HasExited then proc.Kill(true)
        proc.WaitForExit(5000) |> ignore
        failtest "SvdToClef CLI timed out"
    proc.ExitCode, outTask.Result, errTask.Result

/// Extract each `let <regionName>: MemorySpace = { ... Base = Some 0x<hex> ... }` binding
/// so each region's base address is strictly associated with its own named MemorySpace declaration.
let private extractDescriptionRegionBases (descriptionText: string) : Map<string, int64> =
    let blockRegex =
        System.Text.RegularExpressions.Regex(
            @"let\s+([A-Za-z0-9_]+)\s*:\s*MemorySpace\s*=\s*\{([^}]*)\}",
            System.Text.RegularExpressions.RegexOptions.Singleline)
    let baseRegex =
        System.Text.RegularExpressions.Regex(@"Base\s*=\s*Some\s+0[xX]([0-9A-Fa-f]+)L?")
    blockRegex.Matches(descriptionText)
    |> Seq.cast<System.Text.RegularExpressions.Match>
    |> Seq.choose (fun m ->
        let name = m.Groups.[1].Value
        let body = m.Groups.[2].Value
        let bm = baseRegex.Match(body)
        if bm.Success then
            Some (name, Convert.ToInt64(bm.Groups.[1].Value, 16))
        else
            None)
    |> Map.ofSeq

let private verifyDescriptionRegionBases (descriptionText: string) (emitted: EmittedPeripheral list) : string list =
    let bases = extractDescriptionRegionBases descriptionText
    emitted
    |> List.choose (fun p ->
        match Map.tryFind p.RegionName bases with
        | None ->
            Some (sprintf "Description.clef missing named MemorySpace base for %s (%s)" p.RegionName p.PeripheralName)
        | Some actual when actual <> p.BaseAddress ->
            Some (sprintf "Description.clef %s base 0x%08X disagrees with SVD %s base 0x%08X" p.RegionName actual p.PeripheralName p.BaseAddress)
        | Some _ -> None)

let tests =
    testList "ESP32-S3 SvdToClef typed F# generator" [
        testCase "reproduces checked-in ESP32-S3 Registers.clef byte-for-byte, binds each named Description.clef MemorySpace base, and catches swapped timer bases" <| fun () ->
            let checkedIn = File.ReadAllText(checkedInRegistersPath).Replace("\r\n", "\n")
            let descriptionText = File.ReadAllText(esp32DescriptionPath)
            match generate defaultGeneratorLabel defaultSourceMetadata esp32S3Selection (esp32S3FixtureXml "0x4") with
            | Error err -> failtest (formatError err)
            | Ok (emitted, rendered) ->
                Expect.equal emitted.Length 12 "12 selected ESP32-S3 peripherals"
                let totalRegs = emitted |> List.sumBy (fun p -> p.Registers.Length)
                Expect.equal totalRegs 116 "116 selected ESP32-S3 registers"
                let baseMismatches = verifyDescriptionRegionBases descriptionText emitted
                Expect.isEmpty baseMismatches (sprintf "Every named MemorySpace in Description.clef must match its SVD base address: %A" baseMismatches)
                for p in emitted do
                    for r in p.Registers do
                        Expect.isTrue (Access.isValid r.Access) "Valid BAREWire.Platform.Access tag"
                Expect.equal rendered checkedIn "Exact byte-for-byte text parity with checked-in Registers.clef"

                // Negative control: swapping timg0 (0x6001F000) and timg1 (0x60020000) in Description.clef
                // leaves every substring present in the file, yet must fail association checks for BOTH regions.
                let swapped =
                    descriptionText
                        .Replace("0x6001F000", "__SWAP_TIMG0__")
                        .Replace("0x60020000", "0x6001F000")
                        .Replace("__SWAP_TIMG0__", "0x60020000")
                let swapFailures = verifyDescriptionRegionBases swapped emitted
                Expect.equal swapFailures.Length 2 (sprintf "Swapping timg0 and timg1 bases must fail both regions; got: %A" swapFailures)
                Expect.isTrue (swapFailures |> List.exists (fun s -> s.Contains("timg0"))) "Swapped timg0 mismatch reported"
                Expect.isTrue (swapFailures |> List.exists (fun s -> s.Contains("timg1"))) "Swapped timg1 mismatch reported"

        testCase "maps read-only, write-only, writeOnce, read-writeOnce, unset access, and bare hex offsets per retired svd_to_clef.py" <| fun () ->
            let xml = """<device><peripherals><peripheral>
              <name>DEMO</name><baseAddress>60000000</baseAddress>
              <registers>
                <register><name>RO_REG</name><addressOffset>10</addressOffset><access>read-only</access></register>
                <register><name>WO_REG</name><addressOffset>0x14</addressOffset><access>write-only</access></register>
                <register><name>W1_REG</name><addressOffset>18</addressOffset><access>writeOnce</access></register>
                <register><name>DEF_REG</name><addressOffset>0x1C</addressOffset></register>
              </registers>
            </peripheral></peripherals></device>"""
            let sel = [ { Peripheral = "DEMO"; RegionName = "demo"; Registers = [ "RO_REG"; "WO_REG"; "W1_REG"; "DEF_REG" ] } ]
            match generate defaultGeneratorLabel defaultSourceMetadata sel xml with
            | Error err -> failtest (formatError err)
            | Ok ([ p ], _) ->
                Expect.equal p.BaseAddress 0x60000000L "Bare hex baseAddress parsed as base-16"
                let summary = p.Registers |> List.map (fun r -> r.Name, r.Offset, r.Access)
                Expect.equal summary [
                    "demoRoReg", 0x10, Access.ReadOnly
                    "demoWoReg", 0x14, Access.WriteOnly
                    "demoW1Reg", 0x18, Access.ReadWrite
                    "demoDefReg", 0x1C, Access.ReadWrite
                ] "Exact bare-hex offsets and BAREWire Access tags"
            | Ok (other, _) -> failtestf "Expected 1 peripheral, got %d" other.Length

        testCase "negative control: refuses non-32-bit register width with exact error" <| fun () ->
            let xml = """<device><peripherals><peripheral>
              <name>TIMG0</name><baseAddress>0x6001F000</baseAddress>
              <registers>
                <register><name>WDTCONFIG0</name><addressOffset>0x48</addressOffset><size>0x10</size></register>
              </registers>
            </peripheral></peripherals></device>"""
            match loadSvd xml with
            | Ok _ -> failtest "Expected 16-bit register to be refused"
            | Error (UnsupportedRegisterSize ("TIMG0", "WDTCONFIG0", 16)) -> ()
            | Error other -> failtestf "Unexpected error: %A" other

        testCase "negative control: refuses missing selected peripheral and register with exact error" <| fun () ->
            let xml = """<device><peripherals><peripheral>
              <name>TIMG0</name><baseAddress>0x6001F000</baseAddress>
              <registers>
                <register><name>WDTCONFIG0</name><addressOffset>0x48</addressOffset></register>
              </registers>
            </peripheral></peripherals></device>"""
            let sel = [
                { Peripheral = "TIMG0"; RegionName = "timg0"; Registers = [ "WDTCONFIG0"; "WDTWPROTECT" ] }
                { Peripheral = "MISSING_PERIPH"; RegionName = "missing"; Registers = [ "REG0" ] }
            ]
            match generate defaultGeneratorLabel defaultSourceMetadata sel xml with
            | Ok _ -> failtest "Expected missing selections to be refused"
            | Error (MissingSelections items) ->
                Expect.equal items [ "TIMG0.WDTWPROTECT"; "MISSING_PERIPH" ] "Exact missing peripheral/register list"
            | Error other -> failtestf "Unexpected error: %A" other

        testCase "negative control: refuses cyclic derivedFrom, missing derivedFrom, negative offset, malformed XML, and unsupported access" <| fun () ->
            let cyclic = """<device><peripherals>
              <peripheral derivedFrom="B"><name>A</name><baseAddress>0x60000000</baseAddress></peripheral>
              <peripheral derivedFrom="A"><name>B</name><baseAddress>0x60001000</baseAddress></peripheral>
            </peripherals></device>"""
            match loadSvd cyclic with
            | Error (CyclicDerivedFrom ("B", [ "A"; "B"; "A" ]))
            | Error (CyclicDerivedFrom ("A", [ "B"; "A"; "B" ])) -> ()
            | other -> failtestf "Expected exact CyclicDerivedFrom chain, got: %A" other

            let missingParent = """<device><peripherals>
              <peripheral derivedFrom="GHOST"><name>A</name><baseAddress>0x60000000</baseAddress></peripheral>
            </peripherals></device>"""
            match loadSvd missingParent with
            | Error (MissingDerivedFrom ("A", "GHOST")) -> ()
            | other -> failtestf "Expected MissingDerivedFrom, got: %A" other

            let negOffset = """<device><peripherals><peripheral>
              <name>DEMO</name><baseAddress>0x60000000</baseAddress>
              <registers><register><name>R0</name><addressOffset>-4</addressOffset></register></registers>
            </peripheral></peripherals></device>"""
            match loadSvd negOffset with
            | Error (InvalidInteger ("DEMO.R0.addressOffset", "-4")) -> ()
            | other -> failtestf "Expected negative offset refusal, got: %A" other

            match loadSvd "<device><unclosed>" with
            | Error (InvalidXml _) -> ()
            | other -> failtestf "Expected InvalidXml, got: %A" other

            let badAccess = """<device><peripherals><peripheral>
              <name>DEMO</name><baseAddress>0x60000000</baseAddress>
              <registers><register><name>BAD</name><addressOffset>0x0</addressOffset><access>execute-only</access></register></registers>
            </peripheral></peripherals></device>"""
            match loadSvd badAccess with
            | Error (UnsupportedAccess ("DEMO", "BAD", "execute-only")) -> ()
            | other -> failtestf "Expected UnsupportedAccess, got: %A" other

        testCase "fault injection: mutating GPIO.OUT offset breaks Registers.clef parity and CLI handles valid/invalid SVDs" <| fun () ->
            let checkedIn = File.ReadAllText(checkedInRegistersPath).Replace("\r\n", "\n")
            match generate defaultGeneratorLabel defaultSourceMetadata esp32S3Selection (esp32S3FixtureXml "0x8") with
            | Error err -> failtest (formatError err)
            | Ok (_, mutated) ->
                Expect.notEqual mutated checkedIn "Single offset mutation changes emitted Clef"
                Expect.stringContains mutated "let gpioOut: DeviceRegister = { Name = \"gpioOut\"; Region = gpioRegion; Offset = 0x8;" "Mutated offset emitted"

            let scratch = Path.Combine(Path.GetTempPath(), "fidelity-platform-tests", "svd-cli-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(scratch) |> ignore
            try
                let validSvd = Path.Combine(scratch, "valid.svd")
                let outClef = Path.Combine(scratch, "Registers.clef")
                File.WriteAllText(validSvd, esp32S3FixtureXml "0x4")
                let code, _, stderr = runSvdCli [ validSvd; "--out"; outClef ]
                Expect.equal code 0 ("SvdToClef CLI valid run failed: " + stderr)
                Expect.stringContains stderr "emitted 116 registers over 12 peripherals" "CLI summary count"
                Expect.equal (File.ReadAllText(outClef).Replace("\r\n", "\n")) checkedIn "CLI output matches Registers.clef byte-for-byte"

                let invalidSvd = Path.Combine(scratch, "invalid.svd")
                File.WriteAllText(invalidSvd, "<device><peripherals></peripherals></device>")
                let badCode, _, badErr = runSvdCli [ invalidSvd ]
                Expect.equal badCode 1 "CLI refuses incomplete SVD with exit code 1"
                Expect.stringContains badErr "NOT FOUND IN SVD:" "CLI reports exact missing-selection refusal"
            finally
                Directory.Delete(scratch, true)
    ]
