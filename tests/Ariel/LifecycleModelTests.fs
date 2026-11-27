module ArielLifecycleModelTests

open System.Collections.Generic
open Expecto

/// Bounded transition model for Ariel's claim/complete/release protocol.
/// Checks interleavings, exact element assignment, generation-token reuse,
/// and strict separation between work completion and capture release.

type ParticipantPhase =
    | Ready
    | Executing of lo: int * hi: int
    | Completed
    | Released

type RegionState = {
    NextIndex: int
    Participants: ParticipantPhase list
    Visits: int list
}

let private isRetired (state: RegionState) =
    state.Participants |> List.forall (fun p -> p = Released)

let private isOutputComplete (state: RegionState) =
    state.Visits |> List.forall (fun n -> n = 1)

let private replaceAt (index: int) (value: 'a) (items: 'a list) : 'a list =
    items |> List.mapi (fun i x -> if i = index then value else x)

let private transitions (dropLastVisit: bool) (count: int) (chunk: int) (state: RegionState) : RegionState list =
    [ for index, phase in List.indexed state.Participants do
          match phase with
          | Ready ->
              if state.NextIndex < count then
                  let finish = state.NextIndex + min chunk (count - state.NextIndex)
                  yield { state with
                            NextIndex = finish
                            Participants = replaceAt index (Executing (state.NextIndex, finish)) state.Participants }
              else
                  yield { state with Participants = replaceAt index Completed state.Participants }
          | Executing (lo, hi) ->
              let updatedVisits =
                  state.Visits
                  |> List.mapi (fun elem visits ->
                      let inRange = elem >= lo && elem < hi
                      let dropped = dropLastVisit && elem = count - 1
                      if inRange && not dropped then visits + 1 else visits)
              yield { state with
                        Visits = updatedVisits
                        Participants = replaceAt index Ready state.Participants }
          | Completed ->
              yield { state with Participants = replaceAt index Released state.Participants }
          | Released -> () ]

type EpochState = {
    Epoch: int
    Token: int
    Observed: int list
    Executing: bool list
    Histories: int list list
}

let verifyGenerationReuse (allowEarlyEpoch: bool) : Result<int, string> =
    let mutable totalChecked = 0
    let mutable failure: string option = None
    for carriers in 1 .. 3 do
        if failure.IsNone then
            let initial = {
                Epoch = 0
                Token = 0
                Observed = List.replicate carriers 0
                Executing = List.replicate carriers false
                Histories = List.replicate carriers []
            }
            let pending = Queue<EpochState>()
            let seen = HashSet<EpochState>()
            pending.Enqueue(initial)
            seen.Add(initial) |> ignore
            let mutable terminals = 0
            while pending.Count > 0 && failure.IsNone do
                let s = pending.Dequeue()
                totalChecked <- totalChecked + 1
                let validHistories =
                    s.Histories
                    |> List.forall (fun h -> h = [ 1 .. h.Length ])
                if not validHistories then
                    failure <- Some (sprintf "Out-of-order or skipped epoch history for carriers=%d at epoch=%d: %A" carriers s.Epoch s.Histories)
                else
                    let allReleased =
                        (s.Executing |> List.forall not)
                        && (s.Observed |> List.forall (fun v -> v = s.Token))
                    let following = [
                        if s.Epoch < 6 && (allReleased || allowEarlyEpoch) then
                            yield { s with Epoch = s.Epoch + 1; Token = if s.Token = 1 then 2 else 1 }
                        for index in 0 .. carriers - 1 do
                            if not s.Executing.[index] && s.Observed.[index] <> s.Token then
                                yield { s with
                                          Observed = replaceAt index s.Token s.Observed
                                          Executing = replaceAt index true s.Executing
                                          Histories = replaceAt index (s.Histories.[index] @ [ s.Epoch ]) s.Histories }
                            elif s.Executing.[index] then
                                yield { s with Executing = replaceAt index false s.Executing }
                    ]
                    if List.isEmpty following then
                        terminals <- terminals + 1
                        if s.Epoch <> 6 then
                            failure <- Some (sprintf "Terminal state reached at epoch=%d instead of 6" s.Epoch)
                        elif not allReleased then
                            failure <- Some "Terminal state reached while participant not released"
                        elif not (s.Histories |> List.forall (fun h -> h = [ 1; 2; 3; 4; 5; 6 ])) then
                            failure <- Some (sprintf "Terminal state histories incomplete: %A" s.Histories)
                    else
                        for next in following do
                            if seen.Add(next) then
                                pending.Enqueue(next)
            if failure.IsNone && terminals <> 1 then
                failure <- Some (sprintf "Expected 1 terminal state for carriers=%d, found %d" carriers terminals)
    match failure with
    | Some reason -> Error reason
    | None -> Ok totalChecked

let verifyCompletionOrders (dropLastVisit: bool) : Result<int * bool, string> =
    let mutable statesChecked = 0
    let mutable sawCompletedButNotRetired = false
    let mutable failure: string option = None
    for count in 0 .. 4 do
        for carriers in 1 .. 3 do
            for chunk in 1 .. 3 do
                if failure.IsNone then
                    let initial = {
                        NextIndex = 0
                        Participants = List.replicate carriers Ready
                        Visits = List.replicate count 0
                    }
                    let pending = Queue<RegionState>()
                    let seen = HashSet<RegionState>()
                    pending.Enqueue(initial)
                    seen.Add(initial) |> ignore
                    let mutable terminals = 0
                    while pending.Count > 0 && failure.IsNone do
                        let state = pending.Dequeue()
                        statesChecked <- statesChecked + 1
                        if state.NextIndex > count then
                            failure <- Some (sprintf "NextIndex %d exceeded count %d" state.NextIndex count)
                        elif not (state.Visits |> List.forall (fun v -> v = 0 || v = 1)) then
                            failure <- Some (sprintf "Duplicate element visit detected: %A" state.Visits)
                        else
                            if count > 0 && isOutputComplete state && not (isRetired state) then
                                sawCompletedButNotRetired <- true
                            let following = transitions dropLastVisit count chunk state
                            if List.isEmpty following then
                                terminals <- terminals + 1
                                if not (isRetired state) then
                                    failure <- Some "Terminal state was not retired"
                                elif not (isOutputComplete state) then
                                    failure <- Some (sprintf "Terminal state had incomplete output visits: %A" state.Visits)
                            else
                                for nextState in following do
                                    if seen.Add(nextState) then
                                        pending.Enqueue(nextState)
                    if failure.IsNone && terminals = 0 then
                        failure <- Some (sprintf "No terminal state reached for count=%d carriers=%d chunk=%d" count carriers chunk)
    match failure with
    | Some reason -> Error reason
    | None -> Ok (statesChecked, sawCompletedButNotRetired)

let tests =
    testList "Ariel lifecycle model" [
        testCase "generation reuse holds across all interleavings for 1..3 carriers and 6 epochs" <| fun () ->
            match verifyGenerationReuse false with
            | Error msg -> failtest msg
            | Ok checkedCount ->
                // Exact state count across carriers=1..3, epochs=0..6.
                Expect.equal checkedCount 237 "Exact epoch generation-reuse state count across 1..3 carriers"

        testCase "all bounded completion orders explore 1,747 states with separated completion and retirement" <| fun () ->
            match verifyCompletionOrders false with
            | Error msg -> failtest msg
            | Ok (statesChecked, sawCompletedButNotRetired) ->
                Expect.isTrue sawCompletedButNotRetired "Observed completed-but-not-yet-retired state"
                Expect.equal statesChecked 1747 "Exact bounded lifecycle state count matches tests/Ariel/README.md"

        testCase "fault injection: dropping allReleased admission guard fails generation reuse check" <| fun () ->
            match verifyGenerationReuse true with
            | Ok n -> failtestf "Expected early-epoch fault to fail, but %d states passed" n
            | Error msg ->
                Expect.stringContains msg "Out-of-order or skipped epoch history" "Exact violation reason reported"

        testCase "fault injection: dropping last element visit fails bounded completion check" <| fun () ->
            match verifyCompletionOrders true with
            | Ok (n, _) -> failtestf "Expected dropped-visit fault to fail, but %d states passed" n
            | Error msg ->
                Expect.stringContains msg "incomplete output visits" "Exact incomplete-output violation reason reported"
    ]
