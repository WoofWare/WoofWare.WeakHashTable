namespace WoofWare.WeakHashTable.Test

open System
open System.Runtime.CompilerServices
open System.Threading
open System.Threading.Tasks
open NUnit.Framework
open FsUnitTyped
open WoofWare.WeakHashTable

[<TestFixture>]
module TestRegressions =
    module Table = WeakHashTable
    let private collect () = TestWeakHashTable.forceGc ()

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private seedDead table key = Table.addThrowing table key (obj ())

    let private assertNoAllocations (run : int -> unit) =
        run 1_000
        let before = GC.GetAllocatedBytesForCurrentThread ()
        run 10_000
        let allocated = GC.GetAllocatedBytesForCurrentThread () - before
        allocated |> shouldEqual 0L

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

        assertNoAllocations readHits
        GC.KeepAlive value

    [<TestCase(true) ; TestCase(false)>]
    let ``replacing a value with itself allocates nothing`` (storeNull : bool) =
        let table = Table.create<int, obj> None
        let value = if storeNull then null else obj ()
        Table.addThrowing table 1 value

        assertNoAllocations (fun count ->
            for _ = 1 to count do
                Table.replace table 1 value
        )

        Table.find table 1 |> shouldEqual (Some value)
        GC.KeepAlive value

    [<Test>]
    let ``replace installs an equal but distinct object`` () =
        let table = Table.create<int, int ref> None
        let first = ref 1
        let second = ref 1
        Table.addThrowing table 1 first
        Table.replace table 1 second
        let stored = Table.find table 1 |> Option.get
        obj.ReferenceEquals (stored, second) |> shouldEqual true
        GC.KeepAlive first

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

    type private ResurrectingValue (saved : obj ref) =
        override this.Finalize () = saved.Value <- this

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private seedResurrecting table saved =
        Table.addThrowing table 1 (ResurrectingValue saved :> obj)

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private registerAgain table key =
        let saved = ref (null : obj)
        seedResurrecting table saved
        GC.Collect ()
        GC.WaitForPendingFinalizers ()
        let value = saved.Value
        isNull value |> shouldEqual false
        Table.mem table 1 |> shouldEqual false

        // Register the resurrected object before draining its previous lifetime's cleanup.
        Table.replace table key value
        Table.reclaimSpaceForKeysWithUnusedData table
        Table.find table key |> shouldEqual (Some value)

        if key <> 1 then
            Table.keyIsUsingSpace table 1 |> shouldEqual false

        saved.Value <- (null : obj)
        GC.KeepAlive value

    [<TestCase(1) ; TestCase(2)>]
    let ``a resurrected value has an independent cleanup lifetime`` (key : int) =
        let table = Table.create<int, obj> None
        registerAgain table key
        collect ()
        Table.reclaimSpaceForKeysWithUnusedData table
        Table.keyIsUsingSpace table key |> shouldEqual false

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
        // Reuse the value so an undetached registration list would stay reachable.
        Table.addThrowing table (obj ()) value
        collect ()
        keys |> Array.exists (fun key -> key.IsAlive) |> shouldEqual false
        GC.KeepAlive value
        GC.KeepAlive table

    exception private HashFailure

    type private FaultingKey () =
        let mutable remaining = 0
        member _.FailOnCall n = remaining <- n
        override this.Equals other = obj.ReferenceEquals (this, other)

        override _.GetHashCode () =
            remaining <- remaining - 1

            if remaining = 0 then
                raise HashFailure

            1

    type private Write =
        | Add
        | ReplaceNull
        | ReplaceLive
        | RemoveLive

    // Drop the old value and candidate together after the operation. Every successfully
    // registered object should then produce exactly one callback.
    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private injectFault table (key : FaultingKey) operation index =
        let original =
            match operation with
            | Add -> None
            | ReplaceNull -> Some null
            | ReplaceLive
            | RemoveLive -> Some (obj ())

        let candidate = obj ()
        original |> Option.iter (Table.addThrowing table key)
        key.FailOnCall index

        let failed =
            try
                match operation with
                | Add -> Table.addThrowing table key candidate
                | RemoveLive -> Table.remove table key
                | ReplaceNull
                | ReplaceLive -> Table.replace table key candidate

                false
            with HashFailure ->
                true

        key.FailOnCall 0

        if failed then
            Table.find table key |> shouldEqual original
            Table.keyIsUsingSpace table key |> shouldEqual original.IsSome

        GC.KeepAlive candidate
        GC.KeepAlive original
        failed

    [<Test>]
    let ``a failed write preserves the prior binding and its cleanup`` () =
        for operation in [ Add ; ReplaceNull ; ReplaceLive ; RemoveLive ] do
            let mutable failures = 0

            for index in 1..8 do
                let table = Table.create<FaultingKey, obj> None
                let key = FaultingKey ()
                let mutable calls = 0
                Table.setRunWhenUnusedData table (fun () -> calls <- calls + 1)
                let failed = injectFault table key operation index

                if failed then
                    failures <- failures + 1

                collect ()
                Table.reclaimSpaceForKeysWithUnusedData table

                let expected =
                    match operation with
                    | RemoveLive -> 1
                    | ReplaceLive -> if failed then 1 else 2
                    | Add
                    | ReplaceNull -> if failed then 0 else 1

                if calls <> expected then
                    failwithf "%A at hash call %d expected %d callbacks but got %d" operation index expected calls

                Table.keyIsUsingSpace table key
                |> shouldEqual (failed && operation = ReplaceNull)

                GC.KeepAlive table

            Assert.That (failures, Is.InRange (1, 7))

    [<Test>]
    let ``a failed reclamation can be retried`` () =
        let table = Table.create<FaultingKey, obj> None
        let key = FaultingKey ()
        seedDead table key
        collect ()
        key.FailOnCall 1

        Assert.Throws<HashFailure> (fun () -> Table.reclaimSpaceForKeysWithUnusedData table)
        |> ignore

        Table.reclaimSpaceForKeysWithUnusedData table
        Table.keyIsUsingSpace table key |> shouldEqual false

    type private ReentrantKey (onEquality : bool) =
        let mutable action : unit -> unit = ignore

        let runOnce () =
            let f = action
            action <- ignore
            f ()

        member _.Arm f = action <- f

        override this.Equals other =
            if onEquality then
                runOnce ()

            obj.ReferenceEquals (this, other)

        override _.GetHashCode () =
            if not onEquality then
                runOnce ()

            1

    [<TestCase(false) ; TestCase(true)>]
    let ``key callbacks cannot replace a binding during removal`` (onEquality : bool) =
        let table = Table.create<ReentrantKey, obj> None
        let key = ReentrantKey onEquality
        let value = obj ()
        let other = obj ()
        Table.addThrowing table key value

        // The first lookup finds the entry. The second callback runs inside Dictionary.Remove.
        key.Arm (fun () ->
            key.Arm (fun () ->
                Table.remove table key
                Table.replace table key other
            )
        )

        Assert.Throws<InvalidOperationException> (fun () -> Table.remove table key)
        |> ignore

        Table.find table key |> shouldEqual (Some value)
        Table.remove table key
        Table.keyIsUsingSpace table key |> shouldEqual false
        GC.KeepAlive other

    [<Test>]
    let ``overlapping reads allow a subsequent write when the first reader leaves first`` () =
        let table = Table.create<ReentrantKey, obj> (Some 2)
        let first = ReentrantKey false
        let second = ReentrantKey false
        use started = new ManualResetEventSlim ()
        use finish = new ManualResetEventSlim ()

        first.Arm (fun () ->
            started.Set ()
            finish.Wait (TimeSpan.FromSeconds 10.0) |> shouldEqual true
        )

        let reader = Task.Run (fun () -> Table.mem table first)

        try
            started.Wait (TimeSpan.FromSeconds 10.0) |> shouldEqual true

            second.Arm (fun () ->
                finish.Set ()
                reader.GetAwaiter().GetResult () |> shouldEqual false
            )

            Table.keyIsUsingSpace table second |> shouldEqual false
        finally
            finish.Set ()
            reader.GetAwaiter().GetResult () |> ignore

        Table.addThrowing table first null
        Table.mem table first |> shouldEqual true

    [<TestCase(false) ; TestCase(true)>]
    let ``key callbacks cannot clear a table during a lookup or write`` (onEquality : bool) =
        let table = Table.create<ReentrantKey, obj> None
        let key = ReentrantKey onEquality
        let value = obj ()
        Table.addThrowing table key value

        for operation in
            [
                (fun () -> Table.find table key |> ignore)
                (fun () -> Table.keyIsUsingSpace table key |> ignore)
                (fun () -> Table.replace table key null)
                (fun () -> Table.addThrowing table key null)
                (fun () -> Table.remove table key)
            ] do
            key.Arm (fun () -> Table.clear table)
            Assert.Throws<InvalidOperationException> (fun () -> operation ()) |> ignore
            Table.find table key |> shouldEqual (Some value)

        GC.KeepAlive value

    [<Test>]
    let ``a nested read cannot enable a second add from the key's hash`` () =
        let table = Table.create<ReentrantKey, obj> (Some 2)
        let key = ReentrantKey false
        let other = ReentrantKey false
        let value = obj ()
        Table.addThrowing table other value
        seedDead table key
        collect ()
        Table.mem table key |> shouldEqual false
        Table.keyIsUsingSpace table key |> shouldEqual true

        // Attempt a competing insertion after the duplicate check.
        key.Arm (fun () ->
            key.Arm (fun () ->
                Table.find table other |> shouldEqual (Some value)
                Table.addThrowing table key value
            )
        )

        Assert.Throws<InvalidOperationException> (fun () -> Table.addThrowing table key null)
        |> ignore

        Table.mem table key |> shouldEqual false
        Table.reclaimSpaceForKeysWithUnusedData table
        Table.keyIsUsingSpace table key |> shouldEqual false
        Table.find table other |> shouldEqual (Some value)
        GC.KeepAlive value

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private seedShared table first second =
        let value = obj ()
        Table.addThrowing table first value
        Table.addThrowing table second value
        GC.KeepAlive value

    [<Test>]
    let ``a retry finishes a partially reclaimed group without revisiting removed keys`` () =
        let table = Table.create<FaultingKey, obj> None
        let first = FaultingKey ()
        let second = FaultingKey ()
        seedShared table first second
        collect ()
        second.FailOnCall 1

        Assert.Throws<HashFailure> (fun () -> Table.reclaimSpaceForKeysWithUnusedData table)
        |> ignore

        Table.keyIsUsingSpace table first |> shouldEqual false
        Table.keyIsUsingSpace table second |> shouldEqual true
        first.FailOnCall 1
        Table.reclaimSpaceForKeysWithUnusedData table
        Table.keyIsUsingSpace table second |> shouldEqual false

    [<TestCase(false) ; TestCase(true)>]
    let ``reclamation rejects reentrant writes and preserves both registrations for retry`` (onEquality : bool) =
        let replacement = obj ()
        let first = ReentrantKey onEquality
        let second = ReentrantKey onEquality

        let writes =
            [
                (fun table -> Table.replace table first replacement)
                (fun table -> Table.addThrowing table first replacement)
                (fun table ->
                    Table.findOrAdd table first (fun () -> failwith "Unexpected factory call")
                    |> ignore
                )
                (fun table -> Table.remove table first)
                Table.clear
                Table.reclaimSpaceForKeysWithUnusedData
            ]

        for write in writes do
            let table = Table.create<ReentrantKey, obj> None
            seedShared table first second
            collect ()
            first.Arm (fun () -> write table)

            Assert.Throws<InvalidOperationException> (fun () -> Table.reclaimSpaceForKeysWithUnusedData table)
            |> ignore

            Table.mem table first |> shouldEqual false
            Table.keyIsUsingSpace table first |> shouldEqual true
            Table.keyIsUsingSpace table second |> shouldEqual true

            // A replacement outside the key callback cancels only its own pending removal.
            Table.replace table first replacement
            Table.reclaimSpaceForKeysWithUnusedData table
            Table.find table first |> shouldEqual (Some replacement)
            Table.keyIsUsingSpace table second |> shouldEqual false

        GC.KeepAlive replacement

    [<TestCase(true) ; TestCase(false)>]
    let ``queued cleanup never hashes a retired key`` (clear : bool) =
        let table = Table.create<FaultingKey, obj> None
        let key = FaultingKey ()
        seedDead table key
        collect ()
        if clear then Table.clear table else Table.remove table key
        key.FailOnCall 1
        Table.reclaimSpaceForKeysWithUnusedData table

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private abandonWithBackReference value =
        let table = Table.create<obj, obj> None
        Table.addThrowing table (box table) value
        WeakReference table

    [<Test>]
    let ``a value cannot root its owner indirectly via a key`` () =
        let value = obj ()
        let table = abandonWithBackReference value
        collect ()
        collect ()
        table.IsAlive |> shouldEqual false
        GC.KeepAlive value
