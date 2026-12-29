namespace WoofWare.WeakHashTable.Test

open System
open System.Runtime.CompilerServices
open NUnit.Framework
open FsUnitTyped
open WoofWare.WeakHashTable

[<TestFixture>]
module TestRegressions =
    module Table = WeakHashTable
    let private collect () = TestWeakHashTable.forceGc ()

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private seedDead table key = Table.addThrowing table key (obj ())

    [<TestCase(true) ; TestCase(false)>]
    let ``findOrAdd cache hits allocate nothing`` (storeNull : bool) =
        let table = Table.create<int, obj> None
        let value = if storeNull then null else obj ()
        Table.addThrowing table 1 value
        let factory : unit -> obj = fun () -> failwith "Unexpected cache miss"

        let readHits count =
            for _ = 1 to count do
                if not (obj.ReferenceEquals (value, Table.findOrAdd table 1 factory)) then
                    failwith "Wrong cached value"

        // Warm up the lookup and reuse the same factory throughout the measurement.
        readHits 1_000
        let before = GC.GetAllocatedBytesForCurrentThread ()
        readHits 10_000
        let allocated = GC.GetAllocatedBytesForCurrentThread () - before
        GC.KeepAlive value
        allocated |> shouldEqual 0L

    [<TestCase(true) ; TestCase(false)>]
    let ``findOrAdd respects nested mutations and always returns the stored value`` (dead : bool) =
        let nested = obj ()
        let key = 1

        let mutations : (string * (WeakHashTable<int, obj> -> unit) * obj option) list =
            [
                "remove", (fun table -> Table.remove table key), None
                "clear", Table.clear, None
                "reclaim", Table.reclaimSpaceForKeysWithUnusedData, None
                "replace with null", (fun table -> Table.replace table key null), Some null
                "replace with object", (fun table -> Table.replace table key nested), Some nested
            ]

        for name, mutate, inserted in mutations do
            for candidate in [ obj () ; null ] do
                let table = Table.create<int, obj> None

                if dead then
                    seedDead table key
                    collect ()
                    Table.mem table key |> shouldEqual false
                    Table.keyIsUsingSpace table key |> shouldEqual true

                let mutable calls = 0

                let actual =
                    Table.findOrAdd
                        table
                        key
                        (fun () ->
                            calls <- calls + 1
                            mutate table
                            candidate
                        )

                calls |> shouldEqual 1
                let expected = defaultArg inserted candidate

                if not (obj.ReferenceEquals (expected, actual)) then
                    failwithf "Wrong result after %s" name

                let check () =
                    match Table.find table key with
                    | Some value when obj.ReferenceEquals (value, actual) -> ()
                    | other -> failwithf "Lost result after %s: %A" name other

                check ()
                collect ()
                Table.reclaimSpaceForKeysWithUnusedData table
                check ()
                GC.KeepAlive actual

    [<Test>]
    let ``factory exception leaves its own writes intact`` () =
        let table = Table.create<int, obj> None
        let nested = obj ()

        Assert.Throws<InvalidOperationException> (fun () ->
            Table.findOrAdd
                table
                1
                (fun () ->
                    Table.replace table 1 nested
                    invalidOp "factory failed"
                )
            |> ignore
        )
        |> ignore

        Table.find table 1 |> shouldEqual (Some nested)
