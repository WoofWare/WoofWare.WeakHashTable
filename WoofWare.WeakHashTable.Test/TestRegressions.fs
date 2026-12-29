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

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private abandon value action =
        let table = Table.create<int, obj> None
        let captured = obj ()
        Table.setRunWhenUnusedData table (fun () -> GC.KeepAlive captured)
        Table.addThrowing table 0 value
        action table
        WeakReference table, WeakReference captured

    [<Test>]
    let ``rooting a value does not root the owner or its callback`` () =
        let value = obj ()

        for action in [ ignore ; (fun table -> Table.remove table 0) ; Table.clear ] do
            let owner, captured = abandon value action
            collect ()
            collect ()
            owner.IsAlive |> shouldEqual false
            captured.IsAlive |> shouldEqual false

        GC.KeepAlive value

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private storeAndDetach table action =
        let value = obj ()
        Table.addThrowing table 0 value
        action table
        GC.KeepAlive value

    [<Test>]
    let ``a live owner still gets one notification after removal or clear`` () =
        for action in [ (fun table -> Table.remove table 0) ; Table.clear ] do
            let table = Table.create<int, obj> None
            let mutable calls = 0
            Table.setRunWhenUnusedData table (fun () -> calls <- calls + 1)
            storeAndDetach table action
            collect ()
            calls |> shouldEqual 1
            GC.KeepAlive table

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private clearAndReuse table currentKey =
        let retiredKey = ref 1
        let data = obj ()
        Table.addThrowing table retiredKey data
        Table.clear table
        Table.addThrowing table currentKey data
        // Only mutate the key which is no longer in the table.
        retiredKey.Value <- 2
        GC.KeepAlive data

    [<Test>]
    let ``a retired key cannot interfere with a new equal key`` () =
        let table = Table.create<int ref, obj> None
        let key = ref 1
        clearAndReuse table key
        collect ()
        Table.reclaimSpaceForKeysWithUnusedData table
        Table.keyIsUsingSpace table key |> shouldEqual false

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private insertAndClear table value =
        let key = obj ()
        Table.addThrowing table key value
        Table.clear table
        WeakReference key

    [<Test>]
    let ``clear releases keys while the shared value is live`` () =
        let table = Table.create<obj, obj> None
        let value = obj ()
        let keys = Array.init 1000 (fun _ -> insertAndClear table value)
        collect ()
        keys |> Array.exists (fun key -> key.IsAlive) |> shouldEqual false
        GC.KeepAlive value
        GC.KeepAlive table
