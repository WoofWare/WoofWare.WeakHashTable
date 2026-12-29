namespace WoofWare.WeakHashTable.Test

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open NUnit.Framework
open WoofWare.WeakHashTable

[<TestFixture>]
module TestModel =
    module Table = WeakHashTable

    type private Outcome =
        | Cleared
        | Removed
        | Replaced
        | Added
        | Duplicate
        | Hit
        | Miss

    // The model holds integer identities. Only the pool may root the values.
    // Index 0 represents an explicit null. All other values compare equal but have
    // different identities, so a tracker that uses structural equality will fail.
    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private refill (pool : obj array) =
        for i in 1 .. pool.Length - 1 do
            if isNull pool.[i] then
                pool.[i] <- box (ref 5)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private inOwnFrame (action : unit -> unit) =
        action ()
        GC.KeepAlive action

    [<TestCase(123456789) ; TestCase(246810)>]
    let ``operations agree with an identity-based reference model`` (seed : int) =
        let random = Random seed
        let table = Table.create<int, obj> None
        let model = Dictionary<int, int> ()
        let registered = HashSet<int> ()
        let pool = Array.zeroCreate<obj> 11
        // Measure both branches of add and findOrAdd. Loss of coverage should fail the test.
        let counts = Dictionary<Outcome, int> ()
        let outcomes = [ Cleared ; Removed ; Replaced ; Added ; Duplicate ; Hit ; Miss ]

        for outcome in outcomes do
            counts.Add (outcome, 0)

        let mutable callbacks = 0
        let mutable expectedCallbacks = 0
        Table.setRunWhenUnusedData table (fun () -> callbacks <- callbacks + 1)

        let check key =
            let present = model.ContainsKey key

            if Table.mem table key <> present || Table.keyIsUsingSpace table key <> present then
                failwithf "Presence mismatch for key %d" key

            match Table.find table key with
            | None when not present -> ()
            | Some value when present && obj.ReferenceEquals (value, pool.[model.[key]]) -> ()
            | _ -> failwithf "Wrong identity for key %d" key

        let put key index =
            model.[key] <- index

            if index <> 0 then
                registered.Add index |> ignore

        // Drop all frame-local references to values before releasing pool slots.
        let batch (keyCount : int) =
            for _ in 1..1000 do
                let key = random.Next keyCount
                let index = random.Next pool.Length
                let value = pool.[index]
                let present = model.ContainsKey key

                let outcome =
                    match random.Next 20 with
                    | 0 ->
                        Table.clear table
                        model.Clear ()
                        Cleared
                    | 1
                    | 2
                    | 3 ->
                        Table.remove table key
                        model.Remove key |> ignore
                        Removed
                    | 4
                    | 5
                    | 6
                    | 7
                    | 8 ->
                        Table.replace table key value
                        put key index
                        Replaced
                    | 9
                    | 10
                    | 11
                    | 12
                    | 13 ->
                        try
                            Table.addThrowing table key value

                            if present then
                                failwithf "Expected duplicate on key %d" key

                            put key index
                            Added
                        with KeyAlreadyInUseException k when present && unbox<int> k = key ->
                            Duplicate
                    | _ ->
                        let mutable calls = 0

                        let result =
                            Table.findOrAdd
                                table
                                key
                                (fun () ->
                                    calls <- calls + 1
                                    value
                                )

                        if calls <> (if present then 0 else 1) then
                            failwith "Wrong factory call count"

                        if not present then
                            put key index

                        if not (obj.ReferenceEquals (result, pool.[model.[key]])) then
                            failwithf "Wrong factory result on key %d" key

                        if present then Hit else Miss

                counts.[outcome] <- counts.[outcome] + 1
                check key
                check (random.Next keyCount)

            for key in 0 .. keyCount - 1 do
                check key

        for round in 1..120 do
            try
                refill pool
                inOwnFrame (fun () -> batch (if round % 3 = 0 then 3 else 17))
                let dropped = HashSet<int> ()

                for i in 1 .. pool.Length - 1 do
                    if random.Next 2 = 0 then
                        if registered.Remove i then
                            expectedCallbacks <- expectedCallbacks + 1

                        dropped.Add i |> ignore
                        pool.[i] <- null

                for key in Array.ofSeq model.Keys do
                    if dropped.Contains model.[key] then
                        model.Remove key |> ignore

                TestWeakHashTable.forceGc ()
                Table.reclaimSpaceForKeysWithUnusedData table

                if callbacks <> expectedCallbacks then
                    failwithf "Expected %d callbacks and received %d" expectedCallbacks callbacks

                for key in 0..16 do
                    check key
            with e ->
                failwithf "Seed %d round %d failed with %O" seed round e

        for outcome in outcomes do
            if counts.[outcome] < 2000 then
                failwithf "Insufficient coverage for %A: %d" outcome counts.[outcome]

        if callbacks < 300 then
            failwithf "Insufficient collections: %d" callbacks

        GC.KeepAlive pool
        GC.KeepAlive table
